using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace VSModToolkit.Core.Validation;

public static class NetworkContractScanner
{
    private static readonly string[] ClientOnlyNamespaces =
    [
        "Vintagestory.API.Client",
        "Vintagestory.Client",
        "Cairo",
        "OpenTK"
    ];

    private static readonly HashSet<string> SideSpecificStartMethods = new(StringComparer.Ordinal)
    {
        "StartServerSide",
        "StartClientSide"
    };

    private static readonly HashSet<string> ChannelRegistrationMethods = new(StringComparer.Ordinal)
    {
        "RegisterChannel",
        "RegisterMessageType"
    };

    public static IReadOnlyList<ValidationDiagnostic> ScanAssembly(
        string dllPath,
        string displayPath,
        string modSide,
        bool? requiredOnClient = null,
        bool? requiredOnServer = null)
    {
        var diagnostics = new List<ValidationDiagnostic>();
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs, PEStreamOptions.PrefetchEntireImage);
        if (!pe.HasMetadata)
        {
            return diagnostics;
        }

        var mr = pe.GetMetadataReader();
        var provider = new CilSideIsolationScanner.FullTypeNameProvider();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var registersNetworkChannel = false;

        foreach (var tdh in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(tdh);
            var typeName = CilSideIsolationScanner.GetTypeFullName(mr, td);

            if (TryGetProtoContractAttribute(mr, td.GetCustomAttributes(), out var hasImplicitFields))
            {
                InspectProtoContractType(mr, td, typeName, hasImplicitFields, displayPath, provider, emitted, diagnostics);
            }

            if (InspectTypeChannelCalls(pe, mr, td, typeName, displayPath, emitted, diagnostics))
            {
                registersNetworkChannel = true;
            }
        }

        if (registersNetworkChannel && (requiredOnClient == false || requiredOnServer == false))
        {
            EmitRequiredOnMismatch(displayPath, modSide, requiredOnClient, requiredOnServer, diagnostics);
        }

