using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace VSModToolkit.Core.Validation;

public static class CilSideIsolationScanner
{
    private static readonly string[] RestrictedNamespaces =
    [
        "Vintagestory.API.Client",
        "Vintagestory.Client",
        "Cairo",
        "OpenTK"
    ];

    // INetworkAPI.RegisterChannel returns Vintagestory.API.Client.INetworkChannel on both Server and Client.
    private static readonly HashSet<string> SharedTypesInClientNamespace = new(StringComparer.Ordinal)
    {
        "Vintagestory.API.Client.INetworkChannel"
    };

    private static readonly string[] StrictFieldNamespaces =
    [
        "Vintagestory.Client",
        "Cairo",
        "OpenTK"
    ];

    private static readonly HashSet<string> PureServerModSystemMethods = new(StringComparer.Ordinal)
    {
        ".ctor",
        ".cctor",
        "StartServerSide"
    };

    private static readonly HashSet<string> SharedJitModSystemMethods = new(StringComparer.Ordinal)
    {
        "ShouldLoad",
        "ExecuteOrder",
        "StartPre",
        "Start",
        "AssetsLoaded",
        "AssetsFinalize",
        "Dispose"
    };

    private static readonly HashSet<string> SharedGameplayBaseTypes = new(StringComparer.Ordinal)
    {
        "Block",
        "Item",
        "CollectibleObject",
        "BlockBehavior",
        "CollectibleBehavior",
        "BlockEntity",
        "BlockEntityBehavior",
        "EntityBehavior",
        "EntityAgent",
        "Entity"
    };

    private static readonly string[] SharedGameplayBasePrefixes =
    [
        "BlockEntity",
        "BlockBehavior",
        "CollectibleBehavior",
        "EntityBehavior",
        "Block",
        "Item"
    ];

    private static readonly HashSet<string> SharedGameplayMethods = new(StringComparer.Ordinal)
    {
        ".ctor",
        ".cctor",
        "Initialize",
        "OnLoaded"
    };

    public static IReadOnlyList<ValidationDiagnostic> ScanAssembly(string dllPath, string displayPath, string modSide)
    {
        var diagnostics = new List<ValidationDiagnostic>();
        if (string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase))
        {
            return diagnostics;
        }

