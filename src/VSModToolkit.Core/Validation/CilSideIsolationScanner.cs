using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

using VSModToolkit.Core.Shared;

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
        if (string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase)) return diagnostics;

        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs, PEStreamOptions.PrefetchEntireImage);
        if (!pe.HasMetadata) return diagnostics;

        var ctx = new SideScanContext(
            pe,
            pe.GetMetadataReader(),
            new FullTypeNameProvider(),
            displayPath,
            modSide,
            string.Equals(modSide, "Server", StringComparison.OrdinalIgnoreCase),
            diagnostics,
            new HashSet<string>(StringComparer.Ordinal),
            BuildTypeDefMap(pe.GetMetadataReader()));

        foreach (var tdh in ctx.Mr.TypeDefinitions)
            ScanTypeDefinition(ctx, tdh);

        return diagnostics;
    }

    private sealed record SideScanContext(
        PEReader Pe,
        MetadataReader Mr,
        FullTypeNameProvider Provider,
        string DisplayPath,
        string ModSide,
        bool IsServerOnly,
        List<ValidationDiagnostic> Diagnostics,
        HashSet<string> Emitted,
        Dictionary<string, TypeDefinitionHandle> TypeDefByFullName)
    {
        public void EmitViolation(string location, string referencedType, string suggestion)
        {
            if (!Emitted.Add($"{location}|{referencedType}")) return;
            Diagnostics.Add(new ValidationDiagnostic(
                "1.23-SIDE-VIOLATION", ValidationSeverity.Error, DisplayPath, null,
                $"Server-reachable member '{location}' references client-only type '{referencedType}' (mod side: {ModSide}).",
                suggestion));
        }
    }

    private static Dictionary<string, TypeDefinitionHandle> BuildTypeDefMap(MetadataReader mr)
    {
        var map = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
        foreach (var tdh in mr.TypeDefinitions)
        {
            var full = GetTypeFullName(mr, mr.GetTypeDefinition(tdh));
            if (!string.IsNullOrEmpty(full) && full != "<Module>")
                map[full] = tdh;
        }
        return map;
    }

    private static bool InheritsFrom(MetadataReader mr, TypeDefinitionHandle tdh, Func<string, bool> predicate)
    {
        var visited = new HashSet<TypeDefinitionHandle>();
        var cur = tdh;
        while (visited.Add(cur))
        {
            var td = mr.GetTypeDefinition(cur);
            if (td.BaseType.IsNil) return false;
            if (predicate(ResolveHandleTypeName(mr, td.BaseType))) return true;
            if (td.BaseType.Kind != HandleKind.TypeDefinition) return false;
            cur = (TypeDefinitionHandle)td.BaseType;
        }
        return false;
    }

    private static void ScanTypeDefinition(SideScanContext ctx, TypeDefinitionHandle tdh)
    {
        var td = ctx.Mr.GetTypeDefinition(tdh);
        var typeName = GetTypeFullName(ctx.Mr, td);
        if (typeName == "<Module>" || typeName.StartsWith('<')) return;

        if (ctx.IsServerOnly)
        {
            ScanServerOnlyType(ctx, td, typeName);
            return;
        }

        if (InheritsFrom(ctx.Mr, tdh, b => b is "Vintagestory.API.Common.ModSystem" or "ModSystem"))
            ScanStrictFieldType(ctx, td, typeName,
                "Do not store OpenTK/Cairo/Vintagestory.Client fields directly on a Universal ModSystem; isolate them in a client-only class instantiated from StartClientSide.",
                SharedJitModSystemMethods,
                "Move client-only references into StartClientSide(ICoreClientAPI) or a separate [MethodImpl(MethodImplOptions.NoInlining)] helper method so the Server JIT does not resolve client types.",
                tdh);
        else if (InheritsFrom(ctx.Mr, tdh, IsSharedGameplayBaseType))
            ScanStrictFieldType(ctx, td, typeName,
                "Isolate OpenTK/Cairo/Vintagestory.Client fields from shared Block/Item/Entity classes.",
                SharedGameplayMethods,
                "Move client-only references out of shared constructor/OnLoaded into a separate client helper method guarded by api.Side == EnumAppSide.Client.",
                null);
    }

    private static void ScanServerOnlyType(SideScanContext ctx, TypeDefinition td, string typeName)
    {
        CheckTypeHeaderAndFields(ctx.Mr, td, typeName, ctx.Provider, RestrictedNamespaces, (loc, target) =>
            ctx.EmitViolation(loc, target, "Remove client-only references from Server mods or change modinfo.json 'side' to 'Universal'/'Client'."));

        foreach (var mdh in td.GetMethods())
        {
            var refs = InspectMethod(ctx.Pe, ctx.Mr, mdh, ctx.Provider, out _);
            var mName = ctx.Mr.GetString(ctx.Mr.GetMethodDefinition(mdh).Name);
            foreach (var r in refs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
                ctx.EmitViolation($"{typeName}.{mName}", r, "Remove client-only references from Server mods or move them to a Client/Universal mod.");
        }
    }

    private static void ScanStrictFieldType(
        SideScanContext ctx,
        TypeDefinition td,
        string typeName,
        string fieldHint,
        HashSet<string> sharedMethods,
        string sharedHint,
        TypeDefinitionHandle? pureServerRoot)
    {
        CheckTypeHeaderAndFields(ctx.Mr, td, typeName, ctx.Provider, StrictFieldNamespaces, (loc, target) =>
            ctx.EmitViolation(loc, target, fieldHint));

        foreach (var mdh in td.GetMethods())
        {
            var mName = ctx.Mr.GetString(ctx.Mr.GetMethodDefinition(mdh).Name);
            if (pureServerRoot.HasValue && PureServerModSystemMethods.Contains(mName))
                WalkPureServerCallGraph(ctx, pureServerRoot.Value, typeName, mdh, mName);
            else if (sharedMethods.Contains(mName))
                ScanDirectEntryMethod(ctx, typeName, mdh, mName, sharedHint);
        }
    }

    private static void WalkPureServerCallGraph(SideScanContext ctx, TypeDefinitionHandle rootType, string typeName, MethodDefinitionHandle entryMdh, string mName)
    {
        var queue = new Queue<MethodDefinitionHandle>();
        var seen = new HashSet<MethodDefinitionHandle> { entryMdh };
        var seenTypes = new HashSet<TypeDefinitionHandle> { rootType };
        queue.Enqueue(entryMdh);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            ProcessPureServerMethod(ctx, rootType, typeName, entryMdh, mName, current, seen, seenTypes, queue);
        }
    }

    private static void ProcessPureServerMethod(
        SideScanContext ctx,
        TypeDefinitionHandle rootType,
        string typeName,
        MethodDefinitionHandle entryMdh,
        string mName,
        MethodDefinitionHandle current,
        HashSet<MethodDefinitionHandle> seen,
        HashSet<TypeDefinitionHandle> seenTypes,
        Queue<MethodDefinitionHandle> queue)
    {
        var curMd = ctx.Mr.GetMethodDefinition(current);
        var curDeclType = curMd.GetDeclaringType();
        if (curDeclType != rootType)
            VisitInternalType(ctx, typeName, mName, curDeclType, seen, seenTypes, queue);

        var curOwner = GetTypeFullName(ctx.Mr, ctx.Mr.GetTypeDefinition(curDeclType));
        var curName = ctx.Mr.GetString(curMd.Name);
        var refs = InspectMethod(ctx.Pe, ctx.Mr, current, ctx.Provider, out var internalCalls, out var stateMachines);

        foreach (var r in refs)
        {
            if (IsRestrictedSideType(r, RestrictedNamespaces))
            {
                var origin = current == entryMdh ? $"{typeName}.{mName}" : $"{typeName}.{mName} -> {curOwner}.{curName}";
                ctx.EmitViolation(origin, r, "Move client-only code into StartClientSide(ICoreClientAPI) or a client-only ModSystem.");
            }
            else if (ctx.TypeDefByFullName.TryGetValue(r, out var refTdh))
            {
                VisitInternalType(ctx, typeName, mName, refTdh, seen, seenTypes, queue);
            }
        }

        foreach (var smName in stateMachines)
        {
            if (ctx.TypeDefByFullName.TryGetValue(smName, out var smTdh))
                VisitInternalType(ctx, typeName, mName, smTdh, seen, seenTypes, queue);
        }

        foreach (var callee in internalCalls)
        {
            if (seen.Add(callee)) queue.Enqueue(callee);
        }
    }

    private static void VisitInternalType(
        SideScanContext ctx,
        string typeName,
        string mName,
        TypeDefinitionHandle refTdh,
        HashSet<MethodDefinitionHandle> seen,
        HashSet<TypeDefinitionHandle> seenTypes,
        Queue<MethodDefinitionHandle> queue)
    {
        if (!seenTypes.Add(refTdh)) return;
        var refTd = ctx.Mr.GetTypeDefinition(refTdh);
        CheckTypeHeaderAndFields(ctx.Mr, refTd, GetTypeFullName(ctx.Mr, refTd), ctx.Provider, RestrictedNamespaces, (loc, target) =>
            ctx.EmitViolation($"{typeName}.{mName} -> {loc}", target, "Move client-only fields/helpers out of server-reachable types into StartClientSide(ICoreClientAPI) or a client-only ModSystem."));

        if (!ctx.Mr.GetString(refTd.Name).StartsWith('<')) return;
        foreach (var smMethod in refTd.GetMethods())
        {
            if (seen.Add(smMethod)) queue.Enqueue(smMethod);
        }
    }

    private static void ScanDirectEntryMethod(SideScanContext ctx, string typeName, MethodDefinitionHandle mdh, string mName, string hint)
    {
        var refs = InspectMethod(ctx.Pe, ctx.Mr, mdh, ctx.Provider, out _, out var stateMachines);
        foreach (var r in refs.Where(t => IsRestrictedSideType(t, RestrictedNamespaces)))
            ctx.EmitViolation($"{typeName}.{mName}", r, hint);

        InspectDirectStateMachines(ctx.Pe, ctx.Mr, typeName, mName, stateMachines, ctx.TypeDefByFullName, ctx.Provider, ctx.EmitViolation, hint);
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
        internalCalls = [];
        stateMachines = CollectStateMachineTypes(mr, mr.GetMethodDefinition(mdh));
        var md = mr.GetMethodDefinition(mdh);

        AddMethodDefSignatureTypes(mr, mdh, provider, referencedTypes);
        if (md.RelativeVirtualAddress == 0) return referencedTypes;

        MethodBodyBlock body;
        try { body = pe.GetMethodBody(md.RelativeVirtualAddress); }
        catch { return referencedTypes; }

        AddLocalSignatureTypes(mr, body, provider, referencedTypes);
        var il = body.GetILBytes();
        if (il is null || il.Length == 0) return referencedTypes;

        InspectMethodIlTokens(mr, il, provider, internalCalls, referencedTypes);
        return referencedTypes;
    }

    private static List<string> CollectStateMachineTypes(MetadataReader mr, MethodDefinition md)
    {
        var stateMachines = new List<string>();
        foreach (var cah in md.GetCustomAttributes())
        {
            var ca = mr.GetCustomAttribute(cah);
            var attrType = ca.Constructor.Kind switch
            {
                HandleKind.MemberReference => ResolveHandleTypeName(mr, mr.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent),
                HandleKind.MethodDefinition => GetTypeFullName(mr, mr.GetTypeDefinition(mr.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType())),
                _ => ""
            };

            if (attrType is not ("System.Runtime.CompilerServices.AsyncStateMachineAttribute" or "System.Runtime.CompilerServices.IteratorStateMachineAttribute"))
                continue;

            if (TryDecodeStateMachineType(ca, out var smType))
                stateMachines.Add(smType);
        }
        return stateMachines;
    }

    private static bool TryDecodeStateMachineType(CustomAttribute ca, out string smType)
    {
        smType = "";
        try
        {
            var decoded = ca.DecodeValue(StateMachineAttrProvider);
            if (decoded.FixedArguments.Length > 0 && decoded.FixedArguments[0].Value is string s && !string.IsNullOrWhiteSpace(s))
            {
                smType = s;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void AddLocalSignatureTypes(MetadataReader mr, MethodBodyBlock body, FullTypeNameProvider provider, List<string> referencedTypes)
    {
        if (body.LocalSignature.IsNil) return;
        try
        {
            var locals = mr.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(provider, genericContext: null);
            foreach (var loc in locals) referencedTypes.AddRange(ExtractTypeNames(loc));
        }
        catch { }
    }

    private static void InspectMethodIlTokens(
        MetadataReader mr,
        byte[] il,
        FullTypeNameProvider provider,
        List<MethodDefinitionHandle> internalCalls,
        List<string> referencedTypes)
    {
        foreach (var token in ExtractCilMetadataTokens(il))
        {
            EntityHandle handle;
            try { handle = MetadataTokens.EntityHandle(token); }
            catch { continue; }

            InspectEntityHandleToken(mr, handle, provider, internalCalls, referencedTypes);
        }
    }

    private static void InspectEntityHandleToken(
        MetadataReader mr,
        EntityHandle handle,
        FullTypeNameProvider provider,
        List<MethodDefinitionHandle> internalCalls,
        List<string> referencedTypes)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var calleeHandle = (MethodDefinitionHandle)handle;
                internalCalls.Add(calleeHandle);
                AddMethodDefSignatureTypes(mr, calleeHandle, provider, referencedTypes);
                break;
            case HandleKind.MethodSpecification:
                InspectMethodSpecToken(mr, (MethodSpecificationHandle)handle, provider, internalCalls, referencedTypes);
                break;
            case HandleKind.MemberReference:
                AddMemberRefTypes(mr, (MemberReferenceHandle)handle, provider, referencedTypes);
                break;
            case HandleKind.TypeReference:
            case HandleKind.TypeDefinition:
            case HandleKind.TypeSpecification:
                referencedTypes.AddRange(ExtractTypeNames(ResolveHandleTypeName(mr, handle)));
                break;
        }
    }

    private static void InspectMethodSpecToken(
        MetadataReader mr,
        MethodSpecificationHandle handle,
        FullTypeNameProvider provider,
        List<MethodDefinitionHandle> internalCalls,
        List<string> referencedTypes)
    {
        var ms = mr.GetMethodSpecification(handle);
        try
        {
            foreach (var ga in ms.DecodeSignature(provider, genericContext: null))
                referencedTypes.AddRange(ExtractTypeNames(ga));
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
    private static readonly HashSet<byte> SingleByte1ByteOps =
    [
        0x0E, 0x0F, 0x10, 0x11, 0x12, 0x13, 0x1F, 0xDE,
        0x2B, 0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37
    ];

    private static readonly HashSet<byte> SingleByteTokenOps =
    [
        0x27, 0x28, 0x29, 0x6F, 0x70, 0x71, 0x73, 0x74, 0x75, 0x79,
        0x7B, 0x7C, 0x7D, 0x7E, 0x7F, 0x80, 0x81, 0x8C, 0x8D, 0x8F,
        0xA3, 0xA4, 0xA5, 0xC2, 0xC6, 0xD0
    ];

    private static readonly HashSet<byte> SingleByte4ByteOps =
    [
        0x20, 0x22, 0x72, 0xDD,
        0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44
    ];

    private static readonly HashSet<byte> SingleByte8ByteOps = [0x21, 0x23];

    private static readonly HashSet<byte> TwoByteTokenOps = [0x06, 0x07, 0x15, 0x16, 0x1C];
    private static readonly HashSet<byte> TwoByte2ByteOps = [0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E];
    private static readonly HashSet<byte> TwoByte1ByteOps = [0x12, 0x19];

    internal static IEnumerable<int> ExtractCilMetadataTokens(byte[] il)
    {
        int i = 0;
        while (i < il.Length)
        {
            byte op = il[i++];
            if (op == 0x45)
            {
                if (!TrySkipSwitchOperand(il, ref i)) yield break;
                continue;
            }

            if (!TryDecodeOperand(il, op, ref i, out var token)) yield break;
            if (token.HasValue) yield return token.Value;
        }
    }

    private static bool TrySkipSwitchOperand(byte[] il, ref int i)
    {
        if (i + 4 > il.Length) return false;
        long jumpBytes = (long)BitConverter.ToUInt32(il, i) * 4;
        i += 4;
        if (i + jumpBytes > il.Length) return false;
        i += (int)jumpBytes;
        return true;
    }

    private static bool TryDecodeOperand(byte[] il, byte op, ref int i, out int? token)
    {
        token = null;
        bool isToken = false;
        var size = op == 0xFE
            ? (i < il.Length ? GetOperandSize(il[i++], isTwoByte: true, out isToken) : -1)
            : GetOperandSize(op, isTwoByte: false, out isToken);

        if (size < 0 || i + size > il.Length) return false;
        if (isToken) token = BitConverter.ToInt32(il, i);
        i += size;
        return true;
    }

    private static int GetOperandSize(byte op, bool isTwoByte, out bool isToken)
    {
        var tokenOps = isTwoByte ? TwoByteTokenOps : SingleByteTokenOps;
        isToken = tokenOps.Contains(op);
        if (isToken) return 4;
        if (isTwoByte)
            return TwoByte2ByteOps.Contains(op) ? 2 : TwoByte1ByteOps.Contains(op) ? 1 : 0;
        return SingleByte1ByteOps.Contains(op) ? 1
            : SingleByte4ByteOps.Contains(op) ? 4
            : SingleByte8ByteOps.Contains(op) ? 8 : 0;
    }

    internal static string ResolveHandleTypeName(MetadataReader mr, EntityHandle handle) =>
        MetadataNameHelpers.ResolveHandleTypeName(mr, handle, TryDecodeTypeSpec);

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

    internal static string GetTypeRefFullName(MetadataReader mr, TypeReference tr) =>
        MetadataNameHelpers.GetTypeRefFullName(mr, tr);

    internal static string GetTypeFullName(MetadataReader mr, TypeDefinition td) =>
        MetadataNameHelpers.GetTypeFullName(mr, td);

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

    internal static void InspectDirectStateMachines(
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