        return diagnostics;
    }

    private static bool InspectTypeChannelCalls(
        PEReader pe,
        MetadataReader mr,
        TypeDefinition td,
        string typeName,
        string displayPath,
        HashSet<string> emitted,
        List<ValidationDiagnostic> diagnostics)
    {
        var registersNetworkChannel = false;
        foreach (var mdh in td.GetMethods())
        {
            var md = mr.GetMethodDefinition(mdh);
            var methodName = mr.GetString(md.Name);
            var calls = FindChannelRegistrationCalls(pe, mr, md);
            if (calls.Count == 0)
            {
                continue;
            }

            registersNetworkChannel = true;
            if (!SideSpecificStartMethods.Contains(methodName))
            {
                continue;
            }

            foreach (var callName in calls)
            {
                var key = $"NET-CHANNEL-SIDE|{typeName}.{methodName}|{callName}";
                if (!emitted.Add(key)) continue;
                diagnostics.Add(new ValidationDiagnostic(
                    "NET-CHANNEL-SIDE",
                    ValidationSeverity.Warning,
                    displayPath,
                    null,
                    $"'{typeName}.{methodName}' calls '{callName}' inside a side-specific lifecycle method.",
                    "Register channels and message types in shared Start(ICoreAPI) so both sides match in name and order."));
            }
        }

        return registersNetworkChannel;
    }

    private static void EmitRequiredOnMismatch(
        string displayPath,
        string modSide,
        bool? requiredOnClient,
        bool? requiredOnServer,
        List<ValidationDiagnostic> diagnostics)
    {
        var flag = requiredOnClient == false && requiredOnServer == false
            ? "requiredOnClient and requiredOnServer are false"
            : requiredOnClient == false
                ? "requiredOnClient is false"
                : "requiredOnServer is false";
        diagnostics.Add(new ValidationDiagnostic(
            "NET-REQUIRED-ON-MISMATCH",
            ValidationSeverity.Warning,
            displayPath,
            null,
            $"Assembly registers network channels but modinfo.json sets {flag} (side: '{modSide}').",
            "Networked mods normally require both client and server; set requiredOnClient/requiredOnServer to true or remove unused channels."));
    }

    private static void InspectProtoContractType(
        MetadataReader mr,
        TypeDefinition td,
        string typeName,
        bool hasImplicitFields,
        string displayPath,
        CilSideIsolationScanner.FullTypeNameProvider provider,
        HashSet<string> emitted,
        List<ValidationDiagnostic> diagnostics)
    {
        var protoMemberCount = 0;

        foreach (var fdh in td.GetFields())
        {
            var fd = mr.GetFieldDefinition(fdh);
            if (HasAttribute(mr, fd.GetCustomAttributes(), "ProtoBuf.ProtoMemberAttribute"))
            {
                protoMemberCount++;
            }

            try
            {
                var fieldType = fd.DecodeSignature(provider, genericContext: null);
                EmitProtoClientTypes(fieldType, $"{typeName}.{mr.GetString(fd.Name)}", displayPath, emitted, diagnostics);
            }
            catch { }
        }

        foreach (var pdh in td.GetProperties())
        {
            var pd = mr.GetPropertyDefinition(pdh);
            if (HasAttribute(mr, pd.GetCustomAttributes(), "ProtoBuf.ProtoMemberAttribute"))
            {
                protoMemberCount++;
            }

            try
            {
                var propSig = pd.DecodeSignature(provider, genericContext: null);
                EmitProtoClientTypes(propSig.ReturnType, $"{typeName}.{mr.GetString(pd.Name)}", displayPath, emitted, diagnostics);
            }
            catch { }
        }

        if (protoMemberCount == 0 && !hasImplicitFields)
        {
            EmitProtoNoMembers(typeName, displayPath, emitted, diagnostics);
        }
    }

    private static void EmitProtoNoMembers(
        string typeName,
        string displayPath,
        HashSet<string> emitted,
        List<ValidationDiagnostic> diagnostics)
    {
        var key = $"NET-PROTO-NO-MEMBERS|{typeName}";
        if (!emitted.Add(key)) return;
        diagnostics.Add(new ValidationDiagnostic(
            "NET-PROTO-NO-MEMBERS",
            ValidationSeverity.Warning,
            displayPath,
            null,
            $"[ProtoContract] type '{typeName}' has zero [ProtoMember] fields or properties and no ImplicitFields setting.",
            "Add [ProtoMember(n)] attributes with stable tags, or set ImplicitFields on [ProtoContract]."));
    }

    private static void EmitProtoClientTypes(
        string formattedType,
        string memberLocation,
        string displayPath,
        HashSet<string> emitted,
        List<ValidationDiagnostic> diagnostics)
    {
        foreach (var refType in CilSideIsolationScanner.ExtractTypeNames(formattedType))
        {
            if (!CilSideIsolationScanner.MatchesAnyNamespace(refType, ClientOnlyNamespaces)) continue;
            var key = $"NET-PROTO-CLIENT-TYPE|{memberLocation}|{refType}";
            if (!emitted.Add(key)) continue;
            diagnostics.Add(new ValidationDiagnostic(
                "NET-PROTO-CLIENT-TYPE",
                ValidationSeverity.Error,
                displayPath,
                null,
                $"[ProtoContract] member '{memberLocation}' references client-only type '{refType}'.",
                "Keep network DTOs free of Vintagestory.API.Client, Cairo, and OpenTK types so dedicated servers can load and serialize them."));
        }
    }

    private static List<string> FindChannelRegistrationCalls(PEReader pe, MetadataReader mr, MethodDefinition md)
    {
        var found = new List<string>();
        if (md.RelativeVirtualAddress == 0)
        {
            return found;
        }

        MethodBodyBlock body;
        try
        {
            body = pe.GetMethodBody(md.RelativeVirtualAddress);
        }
        catch
        {
            return found;
        }

        var il = body.GetILBytes();
        if (il is null || il.Length == 0)
        {
            return found;
        }

        foreach (var token in CilSideIsolationScanner.ExtractCilMetadataTokens(il))
        {
            var name = TryResolveChannelRegistrationName(mr, token);
            if (name is not null)
                found.Add(name);
        }

        return found;
    }

    private static string? TryResolveChannelRegistrationName(MetadataReader mr, int token)
    {
        EntityHandle handle;
        try { handle = MetadataTokens.EntityHandle(token); }
        catch { return null; }

        var name = ResolveInvokedMethodName(mr, handle);
        return name is not null && ChannelRegistrationMethods.Contains(name) ? name : null;
    }

    private static string? ResolveInvokedMethodName(MetadataReader mr, EntityHandle handle) =>
        handle.Kind switch
        {
            HandleKind.MemberReference => mr.GetString(mr.GetMemberReference((MemberReferenceHandle)handle).Name),
            HandleKind.MethodDefinition => mr.GetString(mr.GetMethodDefinition((MethodDefinitionHandle)handle).Name),
            HandleKind.MethodSpecification => ResolveInvokedMethodName(mr, mr.GetMethodSpecification((MethodSpecificationHandle)handle).Method),
            _ => null
        };

    private static bool HasAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs, string targetFullName)
    {
        foreach (var ah in attrs)
        {
            var attr = mr.GetCustomAttribute(ah);
            if (string.Equals(GetAttributeTypeFullName(mr, attr), targetFullName, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryGetProtoContractAttribute(
        MetadataReader mr,
        CustomAttributeHandleCollection attrs,
        out bool hasImplicitFields)
    {
        hasImplicitFields = false;
        foreach (var ah in attrs)
        {
            var attr = mr.GetCustomAttribute(ah);
            if (!string.Equals(GetAttributeTypeFullName(mr, attr), "ProtoBuf.ProtoContractAttribute", StringComparison.Ordinal))
            {
                continue;
            }

            hasImplicitFields = HasNonZeroImplicitFields(mr, attr);
            return true;
        }
        return false;
    }

    private static bool HasNonZeroImplicitFields(MetadataReader mr, CustomAttribute attr)
    {
        try
        {
            var reader = mr.GetBlobReader(attr.Value);
            if (reader.Length < 4 || reader.ReadUInt16() != 0x0001)
            {
                return false;
            }

            var namedCount = reader.ReadUInt16();
            for (var i = 0; i < namedCount; i++)
            {
                _ = reader.ReadByte(); // FIELD (0x53) or PROPERTY (0x54)
                var typeCode = reader.ReadByte();
                if (typeCode == 0x55) // enum
                {
                    _ = reader.ReadSerializedString();
                }

                var argName = reader.ReadSerializedString();
                if (string.Equals(argName, "ImplicitFields", StringComparison.Ordinal))
                {
                    return reader.ReadInt32() != 0;
                }

                // Skip preceding named argument values so ImplicitFields can be read in any declaration order
                if (!TrySkipNamedArgValue(ref reader, typeCode))
                {
                    return false;
                }
            }
        }
        catch { }

        return false;
    }

    internal static bool TrySkipNamedArgValue(ref BlobReader reader, byte typeCode)
    {
        switch (typeCode)
        {
            case 0x02 or 0x04 or 0x05:
                _ = reader.ReadByte();
                return true;
            case 0x06 or 0x07:
                _ = reader.ReadUInt16();
                return true;
            case 0x08 or 0x09 or 0x0C or 0x55:
                _ = reader.ReadInt32();
                return true;
            case 0x0A or 0x0B or 0x0D:
                _ = reader.ReadInt64();
                return true;
            case 0x0E:
                _ = reader.ReadSerializedString();
                return true;
            default:
                return false;
        }
    }

    private static string? GetAttributeTypeFullName(MetadataReader mr, CustomAttribute attr)
    {
        if (attr.Constructor.Kind == HandleKind.MemberReference)
        {
            var mref = mr.GetMemberReference((MemberReferenceHandle)attr.Constructor);
            return CilSideIsolationScanner.ResolveHandleTypeName(mr, mref.Parent);
        }

        if (attr.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var md = mr.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
            return CilSideIsolationScanner.GetTypeFullName(mr, mr.GetTypeDefinition(md.GetDeclaringType()));
        }

        return null;
    }
}