        var isServerOnly = string.Equals(modSide, "Server", StringComparison.OrdinalIgnoreCase);

        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs, PEStreamOptions.PrefetchEntireImage);
        if (!pe.HasMetadata)
        {
            return diagnostics;
        }

        var mr = pe.GetMetadataReader();
        var provider = new FullTypeNameProvider();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        void EmitViolation(string location, string referencedType, string suggestion)
        {
            var key = $"{location}|{referencedType}";
            if (!emitted.Add(key)) return;
            diagnostics.Add(new ValidationDiagnostic(
                "1.23-SIDE-VIOLATION",
                ValidationSeverity.Error,
                displayPath,
                null,
                $"Server-reachable member '{location}' references client-only type '{referencedType}' (mod side: {modSide}).",
                suggestion));
        }

        var baseTypeByDef = new Dictionary<TypeDefinitionHandle, string>();
        var typeDefByFullName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
        foreach (var tdh in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(tdh);
            baseTypeByDef[tdh] = ResolveHandleTypeName(mr, td.BaseType);
            var full = GetTypeFullName(mr, td);
            if (!string.IsNullOrEmpty(full) && full != "<Module>")
            {
                typeDefByFullName[full] = tdh;
            }
        }

        bool InheritsFrom(TypeDefinitionHandle tdh, Func<string, bool> predicate)
        {
            var visited = new HashSet<TypeDefinitionHandle>();
            var cur = tdh;
            while (visited.Add(cur))
            {
                var td = mr.GetTypeDefinition(cur);
                if (td.BaseType.IsNil) return false;
                var name = ResolveHandleTypeName(mr, td.BaseType);
                if (predicate(name)) return true;
                if (td.BaseType.Kind == HandleKind.TypeDefinition)
                {
                    cur = (TypeDefinitionHandle)td.BaseType;
                    continue;
                }
                return false;
            }
            return false;
        }

        foreach (var tdh in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(tdh);
            var typeName = GetTypeFullName(mr, td);
            if (typeName == "<Module>" || typeName.StartsWith('<')) continue;

            if (isServerOnly)
            {
                CheckTypeHeaderAndFields(mr, td, typeName, provider, RestrictedNamespaces, (loc, target) =>
                    EmitViolation(loc, target, "Remove client-only references from Server mods or change modinfo.json 'side' to 'Universal'/'Client'."));

                foreach (var mdh in td.GetMethods())
                {
                    var refs = InspectMethod(pe, mr, mdh, provider, out _);
                    var mName = mr.GetString(mr.GetMethodDefinition(mdh).Name);
                    foreach (var r in refs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
                    {
                        EmitViolation($"{typeName}.{mName}", r, "Remove client-only references from Server mods or move them to a Client/Universal mod.");
                    }
                }
                continue;
            }

            // Universal mod rules
            var isModSystem = InheritsFrom(tdh, b => b is "Vintagestory.API.Common.ModSystem" or "ModSystem");
            var isGameplay = !isModSystem && InheritsFrom(tdh, IsSharedGameplayBaseType);

            if (isModSystem)
            {
                CheckTypeHeaderAndFields(mr, td, typeName, provider, StrictFieldNamespaces, (loc, target) =>
                    EmitViolation(loc, target, "Do not store OpenTK/Cairo/Vintagestory.Client fields directly on a Universal ModSystem; isolate them in a client-only class instantiated from StartClientSide."));

                foreach (var mdh in td.GetMethods())
                {
                    var md = mr.GetMethodDefinition(mdh);
                    var mName = mr.GetString(md.Name);

                    if (PureServerModSystemMethods.Contains(mName))
                    {
                        // Transitive call-graph walk from pure server entry points (follows helper classes & async/iterator state machines)
                        var queue = new Queue<MethodDefinitionHandle>();
                        var seen = new HashSet<MethodDefinitionHandle>();
                        var seenTypes = new HashSet<TypeDefinitionHandle> { tdh };
                        queue.Enqueue(mdh);
                        seen.Add(mdh);

                        void VisitInternalType(TypeDefinitionHandle refTdh)
                        {
                            if (!seenTypes.Add(refTdh)) return;
                            var refTd = mr.GetTypeDefinition(refTdh);
                            var refFullName = GetTypeFullName(mr, refTd);
                            CheckTypeHeaderAndFields(mr, refTd, refFullName, provider, RestrictedNamespaces, (loc, target) =>
                                EmitViolation($"{typeName}.{mName} -> {loc}", target, "Move client-only fields/helpers out of server-reachable types into StartClientSide(ICoreClientAPI) or a client-only ModSystem."));

                            if (mr.GetString(refTd.Name).StartsWith('<'))
                            {
                                foreach (var smMethod in refTd.GetMethods())
                                {
                                    if (seen.Add(smMethod)) queue.Enqueue(smMethod);
                                }
                            }
                        }

                        while (queue.Count > 0)
                        {
                            var current = queue.Dequeue();
                            var curMd = mr.GetMethodDefinition(current);
                            var curDeclType = curMd.GetDeclaringType();
                            var curOwner = GetTypeFullName(mr, mr.GetTypeDefinition(curDeclType));
                            var curName = mr.GetString(curMd.Name);

                            if (curDeclType != tdh)
                            {
                                VisitInternalType(curDeclType);
                            }

                            var refs = InspectMethod(pe, mr, current, provider, out var internalCalls, out var stateMachines);
                            foreach (var r in refs)
                            {
                                if (IsRestrictedSideType(r, RestrictedNamespaces))
                                {
                                    var origin = current == mdh
                                        ? $"{typeName}.{mName}"
                                        : $"{typeName}.{mName} -> {curOwner}.{curName}";
                                    EmitViolation(origin, r, "Move client-only code into StartClientSide(ICoreClientAPI) or a client-only ModSystem.");
                                }
                                else if (typeDefByFullName.TryGetValue(r, out var refTdh))
                                {
                                    VisitInternalType(refTdh);
                                }
                            }

                            foreach (var smName in stateMachines)
                            {
                                if (typeDefByFullName.TryGetValue(smName, out var smTdh))
                                {
                                    VisitInternalType(smTdh);
                                }
                            }

                            foreach (var callee in internalCalls)
                            {
                                if (seen.Add(callee)) queue.Enqueue(callee);
                            }
                        }
                    }
                    else if (SharedJitModSystemMethods.Contains(mName))
                    {
                        // Direct method body/signature/local check (JIT resolves all referenced types on Server entry)
                        var refs = InspectMethod(pe, mr, mdh, provider, out _, out var stateMachines);
                        foreach (var r in refs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
                        {
                            EmitViolation(
                                $"{typeName}.{mName}",
                                r,
                                "Move client-only references into StartClientSide(ICoreClientAPI) or a separate [MethodImpl(MethodImplOptions.NoInlining)] helper method so the Server JIT does not resolve client types.");
                        }

                        InspectDirectStateMachines(pe, mr, typeName, mName, stateMachines, typeDefByFullName, provider, EmitViolation,
                            "Move client-only references into StartClientSide(ICoreClientAPI) or a separate [MethodImpl(MethodImplOptions.NoInlining)] helper method so the Server JIT does not resolve client types.");
                    }
                }
            }
            else if (isGameplay)
            {
                CheckTypeHeaderAndFields(mr, td, typeName, provider, StrictFieldNamespaces, (loc, target) =>
                    EmitViolation(loc, target, "Isolate OpenTK/Cairo/Vintagestory.Client fields from shared Block/Item/Entity classes."));

                foreach (var mdh in td.GetMethods())
                {
                    var mName = mr.GetString(mr.GetMethodDefinition(mdh).Name);
                    if (!SharedGameplayMethods.Contains(mName)) continue;

                    var refs = InspectMethod(pe, mr, mdh, provider, out _, out var stateMachines);
                    foreach (var r in refs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
                    {
                        EmitViolation(
                            $"{typeName}.{mName}",
                            r,
                            "Move client-only references out of shared constructor/OnLoaded into a separate client helper method guarded by api.Side == EnumAppSide.Client.");
                    }

                    InspectDirectStateMachines(pe, mr, typeName, mName, stateMachines, typeDefByFullName, provider, EmitViolation,
                        "Move client-only references out of shared constructor/OnLoaded into a separate client helper method guarded by api.Side == EnumAppSide.Client.");
                }
            }
        }

        return diagnostics;
    }

    private static void CheckTypeHeaderAndFields(
        MetadataReader mr,
        TypeDefinition td,
        string typeName,
        FullTypeNameProvider provider,
        string[] restrictedPrefixes,
        Action<string, string> onViolation)
    {
        var baseName = ResolveHandleTypeName(mr, td.BaseType);
        if (IsRestrictedSideType(baseName, restrictedPrefixes))
        {
            onViolation(typeName, baseName);
        }

        foreach (var ifaceHandle in td.GetInterfaceImplementations())
        {
            var iface = mr.GetInterfaceImplementation(ifaceHandle);
            var ifaceName = ResolveHandleTypeName(mr, iface.Interface);
            if (IsRestrictedSideType(ifaceName, restrictedPrefixes))
            {
                onViolation(typeName, ifaceName);
            }
        }

        foreach (var fdh in td.GetFields())
        {
            var fd = mr.GetFieldDefinition(fdh);
            var fieldName = mr.GetString(fd.Name);
            try
            {
                var sigType = fd.DecodeSignature(provider, genericContext: null);
                foreach (var extracted in ExtractTypeNames(sigType))
                {
                    if (IsRestrictedSideType(extracted, restrictedPrefixes))
                    {
                        onViolation($"{typeName}.{fieldName}", extracted);
                    }
                }
            }
            catch
            {
                // Ignore unresolvable generic/custom field signatures
            }
        }
    }

    private static List<string> InspectMethod(
        PEReader pe,
        MetadataReader mr,
        MethodDefinitionHandle mdh,
        FullTypeNameProvider provider,
        out List<MethodDefinitionHandle> internalCalls) =>
        InspectMethod(pe, mr, mdh, provider, out internalCalls, out _);

    private static List<string> InspectMethod(
        PEReader pe,
        MetadataReader mr,
        MethodDefinitionHandle mdh,
        FullTypeNameProvider provider,
        out List<MethodDefinitionHandle> internalCalls,
        out List<string> stateMachines)
    {
        var referencedTypes = new List<string>();
        internalCalls = new List<MethodDefinitionHandle>();
        stateMachines = new List<string>();
        var md = mr.GetMethodDefinition(mdh);

        foreach (var cah in md.GetCustomAttributes())
        {
            var ca = mr.GetCustomAttribute(cah);
            var attrType = ca.Constructor.Kind switch
            {
                HandleKind.MemberReference => ResolveHandleTypeName(mr, mr.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent),
                HandleKind.MethodDefinition => GetTypeFullName(mr, mr.GetTypeDefinition(mr.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType())),
                _ => ""
            };

            if (attrType is "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute")
            {
                try
                {
                    var decoded = ca.DecodeValue(StateMachineAttrProvider);
                    if (decoded.FixedArguments.Length > 0 && decoded.FixedArguments[0].Value is string smType && !string.IsNullOrWhiteSpace(smType))
                    {
                        stateMachines.Add(smType);
                    }
                }
                catch { }
            }
        }

        // 1. Method signature (return type + parameters)
        try
        {
            var sig = md.DecodeSignature(provider, genericContext: null);
            referencedTypes.AddRange(ExtractTypeNames(sig.ReturnType));
            foreach (var p in sig.ParameterTypes)
            {
                referencedTypes.AddRange(ExtractTypeNames(p));
            }
        }
        catch { }

        // 2. Method body (locals + CIL instruction metadata tokens)
        if (md.RelativeVirtualAddress == 0)
        {
            return referencedTypes;
        }

        MethodBodyBlock body;
        try
        {
            body = pe.GetMethodBody(md.RelativeVirtualAddress);
        }
        catch
        {
            return referencedTypes;
        }

        if (!body.LocalSignature.IsNil)
        {
            try
            {
                var localSig = mr.GetStandaloneSignature(body.LocalSignature);
                var locals = localSig.DecodeLocalSignature(provider, genericContext: null);
                foreach (var loc in locals)
                {
                    referencedTypes.AddRange(ExtractTypeNames(loc));
                }
            }
            catch { }
        }

        var il = body.GetILBytes();
        if (il is null || il.Length == 0)
        {
            return referencedTypes;
        }

        foreach (var token in ExtractCilMetadataTokens(il))
        {
            EntityHandle handle;
            try
            {
                handle = MetadataTokens.EntityHandle(token);
            }
            catch
            {
                continue;
            }

            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                {
                    var calleeHandle = (MethodDefinitionHandle)handle;
                    internalCalls.Add(calleeHandle);
                    AddMethodDefSignatureTypes(mr, calleeHandle, provider, referencedTypes);
                    break;
                }
                case HandleKind.MethodSpecification:
                {
                    var ms = mr.GetMethodSpecification((MethodSpecificationHandle)handle);
                    try
                    {
                        var genArgs = ms.DecodeSignature(provider, genericContext: null);
                        foreach (var ga in genArgs)
                        {
                            referencedTypes.AddRange(ExtractTypeNames(ga));
                        }
                    }
                    catch { }

                    if (ms.Method.Kind == HandleKind.MethodDefinition)
                    {
                        var calleeHandle = (MethodDefinitionHandle)ms.Method;
                        internalCalls.Add(calleeHandle);
                        AddMethodDefSignatureTypes(mr, calleeHandle, provider, referencedTypes);
                    }
                    else if (ms.Method.Kind == HandleKind.MemberReference)
                    {
                        AddMemberRefTypes(mr, (MemberReferenceHandle)ms.Method, provider, referencedTypes);
                    }
                    break;
                }
                case HandleKind.MemberReference:
                    AddMemberRefTypes(mr, (MemberReferenceHandle)handle, provider, referencedTypes);
                    break;
                case HandleKind.TypeReference:
                case HandleKind.TypeDefinition:
                case HandleKind.TypeSpecification:
                    var tName = ResolveHandleTypeName(mr, handle);
                    referencedTypes.AddRange(ExtractTypeNames(tName));
                    break;
            }
        }

        return referencedTypes;
    }

    private static bool IsSharedGameplayBaseType(string baseTypeName)
    {
        if (string.IsNullOrEmpty(baseTypeName)) return false;
        var dot = baseTypeName.LastIndexOf('.');
        var shortName = dot >= 0 ? baseTypeName[(dot + 1)..] : baseTypeName;
        if (SharedGameplayBaseTypes.Contains(shortName))
        {
            return true;
        }

        if (baseTypeName.StartsWith("Vintagestory.", StringComparison.Ordinal))
        {
            foreach (var prefix in SharedGameplayBasePrefixes)
            {
                if (shortName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void AddMethodDefSignatureTypes(
        MetadataReader mr,
        MethodDefinitionHandle handle,
        FullTypeNameProvider provider,
        List<string> referencedTypes)
    {
        try
        {
            var sig = mr.GetMethodDefinition(handle).DecodeSignature(provider, genericContext: null);
            referencedTypes.AddRange(ExtractTypeNames(sig.ReturnType));
            foreach (var p in sig.ParameterTypes)
            {
                referencedTypes.AddRange(ExtractTypeNames(p));
            }
        }
        catch { }
    }

    private static void AddMemberRefTypes(
        MetadataReader mr,
        MemberReferenceHandle handle,
        FullTypeNameProvider provider,
        List<string> referencedTypes)
    {
        var mref = mr.GetMemberReference(handle);
        var parentName = ResolveHandleTypeName(mr, mref.Parent);
        referencedTypes.AddRange(ExtractTypeNames(parentName));

        try
        {
            if (mref.GetKind() == MemberReferenceKind.Method)
            {
                var sig = mref.DecodeMethodSignature(provider, genericContext: null);
                referencedTypes.AddRange(ExtractTypeNames(sig.ReturnType));
                foreach (var p in sig.ParameterTypes)
                {
                    referencedTypes.AddRange(ExtractTypeNames(p));
                }
            }
            else if (mref.GetKind() == MemberReferenceKind.Field)
            {
                var fType = mref.DecodeFieldSignature(provider, genericContext: null);
                referencedTypes.AddRange(ExtractTypeNames(fType));
            }
        }
        catch { }
    }

    /// <summary>
    /// Decodes ECMA-335 CIL instruction stream and yields all 32-bit metadata token operands.
    /// </summary>
    internal static IEnumerable<int> ExtractCilMetadataTokens(byte[] il)
    {
        int i = 0;
        while (i < il.Length)
        {
            byte op = il[i++];
            if (op == 0xFE)
            {
                if (i >= il.Length) yield break;
                byte op2 = il[i++];
                var size2 = GetTwoByteOperandSize(op2, out bool isToken2);
                if (size2 < 0 || i + size2 > il.Length) yield break;
                if (isToken2)
                {
                    yield return BitConverter.ToInt32(il, i);
                }
                i += size2;
                continue;
            }

            if (op == 0x45) // switch: 4-byte count N followed by N 4-byte targets
            {
                if (i + 4 > il.Length) yield break;
                uint count = BitConverter.ToUInt32(il, i);
                i += 4;
                long jumpBytes = (long)count * 4;
                if (i + jumpBytes > il.Length) yield break;
                i += (int)jumpBytes;
                continue;
            }

            var size = GetSingleByteOperandSize(op, out bool isToken);
            if (size < 0 || i + size > il.Length) yield break;
            if (isToken)
            {
                yield return BitConverter.ToInt32(il, i);
            }
            i += size;
        }
    }

    private static int GetSingleByteOperandSize(byte op, out bool isToken)
    {
        isToken = false;
        switch (op)
        {
            // 1-byte operands (short var, short branch, short inline I)
            case 0x0E: case 0x0F: case 0x10: case 0x11: case 0x12: case 0x13:
            case 0x1F:
            case >= 0x2B and <= 0x37:
            case 0xDE:
                return 1;

            // 4-byte metadata token operands (call, calli, callvirt, newobj, ldobj, castclass, isinst, unbox, ldfld..stsfld, stobj, box, newarr, ldelema, ldelem, stelem, unbox.any, refanyval, mkrefany, ldtoken, jmp)
            case 0x27: case 0x28: case 0x29: case 0x6F: case 0x70: case 0x71:
            case 0x73: case 0x74: case 0x75: case 0x79: case 0x7B: case 0x7C:
            case 0x7D: case 0x7E: case 0x7F: case 0x80: case 0x81: case 0x8C:
            case 0x8D: case 0x8F: case 0xA3: case 0xA4: case 0xA5: case 0xC2:
            case 0xC6: case 0xD0:
                isToken = true;
                return 4;

            // 4-byte non-token operands (ldc.i4, ldc.r4, ldstr, long branches)
            case 0x20: case 0x22: case 0x72:
            case >= 0x38 and <= 0x44:
            case 0xDD:
                return 4;

            // 8-byte operands (ldc.i8, ldc.r8)
            case 0x21: case 0x23:
                return 8;

            default:
                return 0;
        }
    }

    private static int GetTwoByteOperandSize(byte op2, out bool isToken)
    {
        isToken = false;
        switch (op2)
        {
            // 4-byte token (ldftn, ldvirtftn, initobj, constrained., sizeof)
            case 0x06: case 0x07: case 0x15: case 0x16: case 0x1C:
                isToken = true;
                return 4;

            // 2-byte var (ldarg, ldarga, starg, ldloc, ldloca, stloc)
            case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E:
                return 2;

            // 1-byte (unaligned., no.)
            case 0x12: case 0x19:
                return 1;

            default:
                return 0;
        }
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
            return mr.GetTypeSpecification(handle).DecodeSignature(new FullTypeNameProvider(), genericContext: null);
        }
        catch
        {
            return "";
        }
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

    internal static IEnumerable<string> ExtractTypeNames(string formatted)
    {
        if (string.IsNullOrWhiteSpace(formatted)) yield break;
        foreach (var part in formatted.Split(['<', '>', ',', '[', ']', '&', '*', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            yield return part.Trim();
        }
    }

    private static bool IsRestrictedSideType(string fullTypeName, string[] prefixes) =>
        !SharedTypesInClientNamespace.Contains(fullTypeName) && MatchesAnyNamespace(fullTypeName, prefixes);

    internal static bool MatchesAnyNamespace(string fullTypeName, string[] prefixes)
    {
        if (string.IsNullOrEmpty(fullTypeName)) return false;
        foreach (var p in prefixes)
        {
            if (fullTypeName.Equals(p, StringComparison.Ordinal) ||
                fullTypeName.StartsWith(p + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    internal sealed class FullTypeNameProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetTypeFullName(reader, reader.GetTypeDefinition(handle));
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            GetTypeRefFullName(reader, reader.GetTypeReference(handle));
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string GetSZArrayType(string elementType) => $"{elementType}[]";
        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[]";
        public string GetByReferenceType(string elementType) => $"{elementType}&";
        public string GetPointerType(string elementType) => $"{elementType}*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType},{modifier}";
    }

    private static void InspectDirectStateMachines(
        PEReader pe,
        MetadataReader mr,
        string typeName,
        string methodName,
        List<string> stateMachines,
        Dictionary<string, TypeDefinitionHandle> typeDefByFullName,
        FullTypeNameProvider provider,
        Action<string, string, string> emitViolation,
        string suggestion)
    {
        foreach (var smName in stateMachines)
        {
            if (!typeDefByFullName.TryGetValue(smName, out var smTdh)) continue;
            var smTd = mr.GetTypeDefinition(smTdh);
            CheckTypeHeaderAndFields(mr, smTd, smName, provider, RestrictedNamespaces, (loc, target) =>
                emitViolation($"{typeName}.{methodName} -> {loc}", target, suggestion));

            foreach (var smMdh in smTd.GetMethods())
            {
                var smMethodName = mr.GetString(mr.GetMethodDefinition(smMdh).Name);
                if (smMethodName != "MoveNext") continue;
                var smRefs = InspectMethod(pe, mr, smMdh, provider, out _, out _);
                foreach (var r in smRefs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
                {
                    emitViolation($"{typeName}.{methodName} -> {smName}.{smMethodName}", r, suggestion);
                }
            }
        }
    }

    private static readonly StateMachineCustomAttrProvider StateMachineAttrProvider = new();

    private sealed class StateMachineCustomAttrProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => $"{elementType}[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetTypeFullName(reader, reader.GetTypeDefinition(handle));
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            GetTypeRefFullName(reader, reader.GetTypeReference(handle));
        public string GetTypeFromSerializedName(string name) => name.Split(',')[0].Trim();
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => type == "System.Type";
    }
}
