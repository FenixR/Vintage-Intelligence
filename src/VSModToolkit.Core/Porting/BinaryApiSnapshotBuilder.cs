using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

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
            if (File.Exists(dllPath))
                ScanAssemblySafe(dllPath, types, forwarders, scopedForwarders);
        }

        return new BinaryApiSnapshot(versionId, types, forwarders, scopedForwarders);
    }

    private static void ScanAssemblySafe(
        string dllPath,
        Dictionary<string, ApiTypeSnapshot> types,
        Dictionary<string, string> forwarders,
        HashSet<string> scopedForwarders)
    {
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return;

            var mr = pe.GetMetadataReader();
            var asmName = mr.GetString(mr.GetAssemblyDefinition().Name);
            ReadExportedForwarders(mr, asmName, forwarders, scopedForwarders);
            ReadTypeDefinitions(mr, asmName, types);
        }
        catch
        {
            // Skip unreadable/native assemblies gracefully
        }
    }

    private static void ReadExportedForwarders(
        MetadataReader mr,
        string asmName,
        Dictionary<string, string> forwarders,
        HashSet<string> scopedForwarders)
    {
        foreach (var eth in mr.ExportedTypes)
        {
            var et = mr.GetExportedType(eth);
            if (!et.IsForwarder || et.Implementation.Kind != HandleKind.AssemblyReference) continue;

            var ns = mr.GetString(et.Namespace);
            var name = mr.GetString(et.Name);
            var full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            var targetAsm = mr.GetString(mr.GetAssemblyReference((AssemblyReferenceHandle)et.Implementation).Name);
            forwarders[full] = targetAsm;
            scopedForwarders.Add($"{asmName}|{full}");
        }
    }

    private static void ReadTypeDefinitions(
        MetadataReader mr,
        string asmName,
        Dictionary<string, ApiTypeSnapshot> types)
    {
        foreach (var tdh in mr.TypeDefinitions)
        {
            var snapshot = ReadTypeSnapshot(mr, asmName, mr.GetTypeDefinition(tdh));
            if (snapshot is not null)
                types[snapshot.FullTypeName] = snapshot;
        }
    }

    private static ApiTypeSnapshot? ReadTypeSnapshot(MetadataReader mr, string asmName, TypeDefinition td)
    {
        var vis = td.Attributes & TypeAttributes.VisibilityMask;
        if (vis is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
            return null;

        var rawName = mr.GetString(td.Name);
        if (rawName.StartsWith('<')) return null;

        var fullName = GetTypeFullName(mr, td);
        if (fullName.Contains('<')) return null;

        var baseType = ResolveHandleTypeName(mr, td.BaseType);
        var baseUninst = StripGenericArguments(baseType);
        var isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
        var interfaces = ReadInterfaces(mr, td);

        var members = new List<ApiMemberSnapshot>();
        var allCallableMethods = new List<ApiMemberSnapshot>();
        var callableIndexByHandle = new Dictionary<MethodDefinitionHandle, int>();

        ReadMethods(mr, td, isInterface, members, allCallableMethods, callableIndexByHandle);
        ReadProperties(mr, td, isInterface, members, allCallableMethods, callableIndexByHandle);
        ReadFields(mr, td, members);
        ReadEvents(mr, td, members, allCallableMethods, callableIndexByHandle);

        return new ApiTypeSnapshot(
            asmName,
            fullName,
            DetermineKind(td.Attributes, baseUninst),
            baseType,
            baseUninst,
            (td.Attributes & TypeAttributes.Sealed) != 0,
            (td.Attributes & TypeAttributes.Abstract) != 0,
            ReadObsoleteAttribute(mr, td.GetCustomAttributes()),
            interfaces,
            members,
            allCallableMethods);
    }

    private static List<string> ReadInterfaces(MetadataReader mr, TypeDefinition td)
    {
        var interfaces = new List<string>();
        foreach (var ifh in td.GetInterfaceImplementations())
        {
            var iface = ResolveHandleTypeName(mr, mr.GetInterfaceImplementation(ifh).Interface);
            if (!string.IsNullOrEmpty(iface))
                interfaces.Add(iface);
        }
        interfaces.Sort(StringComparer.Ordinal);
        return interfaces;
    }

    private static void ReadMethods(
        MetadataReader mr,
        TypeDefinition td,
        bool isInterface,
        List<ApiMemberSnapshot> members,
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle)
    {
        foreach (var mdh in td.GetMethods())
        {
            var md = mr.GetMethodDefinition(mdh);
            var snapshot = TryBuildMethodSnapshot(mr, md, isInterface);
            if (snapshot is null) continue;

            callableIndexByHandle[mdh] = allCallableMethods.Count;
            allCallableMethods.Add(snapshot);
            if (!IsPropertyOrEventAccessor(snapshot.Name, md.Attributes))
                members.Add(snapshot);
        }
    }

    private static ApiMemberSnapshot? TryBuildMethodSnapshot(MetadataReader mr, MethodDefinition md, bool isInterface)
    {
        if (!IsMethodVisible(md.Attributes)) return null;
        var mName = mr.GetString(md.Name);
        if (mName == ".cctor" || mName.StartsWith('<')) return null;

        if (!TryDecode(() => md.DecodeSignature(SignatureProvider, genericContext: null), out var sig)) return null;

        var paramList = sig.ParameterTypes.ToArray();
        var aritySuffix = sig.GenericParameterCount > 0 ? $"`{sig.GenericParameterCount}" : "";
        var formattedSig = mName == ".ctor"
            ? $".ctor({string.Join(", ", paramList)})"
            : $"{sig.ReturnType} {mName}{aritySuffix}({string.Join(", ", paramList)})";

        return new ApiMemberSnapshot(
            mName == ".ctor" ? "ctor" : "method",
            mName,
            formattedSig,
            BuildMethodCanonicalKey(mName, sig.GenericParameterCount, paramList, sig.ReturnType),
            sig.ReturnType,
            (md.Attributes & MethodAttributes.Static) != 0,
            IsVirtualMethod(md.Attributes, isInterface),
            (md.Attributes & MethodAttributes.Abstract) != 0,
            sig.GenericParameterCount,
            paramList.Length,
            paramList,
            ReadObsoleteAttribute(mr, md.GetCustomAttributes()));
    }

    private static void ReadProperties(
        MetadataReader mr,
        TypeDefinition td,
        bool isInterface,
        List<ApiMemberSnapshot> members,
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle)
    {
        foreach (var pdh in td.GetProperties())
        {
            var pd = mr.GetPropertyDefinition(pdh);
            var snapshot = TryBuildPropertySnapshot(mr, pd, isInterface, allCallableMethods, callableIndexByHandle);
            if (snapshot is not null)
                members.Add(snapshot);
        }
    }

    private static ApiMemberSnapshot? TryBuildPropertySnapshot(
        MetadataReader mr,
        PropertyDefinition pd,
        bool isInterface,
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle)
    {
        var accessors = pd.GetAccessors();
        var hasGetter = IsAccessorVisible(mr, accessors.Getter);
        var hasSetter = IsAccessorVisible(mr, accessors.Setter);
        if (!hasGetter && !hasSetter) return null;

        var pName = mr.GetString(pd.Name);
        if (pName.StartsWith('<')) return null;

        if (!TryDecode(() => pd.DecodeSignature(SignatureProvider, genericContext: null), out var pSig)) return null;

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
        var (propStatic, propVirtual, propAbstract) = ReadAccessorFlags(mr, accessors.Getter, hasGetter, accessors.Setter, hasSetter, isInterface);

        return new ApiMemberSnapshot(
            "property", pName, pDisplay, $"prop:{pName}[{string.Join(",", idxParams)}]",
            pSig.ReturnType, propStatic, propVirtual, propAbstract, 0, idxParams.Length, idxParams,
            obsolete, HasGetter: hasGetter, HasSetter: hasSetter);
    }

    private static (bool IsStatic, bool IsVirtual, bool IsAbstract) ReadAccessorFlags(
        MetadataReader mr,
        MethodDefinitionHandle getter,
        bool hasGetter,
        MethodDefinitionHandle setter,
        bool hasSetter,
        bool isInterface)
    {
        var g = hasGetter ? mr.GetMethodDefinition(getter).Attributes : default;
        var s = hasSetter ? mr.GetMethodDefinition(setter).Attributes : default;
        var anyStatic = HasFlag(hasGetter, g, MethodAttributes.Static) || HasFlag(hasSetter, s, MethodAttributes.Static);
        var anyVirtual = (hasGetter && IsVirtualMethod(g, isInterface)) || (hasSetter && IsVirtualMethod(s, isInterface));
        var anyAbstract = HasFlag(hasGetter, g, MethodAttributes.Abstract) || HasFlag(hasSetter, s, MethodAttributes.Abstract);
        return (anyStatic, anyVirtual, anyAbstract);
    }

    private static bool HasFlag(bool present, MethodAttributes attrs, MethodAttributes flag) =>
        present && (attrs & flag) != 0;

    private static void ReadFields(MetadataReader mr, TypeDefinition td, List<ApiMemberSnapshot> members)
    {
        foreach (var fdh in td.GetFields())
        {
            var fd = mr.GetFieldDefinition(fdh);
            var fVis = fd.Attributes & FieldAttributes.FieldAccessMask;
            if (fVis is not (FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)) continue;

            var fName = mr.GetString(fd.Name);
            if (fName.StartsWith('<') || fName == "value__") continue;
            if (!TryDecode(() => fd.DecodeSignature(SignatureProvider, genericContext: null), out var fType)) continue;

            members.Add(new ApiMemberSnapshot(
                "field", fName, $"{fType} {fName}", $"field:{fName}", fType,
                (fd.Attributes & FieldAttributes.Static) != 0,
                IsVirtual: false, IsAbstract: false, GenericArity: 0, ParameterCount: 0,
                Array.Empty<string>(), ReadObsoleteAttribute(mr, fd.GetCustomAttributes())));
        }
    }

    private static void ReadEvents(
        MetadataReader mr,
        TypeDefinition td,
        List<ApiMemberSnapshot> members,
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle)
    {
        foreach (var edh in td.GetEvents())
        {
            var ed = mr.GetEventDefinition(edh);
            var accessors = ed.GetAccessors();
            if (!IsAccessorVisible(mr, accessors.Adder) && !IsAccessorVisible(mr, accessors.Remover)) continue;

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
                "event", eName, $"event {eType} {eName}", $"event:{eName}", eType,
                isStatic, IsVirtual: false, IsAbstract: false, GenericArity: 0, ParameterCount: 0,
                Array.Empty<string>(), obsolete));
        }
    }

    private static bool TryDecode<T>(Func<T> decode, out T result)
    {
        try { result = decode(); return true; }
        catch { result = default!; return false; }
    }

    private static bool IsMethodVisible(MethodAttributes attrs) =>
        (attrs & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private static bool IsVirtualMethod(MethodAttributes attrs, bool isInterface) =>
        (attrs & MethodAttributes.Virtual) != 0 && (isInterface || (attrs & MethodAttributes.Final) == 0);

    private static void PropagateObsoleteToAccessor(
        List<ApiMemberSnapshot> allCallableMethods,
        Dictionary<MethodDefinitionHandle, int> callableIndexByHandle,
        MethodDefinitionHandle accessorHandle,
        ObsoleteInfo obsolete)
    {
        if (accessorHandle.IsNil || !callableIndexByHandle.TryGetValue(accessorHandle, out var idx)) return;
        var existing = allCallableMethods[idx];
        if (existing.Obsolete is null || (!existing.Obsolete.IsError && obsolete.IsError))
            allCallableMethods[idx] = existing with { Obsolete = obsolete };
    }

    internal static string BuildMethodCanonicalKey(
        string name,
        int genericArity,
        IReadOnlyList<string> parameterTypes,
        string? returnType = null)
    {
        var baseKey = $"method:{name}`{genericArity}({string.Join(",", parameterTypes)})";
        return (name == "op_Implicit" || name == "op_Explicit") && !string.IsNullOrEmpty(returnType)
            ? $"{baseKey}->{returnType}"
            : baseKey;
    }

    internal static string StripGenericArguments(string typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return "";
        var lt = typeName.IndexOf('<');
        return lt >= 0 ? typeName[..lt] : typeName;
    }

    internal static string GetTypeFullName(MetadataReader mr, TypeDefinition td) =>
        MetadataNameHelpers.GetTypeFullName(mr, td);

    internal static string GetTypeRefFullName(MetadataReader mr, TypeReference tr) =>
        MetadataNameHelpers.GetTypeRefFullName(mr, tr);

    internal static string ResolveHandleTypeName(MetadataReader mr, EntityHandle handle) =>
        MetadataNameHelpers.ResolveHandleTypeName(mr, handle, TryDecodeTypeSpec);

    private static string TryDecodeTypeSpec(MetadataReader mr, TypeSpecificationHandle handle)
    {
        try { return mr.GetTypeSpecification(handle).DecodeSignature(SignatureProvider, genericContext: null); }
        catch { return ""; }
    }

    private static bool IsPropertyOrEventAccessor(string name, MethodAttributes attrs) =>
        (attrs & MethodAttributes.SpecialName) != 0 &&
        (name.StartsWith("get_", StringComparison.Ordinal) ||
         name.StartsWith("set_", StringComparison.Ordinal) ||
         name.StartsWith("add_", StringComparison.Ordinal) ||
         name.StartsWith("remove_", StringComparison.Ordinal));

    private static bool IsAccessorVisible(MetadataReader mr, MethodDefinitionHandle handle) =>
        !handle.IsNil && IsMethodVisible(mr.GetMethodDefinition(handle).Attributes);

    private static string DetermineKind(TypeAttributes attrs, string baseType) =>
        MetadataNameHelpers.DetermineKind(attrs, baseType);

    private static ObsoleteInfo? ReadObsoleteAttribute(MetadataReader mr, CustomAttributeHandleCollection attributes)
    {
        foreach (var cah in attributes)
        {
            var ca = mr.GetCustomAttribute(cah);
            if (!IsObsoleteConstructor(mr, ca.Constructor)) continue;
            return DecodeObsoleteValue(ca);
        }
        return null;
    }

    private static bool IsObsoleteConstructor(MetadataReader mr, EntityHandle ctor)
    {
        var ctorTypeName = ctor.Kind switch
        {
            HandleKind.MemberReference => ResolveHandleTypeName(mr, mr.GetMemberReference((MemberReferenceHandle)ctor).Parent),
            HandleKind.MethodDefinition => GetTypeFullName(mr, mr.GetTypeDefinition(mr.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType())),
            _ => null
        };
        return string.Equals(ctorTypeName, "System.ObsoleteAttribute", StringComparison.Ordinal);
    }

    private static ObsoleteInfo DecodeObsoleteValue(CustomAttribute ca)
    {
        try
        {
            var decoded = ca.DecodeValue(CustomAttributeProvider);
            var msg = decoded.FixedArguments.Length >= 1 ? decoded.FixedArguments[0].Value as string : null;
            var isError = decoded.FixedArguments.Length >= 2 && decoded.FixedArguments[1].Value is bool b && b;
            return new ObsoleteInfo(msg, isError);
        }
        catch
        {
            return new ObsoleteInfo(null, false);
        }
    }

    internal sealed class CanonicalSignatureProvider : ISignatureTypeProvider<string, object?>
    {
        private static readonly Dictionary<PrimitiveTypeCode, string> PrimitiveTypeNames = new()
        {
            [PrimitiveTypeCode.Void] = "System.Void",
            [PrimitiveTypeCode.Boolean] = "System.Boolean",
            [PrimitiveTypeCode.Char] = "System.Char",
            [PrimitiveTypeCode.SByte] = "System.SByte",
            [PrimitiveTypeCode.Byte] = "System.Byte",
            [PrimitiveTypeCode.Int16] = "System.Int16",
            [PrimitiveTypeCode.UInt16] = "System.UInt16",
            [PrimitiveTypeCode.Int32] = "System.Int32",
            [PrimitiveTypeCode.UInt32] = "System.UInt32",
            [PrimitiveTypeCode.Int64] = "System.Int64",
            [PrimitiveTypeCode.UInt64] = "System.UInt64",
            [PrimitiveTypeCode.Single] = "System.Single",
            [PrimitiveTypeCode.Double] = "System.Double",
            [PrimitiveTypeCode.String] = "System.String",
            [PrimitiveTypeCode.IntPtr] = "System.IntPtr",
            [PrimitiveTypeCode.UIntPtr] = "System.UIntPtr",
            [PrimitiveTypeCode.Object] = "System.Object",
            [PrimitiveTypeCode.TypedReference] = "System.TypedReference"
        };

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) =>
            PrimitiveTypeNames.TryGetValue(typeCode, out var name) ? name : typeCode.ToString();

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
