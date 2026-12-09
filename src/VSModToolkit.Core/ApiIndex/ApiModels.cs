namespace VSModToolkit.Core.ApiIndex;

public sealed record ApiIndexStats(
    string VersionId,
    int AssembliesIndexed,
    int TotalTypes,
    int TotalMembers,
    int XmlDocsLoaded,
    long ElapsedMs,
    string CachePath);

public sealed record ApiTypeSummary(
    string AssemblyName,
    string Namespace,
    string TypeName,
    string FullTypeName,
    string Kind,
    string BaseType,
    string Summary,
    string MembersPreview);

public sealed record ApiSearchResult(
    string VersionId,
    int TotalMatches,
    IReadOnlyList<ApiTypeSummary> Items,
    IReadOnlyList<string> AvailableAssemblies,
    IReadOnlyList<string> Suggestions);
