using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class AssetTools(InstallRegistryService registry, AssetIndexService assets)
{
    [McpServerTool(Name = "vs_search_assets", Title = "Search Vintage Story Vanilla and Modpack Assets")]
    [Description(
        "Search indexed Vintage Story assets (blocktypes, itemtypes, patches, recipes, entities, abilities, statetrees, shapes, textures, lang, compatibility) " +
        "across vanilla folders and optionally installed modpack .zip archives. Use vs_read_asset to inspect matched files. " +
        "Args: query (path or JSON content text), domain (e.g. 'game', 'survival', 'creative', or modid), category (e.g. 'patches', 'blocktypes', 'abilities'), " +
        "sourceModId ('vanilla' or modid), version (registered VS version or alias), limit (default 25), countOnly (bool), reindex (bool), includeModPaths (bool).")]
    public string SearchAssets(
        [Description("Optional path substring, wildcard, or JSON content search query.")] string? query = null,
        [Description("Optional asset domain filter (e.g. 'survival', 'game', 'creative', or a modid).")] string? domain = null,
        [Description("Optional top-level asset category (e.g. 'blocktypes', 'patches', 'recipes', 'abilities', 'statetrees').")] string? category = null,
        [Description("Optional source origin filter ('vanilla' or a specific modid).")] string? sourceModId = null,
        [Description("Optional registered Vintage Story version or alias (defaults to active default install).")] string? version = null,
        [Description("Maximum rows to return (1-200, default 25).")] int limit = 25,
        [Description("Return only total match count without rows.")] bool countOnly = false,
        [Description("Force rebuild of the local SQLite asset cache before searching.")] bool reindex = false,
        [Description("Include registered ModPaths (.zip mods and unpacked mod folders) when building/rebuilding index.")] bool includeModPaths = false)
    {
        try
        {
            var profile = registry.ResolveInstall(version);
            if (reindex)
                assets.BuildOrRefreshIndex(profile, includeModPaths);

            var res = assets.SearchAssets(profile, query, domain, category, sourceModId, limit, countOnly, includeModPaths);
            return FormatSearchResult(res, profile, query, domain, category, sourceModId, countOnly, includeModPaths);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatSearchResult(
        AssetSearchResult res,
        VsInstallProfile profile,
        string? query,
        string? domain,
        string? category,
        string? sourceModId,
        bool countOnly,
        bool includeModPaths)
    {
        if (res.TotalMatches == 0)
            return FormatEmptySearch(res, profile, query, domain, category, sourceModId, includeModPaths);

        if (countOnly)
            return $"[Version: {res.VersionId} | Total: {res.TotalMatches}]";

        var sb = new StringBuilder();
        sb.AppendLine("| Asset Path | Category | Source | Origin | Size |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | ---: |");
        foreach (var item in res.Items)
        {
            sb.AppendLine($"| `{item.FullAssetPath}` | {item.Category} | {item.SourceModId} | {item.OriginType} | {item.SizeBytes} |");
        }
        var truncated = res.TotalMatches > res.Items.Count ? " | TRUNCATED" : "";
        sb.Append($"[Version: {res.VersionId} | Total: {res.TotalMatches} | Returned: {res.Items.Count}{truncated}]");
        return sb.ToString();
    }

    private static string FormatEmptySearch(
        AssetSearchResult res,
        VsInstallProfile profile,
        string? query,
        string? domain,
        string? category,
        string? sourceModId,
        bool includeModPaths)
    {
        var body = ModTemplateHelpers.FormatEmptySearch(
            res.VersionId,
            $"No assets matched query='{query ?? "*"}', domain='{domain ?? "*"}', category='{category ?? "*"}', sourceModId='{sourceModId ?? "*"}'.",
            res.Suggestions,
            ("Available domains", res.AvailableDomains),
            ("Available categories", res.AvailableCategories));
        return !includeModPaths && profile.ModPaths.Count > 0
            ? $"{body}\nTip: Pass reindex=true and includeModPaths=true to also index installed modpack .zip archives."
            : body;
    }

    [McpServerTool(Name = "vs_read_asset", Title = "Read Vintage Story Asset File")]
    [Description(
        "Read a Vintage Story vanilla or modpack asset (from folder or .zip archive) by domain:path (e.g. 'survival:patches/fallingblocks.json'). " +
        "Supports relaxed Newtonsoft.Json normalization for vanilla files with unquoted keys/comments and line-range slicing. " +
        "Call vs_search_assets first if unsure of the exact domain:path. Use parameter 'assetPath' (not 'path').")]
    public string ReadAsset(
        [Description("Asset location in 'domain:path' format (e.g. 'survival:patches/fallingblocks.json'). Defaults to 'game:' if domain omitted.")] string? assetPath = null,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Optional source filter ('vanilla' or specific modid) when multiple mods override the same asset.")] string? sourceModId = null,
        [Description("Optional 1-based start line (default 1).")] int? startLine = null,
        [Description("Optional 1-based end line (default startLine + 249).")] int? endLine = null,
        [Description("If true and asset is .json, parse via relaxed Newtonsoft.Json and emit strict formatted JSON.")] bool normalizeJson = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(assetPath))
                throw new ArgumentException("assetPath is required (use parameter 'assetPath', not 'path', e.g. 'survival:patches/fallingblocks.json').", nameof(assetPath));

            var profile = registry.ResolveInstall(version);
            var res = assets.ReadAsset(profile, assetPath, sourceModId, startLine, endLine, normalizeJson);
            return $"# {res.FullAssetPath} ({res.VersionId} | source: {res.SourceModId} | {res.OriginType} | lines {res.StartLine}-{res.EndLine} of {res.TotalLines})\n" +
                   res.Content;
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
