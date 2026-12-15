using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.Porting;

public static class BinaryApiSnapshotBuilder
{
    private static readonly ConcurrentDictionary<string, (string Fingerprint, BinaryApiSnapshot Snapshot)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static readonly CanonicalSignatureProvider SignatureProvider = new();
    private static readonly CustomAttrTypeProvider CustomAttributeProvider = new();

    public static BinaryApiSnapshot BuildForInstall(VsInstallProfile profile)
    {
        var assemblies = ApiIndexService.GetCoreAssemblyPaths(profile);
        var fingerprint = string.Join("|", assemblies.Select(p =>
        {
            var fi = new FileInfo(p);
            return $"{p}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        }));

        if (Cache.TryGetValue(profile.VersionId, out var cached) &&
            string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }

        var snapshot = BuildFromAssemblies(profile.VersionId, assemblies);
        Cache[profile.VersionId] = (fingerprint, snapshot);
        return snapshot;
    }

    public static BinaryApiSnapshot BuildFromAssemblies(string versionId, IReadOnlyList<string> assemblyPaths)
    {
        var types = new Dictionary<string, ApiTypeSnapshot>(StringComparer.Ordinal);
        var forwarders = new Dictionary<string, string>(StringComparer.Ordinal);
        var scopedForwarders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dllPath in assemblyPaths)
        {
            if (!File.Exists(dllPath)) continue;

            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;

                var mr = pe.GetMetadataReader();
                var asmName = mr.GetString(mr.GetAssemblyDefinition().Name);

                foreach (var eth in mr.ExportedTypes)
                {
                    var et = mr.GetExportedType(eth);
                    if (!et.IsForwarder) continue;
                    var ns = mr.GetString(et.Namespace);
                    var name = mr.GetString(et.Name);
                    var full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                    if (et.Implementation.Kind == HandleKind.AssemblyReference)
                    {
                        var targetAsm = mr.GetString(mr.GetAssemblyReference((AssemblyReferenceHandle)et.Implementation).Name);
                        forwarders[full] = targetAsm;
                        scopedForwarders.Add($"{asmName}|{full}");
                    }
                }

                foreach (var tdh in mr.TypeDefinitions)
                {
                    var td = mr.GetTypeDefinition(tdh);
                    var vis = td.Attributes & TypeAttributes.VisibilityMask;
                    if (vis is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                    {
                        continue;
                    }

                    var rawName = mr.GetString(td.Name);
                    if (rawName.StartsWith('<') || rawName == "<Module>") continue;

                    var fullName = GetTypeFullName(mr, td);
                    if (fullName.Contains('<')) continue;

                    var baseType = ResolveHandleTypeName(mr, td.BaseType);
                    var baseUninst = StripGenericArguments(baseType);
                    var kind = DetermineKind(td.Attributes, baseUninst);
                    var isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
                    var isSealed = (td.Attributes & TypeAttributes.Sealed) != 0;
                    var isAbstract = (td.Attributes & TypeAttributes.Abstract) != 0;
                    var typeObsolete = ReadObsoleteAttribute(mr, td.GetCustomAttributes());

                    var interfaces = new List<string>();
                    foreach (var ifh in td.GetInterfaceImplementations())
                    {
                        var iface = ResolveHandleTypeName(mr, mr.GetInterfaceImplementation(ifh).Interface);
                        if (!string.IsNullOrEmpty(iface))
                        {
                            interfaces.Add(iface);
                        }
                    }
                    interfaces.Sort(StringComparer.Ordinal);

                    var members = new List<ApiMemberSnapshot>();
                    var allCallableMethods = new List<ApiMemberSnapshot>();
                    var callableIndexByHandle = new Dictionary<MethodDefinitionHandle, int>();

                    foreach (var mdh in td.GetMethods())
                    {
                        var md = mr.GetMethodDefinition(mdh);
                        var mVis = md.Attributes & MethodAttributes.MemberAccessMask;
                        if (mVis is not (MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem))
                        {
                            continue;
                        }

                        var mName = mr.GetString(md.Name);
                        if (mName == ".cctor" || mName.StartsWith('<')) continue;

                        MethodSignature<string> sig;
                        try
                        {
                            sig = md.DecodeSignature(SignatureProvider, genericContext: null);
                        }
                        catch
                        {
                            continue;
                        }

                        var isStatic = (md.Attributes & MethodAttributes.Static) != 0;
                        var isVirtual = (md.Attributes & MethodAttributes.Virtual) != 0 && (isInterface || (md.Attributes & MethodAttributes.Final) == 0);
                        var isAbstractMethod = (md.Attributes & MethodAttributes.Abstract) != 0;
                        var obsolete = ReadObsoleteAttribute(mr, md.GetCustomAttributes());
                        var paramList = sig.ParameterTypes.ToArray();
                        var aritySuffix = sig.GenericParameterCount > 0 ? $"`{sig.GenericParameterCount}" : "";
                        var formattedSig = mName == ".ctor"
                            ? $".ctor({string.Join(", ", paramList)})"
                            : $"{sig.ReturnType} {mName}{aritySuffix}({string.Join(", ", paramList)})";
                        var canonicalKey = BuildMethodCanonicalKey(mName, sig.GenericParameterCount, paramList, sig.ReturnType);

                        var snapshot = new ApiMemberSnapshot(
                            mName == ".ctor" ? "ctor" : "method",
                            mName,
                            formattedSig,
                            canonicalKey,
                            sig.ReturnType,
                            isStatic,
                            isVirtual,
                            isAbstractMethod,
                            sig.GenericParameterCount,
                            paramList.Length,
                            paramList,
                            obsolete);

                        callableIndexByHandle[mdh] = allCallableMethods.Count;
                        allCallableMethods.Add(snapshot);

                        if (!IsPropertyOrEventAccessor(mName, md.Attributes))
                        {
                            members.Add(snapshot);
                        }
                    }

                    foreach (var pdh in td.GetProperties())
                    {
                        var pd = mr.GetPropertyDefinition(pdh);
                        var accessors = pd.GetAccessors();
                        var hasGetter = IsAccessorVisible(mr, accessors.Getter);
                        var hasSetter = IsAccessorVisible(mr, accessors.Setter);
                        if (!hasGetter && !hasSetter)
                        {
                            continue;
                        }

                        var pName = mr.GetString(pd.Name);
                        if (pName.StartsWith('<')) continue;

                        MethodSignature<string> pSig;
                        try
                        {
                            pSig = pd.DecodeSignature(SignatureProvider, genericContext: null);
                        }
                        catch
                        {
                            continue;
                        }

                        var obsolete = ReadObsoleteAttribute(mr, pd.GetCustomAttributes());
                        if (obsolete is not null)
                        {
                            PropagateObsoleteToAccessor(allCallableMethods, callableIndexByHandle, accessors.Getter, obsolete);
                            PropagateObsoleteToAccessor(allCallableMethods, callableIndexByHandle, accessors.Setter, obsolete);
                        }
                        var idxParams = pSig.ParameterTypes.ToArray();
                        var pDisplay = idxParams.Length > 0
                            ? $"{pSig.ReturnType} {pName}[{string.Join(", ", idxParams)}]"
                            : $"{pSig.ReturnType} {pName}";
                        var pKey = $"prop:{pName}[{string.Join(",", idxParams)}]";

                        var getterAttrs = hasGetter ? mr.GetMethodDefinition(accessors.Getter).Attributes : default;
                        var setterAttrs = hasSetter ? mr.GetMethodDefinition(accessors.Setter).Attributes : default;
                        var propStatic = (hasGetter && (getterAttrs & MethodAttributes.Static) != 0) ||
                                         (hasSetter && (setterAttrs & MethodAttributes.Static) != 0);
                        var propVirtual = (hasGetter && (getterAttrs & MethodAttributes.Virtual) != 0 && (isInterface || (getterAttrs & MethodAttributes.Final) == 0)) ||
                                          (hasSetter && (setterAttrs & MethodAttributes.Virtual) != 0 && (isInterface || (setterAttrs & MethodAttributes.Final) == 0));
                        var propAbstract = (hasGetter && (getterAttrs & MethodAttributes.Abstract) != 0) ||
                                           (hasSetter && (setterAttrs & MethodAttributes.Abstract) != 0);

                        members.Add(new ApiMemberSnapshot(
                            "property",
                            pName,
                            pDisplay,
                            pKey,
                            pSig.ReturnType,
                            propStatic,
                            IsVirtual: propVirtual,
                            IsAbstract: propAbstract,
                            GenericArity: 0,
                            idxParams.Length,
                            idxParams,
                            obsolete,
                            HasGetter: hasGetter,
                            HasSetter: hasSetter));
                    }

                    foreach (var fdh in td.GetFields())
                    {
                        var fd = mr.GetFieldDefinition(fdh);
                        var fVis = fd.Attributes & FieldAttributes.FieldAccessMask;
                        if (fVis is not (FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem))
                        {
                            continue;
                        }

                        var fName = mr.GetString(fd.Name);
                        if (fName.StartsWith('<') || fName == "value__") continue;

                        string fType;
                        try
                        {
                            fType = fd.DecodeSignature(SignatureProvider, genericContext: null);
                        }
                        catch
                        {
                            continue;
                        }

                        var obsolete = ReadObsoleteAttribute(mr, fd.GetCustomAttributes());
                        var isStatic = (fd.Attributes & FieldAttributes.Static) != 0;
                        members.Add(new ApiMemberSnapshot(
                            "field",
                            fName,
                            $"{fType} {fName}",
                            $"field:{fName}",
                            fType,
                            isStatic,
                            IsVirtual: false,
                            IsAbstract: false,
                            GenericArity: 0,
                            ParameterCount: 0,
                            Array.Empty<string>(),
                            obsolete));
                    }

                    foreach (var edh in td.GetEvents())
                    {
                        var ed = mr.GetEventDefinition(edh);
                        var accessors = ed.GetAccessors();
                        if (!IsAccessorVisible(mr, accessors.Adder) && !IsAccessorVisible(mr, accessors.Remover))
                        {
                            continue;
                        }

                        var eName = mr.GetString(ed.Name);
                        if (eName.StartsWith('<')) continue;
                        var eType = ResolveHandleTypeName(mr, ed.Type);
                        var obsolete = ReadObsoleteAttribute(mr, ed.GetCustomAttributes());
                        if (obsolete is not null)
                        {
                            PropagateObsoleteToAccessor(allCallableMethods, callableIndexByHandle, accessors.Adder, obsolete);
                            PropagateObsoleteToAccessor(allCallableMethods, callableIndexByHandle, accessors.Remover, obsolete);
                        }
                        var isStatic = !accessors.Adder.IsNil && (mr.GetMethodDefinition(accessors.Adder).Attributes & MethodAttributes.Static) != 0;

                        members.Add(new ApiMemberSnapshot(
                            "event",
                            eName,
                            $"event {eType} {eName}",
                            $"event:{eName}",
                            eType,
                            isStatic,
                            IsVirtual: false,
                            IsAbstract: false,
                            GenericArity: 0,
                            ParameterCount: 0,
                            Array.Empty<string>(),
                            obsolete));
                    }

                    types[fullName] = new ApiTypeSnapshot(
                        asmName,
                        fullName,
                        kind,
                        baseType,
                        baseUninst,
                        isSealed,
                        isAbstract,
                        typeObsolete,
                        interfaces,
                        members,
                        allCallableMethods);
                }
            }
            catch
            {
                // Skip unreadable/native assemblies gracefully
            }
        }

        return new BinaryApiSnapshot(versionId, types, forwarders, scopedForwarders);
    }

    private static void PropagateObsoleteToAccessor(
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle,
        MethodDefinitionHandle accessorHandle,
        ObsoleteInfo obsolete)
    {
        if (accessorHandle.IsNil || !callableIndexByHandle.TryGetValue(accessorHandle, out var idx)) return;
        var existing = allCallableMethods[idx];
        if (existing.Obsolete is null || (!existing.Obsolete.IsError && obsolete.IsError))
        {
            allCallableMethods[idx] = existing with { Obsolete = obsolete };
        }
    }

    internal static string BuildMethodCanonicalKey(
        string name,
        int genericArity,
        IReadOnlyList<string> parameterTypes,
        string? returnType = null)
    {
        var baseKey = $"method:{name}`{genericArity}({string.Join(",", parameterTypes)})";
        if ((name == "op_Implicit" || name == "op_Explicit") && !string.IsNullOrEmpty(returnType))
        {
            return $"{baseKey}->{returnType}";
        }
        return baseKey;
    }

    internal static string StripGenericArguments(string typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return "";
        var lt = typeName.IndexOf('<');
        return lt >= 0 ? typeName[..lt] : typeName;
    }

    internal static string GetTypeFullName(MetadataReader mr, TypeDefinition td)
    {
        var name = mr.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return $"{GetTypeFullName(mr, mr.GetTypeDefinition(declaring))}+{name}";
        }
        var ns = mr.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    internal static string GetTypeRefFullName(MetadataReader mr, TypeReference tr)
    {
        var name = mr.GetString(tr.Name);
        var ns = mr.GetString(tr.Namespace);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var outer = GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)tr.ResolutionScope));
            return $"{outer}+{name}";
        }
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    internal static string ResolveHandleTypeName(MetadataReader mr, EntityHandle handle)
    {
        if (handle.IsNil) return "";
        return handle.Kind switch
        {
            HandleKind.TypeReference => GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)handle)),
            HandleKind.TypeDefinition => GetTypeFullName(mr, mr.GetTypeDefinition((TypeDefinitionHandle)handle)),
            HandleKind.TypeSpecification => TryDecodeTypeSpec(mr, (TypeSpecificationHandle)handle),
            _ => ""
        };
    }

    private static string TryDecodeTypeSpec(MetadataReader mr, TypeSpecificationHandle handle)
    {
        try
        {
            return mr.GetTypeSpecification(handle).DecodeSignature(SignatureProvider, genericContext: null);
        }
        catch
        {
            return "";
        }
    }

    private static bool IsPropertyOrEventAccessor(string name, MethodAttributes attrs)
    {
        if ((attrs & MethodAttributes.SpecialName) == 0) return false;
        return name.StartsWith("get_", StringComparison.Ordinal) ||
               name.StartsWith("set_", StringComparison.Ordinal) ||
               name.StartsWith("add_", StringComparison.Ordinal) ||
               name.StartsWith("remove_", StringComparison.Ordinal);
    }

    private static bool IsAccessorVisible(MetadataReader mr, MethodDefinitionHandle handle)
    {
        if (handle.IsNil) return false;
        var vis = mr.GetMethodDefinition(handle).Attributes & MethodAttributes.MemberAccessMask;
        return vis is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;
    }

    private static string DetermineKind(TypeAttributes attrs, string baseType)
    {
        if ((attrs & TypeAttributes.Interface) != 0) return "interface";
        if (baseType == "System.Enum") return "enum";
        if (baseType == "System.ValueType") return "struct";
        return "class";
    }

    private static ObsoleteInfo? ReadObsoleteAttribute(MetadataReader mr, CustomAttributeHandleCollection attributes)
    {
        foreach (var cah in attributes)
        {
            var ca = mr.GetCustomAttribute(cah);
            string? ctorTypeName = ca.Constructor.Kind switch
            {
                HandleKind.MemberReference => ResolveHandleTypeName(mr, mr.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent),
                HandleKind.MethodDefinition => GetTypeFullName(mr, mr.GetTypeDefinition(mr.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType())),
                _ => null
            };

            if (!string.Equals(ctorTypeName, "System.ObsoleteAttribute", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var decoded = ca.DecodeValue(CustomAttributeProvider);
                string? msg = decoded.FixedArguments.Length >= 1 ? decoded.FixedArguments[0].Value as string : null;
                bool isError = decoded.FixedArguments.Length >= 2 && decoded.FixedArguments[1].Value is bool b && b;
                return new ObsoleteInfo(msg, isError);
            }
            catch
            {
                return new ObsoleteInfo(null, false);
            }
        }

        return null;
    }

    internal sealed class CanonicalSignatureProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Void => "System.Void",
            PrimitiveTypeCode.Boolean => "System.Boolean",
            PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.SByte => "System.SByte",
            PrimitiveTypeCode.Byte => "System.Byte",
            PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16",
            PrimitiveTypeCode.Int32 => "System.Int32",
            PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt64 => "System.UInt64",
            PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.String => "System.String",
            PrimitiveTypeCode.IntPtr => "System.IntPtr",
            PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
            PrimitiveTypeCode.Object => "System.Object",
            PrimitiveTypeCode.TypedReference => "System.TypedReference",
            _ => typeCode.ToString()
        };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetTypeFullName(reader, reader.GetTypeDefinition(handle));

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            GetTypeRefFullName(reader, reader.GetTypeReference(handle));

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetArrayType(string elementType, ArrayShape shape) =>
            shape.Rank <= 1 ? $"{elementType}[]" : $"{elementType}[{new string(',', shape.Rank - 1)}]";

        public string GetByReferenceType(string elementType) => $"{elementType}&";
        public string GetPointerType(string elementType) => $"{elementType}*";
        public string GetPinnedType(string elementType) => elementType;

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            $"{genericType}<{string.Join(", ", typeArguments)}>";

        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    }

    private sealed class CustomAttrTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => SignatureProvider.GetPrimitiveType(typeCode);
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => $"{elementType}[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetTypeFullName(reader, reader.GetTypeDefinition(handle));
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            GetTypeRefFullName(reader, reader.GetTypeReference(handle));
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => type == "System.Type";
    }
}
