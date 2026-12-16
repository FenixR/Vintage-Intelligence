namespace VSModToolkit.Core.Porting;

public enum ApiDiffKind
{
    TypeAdded,
    TypeRemoved,
    TypeChanged,
    MemberAdded,
    MemberRemoved,
    MemberChanged,
    MemberObsoleted
}

public sealed record ApiDiffEntry(
    ApiDiffKind Kind,
    string AssemblyName,
    string FullTypeName,
    string? MemberSignature,
    string? BeforeDetail,
    string? AfterDetail,
    bool IsBreaking);

public enum AssetDiffKind
{
    AssetAdded,
    AssetRemoved,
    AssetSchemaChanged
}

public sealed record AssetDiffEntry(
    AssetDiffKind Kind,
    string FullAssetPath,
    string Domain,
    string Category,
    string? ChangeSummary);

public enum PortingSeverity
{
    Info,
    Warning,
    Error
}

public sealed record PortingFinding(
    string RuleId,
    PortingSeverity Severity,
    string FilePath,
    int? Line,
    string Message,
    string? Suggestion = null);

public sealed record StaticMigrationRule(
    string RuleId,
    string Title,
    string Summary,
    string Remediation);

public sealed record ObsoleteInfo(string? Message, bool IsError);

public sealed record ApiMemberSnapshot(
    string MemberKind,
    string Name,
    string Signature,
    string CanonicalKey,
    string ReturnOrFieldType,
    bool IsStatic,
    bool IsVirtual,
    bool IsAbstract,
    int GenericArity,
    int ParameterCount,
    IReadOnlyList<string> ParameterTypes,
    ObsoleteInfo? Obsolete,
    bool HasGetter = false,
    bool HasSetter = false);

public sealed record ApiTypeSnapshot(
    string AssemblyName,
    string FullTypeName,
    string Kind,
    string BaseType,
    string BaseTypeUninstantiated,
    bool IsSealed,
    bool IsAbstract,
    ObsoleteInfo? Obsolete,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<ApiMemberSnapshot> Members,
    IReadOnlyList<ApiMemberSnapshot> AllCallableMethods);

public sealed record BinaryApiSnapshot(
    string VersionId,
    IReadOnlyDictionary<string, ApiTypeSnapshot> TypesByFullName,
    IReadOnlyDictionary<string, string> ExportedTypeForwarders,
    IReadOnlySet<string>? ScopedTypeForwarders = null)
{
    public bool HasTypeForwarder(string fromAssemblyName, string fullTypeName) =>
        ScopedTypeForwarders is not null
            ? ScopedTypeForwarders.Contains($"{fromAssemblyName}|{fullTypeName}")
            : ExportedTypeForwarders.ContainsKey(fullTypeName);
}

public sealed record VersionDiffReport(
    string? FromVersionRequested,
    string? FromVersionResolved,
    string? ToVersionRequested,
    string? ToVersionResolved,
    bool LiveBinaryDiffExecuted,
    bool LiveAssetDiffExecuted,
    string? FallbackNotice,
    int TotalApiChanges,
    int BreakingApiChanges,
    IReadOnlyList<ApiDiffEntry> ApiChanges,
    int TotalAssetChanges,
    int TotalAssetAdded,
    int TotalAssetRemoved,
    int TotalAssetSchemaChanged,
    IReadOnlyList<AssetDiffEntry> AssetChanges,
    IReadOnlyList<string> Suggestions,
    string? AuditedModPath,
    string? AuditedModId,
    string? AuditedModSide,
    IReadOnlyList<PortingFinding> PortingFindings,
    IReadOnlyList<StaticMigrationRule> BuiltInMigrationRules)
{
    public int PortingErrorCount => PortingFindings.Count(f => f.Severity == PortingSeverity.Error);
    public int PortingWarningCount => PortingFindings.Count(f => f.Severity == PortingSeverity.Warning);
}
