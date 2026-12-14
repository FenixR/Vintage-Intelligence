namespace VSModToolkit.Core.Assets;

public sealed record AssetIndexStats(
    string VersionId,
    int TotalAssets,
    int JsonAssets,
    int ModZipCount,
    long ElapsedMs,
    string CachePath);

public sealed record AssetSummary(
    string Domain,
    string Category,
    string RelativePath,
    string FullAssetPath,
    string SourceModId,
    string OriginType,
    long SizeBytes);

public sealed record AssetSearchResult(
    string VersionId,
    int TotalMatches,
    IReadOnlyList<AssetSummary> Items,
    IReadOnlyList<string> AvailableDomains,
    IReadOnlyList<string> AvailableCategories,
    IReadOnlyList<string> Suggestions);

public sealed record AssetReadResult(
    string VersionId,
    string FullAssetPath,
    string SourceModId,
    string OriginType,
    string OriginPath,
    int TotalLines,
    int StartLine,
    int EndLine,
    string Content);

public sealed record VanillaAssetDiffRow(
    string FullAssetPath,
    string Domain,
    string Category,
    string OriginPath,
    string Extension,
    long SizeBytes,
    string Snippet);
