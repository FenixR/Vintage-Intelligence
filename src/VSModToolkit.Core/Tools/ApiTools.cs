using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class ApiTools(InstallRegistryService registry, ApiIndexService apiIndex, DecompilerService decompiler)
{
    [McpServerTool(Name = "vs_search_api", Title = "Search Vintage Story C# API & Vanilla Mod Types")]
    [Description(
        "Search indexed C# types, base classes, XML doc summaries (VintagestoryAPI.xml), members, and 1.23 polymorphic $type definitions " +
        "(e.g. AbilityAsset, StateTreeAsset, ActionDefinition, ModSystem, BlockBehavior) across VintagestoryAPI, VintagestoryLib, VSEssentials, VSSurvivalMod, VSCreativeMod, 0Harmony, and protobuf-net. " +
        "Call vs_decompile_type with the matched FullTypeName to inspect exact C# implementation. Never guess fullTypeName or member names before searching here.")]
    public string SearchApi(
        [Description("Optional search text matching type name, base type, XML summary, or member names.")] string? query = null,
        [Description("Optional assembly filter (e.g. 'VintagestoryAPI', 'VSEssentials', 'VSSurvivalMod', '0Harmony').")] string? assemblyName = null,
        [Description("Optional base class substring filter (e.g. 'ModSystem', 'BlockBehavior', 'ActionDefinition').")] string? baseType = null,
        [Description("Optional kind filter: 'class', 'interface', 'struct', or 'enum'.")] string? kind = null,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Maximum rows to return (1-200, default 25).")] int limit = 25,
        [Description("Return only total match count.")] bool countOnly = false,
        [Description("Force rebuild of the local SQLite API cache before searching.")] bool reindex = false)
    {
        try
        {
            var profile = registry.ResolveInstall(version);
            if (reindex)
                apiIndex.BuildOrRefreshIndex(profile);

            var res = apiIndex.SearchApi(profile, query, assemblyName, baseType, kind, limit, countOnly);
            return FormatSearchResult(res, query, assemblyName, baseType, kind, countOnly);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatSearchResult(
        ApiSearchResult res,
        string? query,
        string? assemblyName,
        string? baseType,
        string? kind,
        bool countOnly)
    {
        if (res.TotalMatches == 0)
            return FormatEmptySearch(res, query, assemblyName, baseType, kind);

        if (countOnly)
            return $"[Version: {res.VersionId} | Total: {res.TotalMatches}]";

        var sb = new StringBuilder();
        sb.AppendLine("| Full Type | Kind | Assembly | Base | Summary |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
        foreach (var item in res.Items)
        {
            var summary = item.Summary.Length > 120 ? item.Summary[..117] + "..." : item.Summary;
            sb.AppendLine($"| `{item.FullTypeName}` | {item.Kind} | {item.AssemblyName} | {item.BaseType} | {summary.Replace("|", "\\|")} |");
        }
        var truncated = res.TotalMatches > res.Items.Count ? " | TRUNCATED" : "";
        sb.Append($"[Version: {res.VersionId} | Total: {res.TotalMatches} | Returned: {res.Items.Count}{truncated}]");
        return sb.ToString();
    }

    private static string FormatEmptySearch(
        ApiSearchResult res,
        string? query,
        string? assemblyName,
        string? baseType,
        string? kind) =>
        ModTemplateHelpers.FormatEmptySearch(
            res.VersionId,
            $"No API types matched query='{query ?? "*"}', assembly='{assemblyName ?? "*"}', baseType='{baseType ?? "*"}', kind='{kind ?? "*"}'.",
            res.Suggestions,
            ("Available assemblies", res.AvailableAssemblies));

    [McpServerTool(Name = "vs_decompile_type", Title = "Decompile Vintage Story C# Type or Member")]
    [Description(
        "Decompile a Vintage Story API or vanilla mod C# type (or specific method/property via memberName) into readable C# source using ICSharpCode.Decompiler (ILSpy). " +
        "ALWAYS call vs_search_api first to locate the exact fullTypeName (avoid repeated miss guesses). Use parameter 'fullTypeName' (not 'typeName').")]
    public string DecompileType(
        [Description("Exact full type name (e.g. 'Vintagestory.ServerMods.NoObf.ModJsonPatchLoader').")] string? fullTypeName = null,
        [Description("Optional member name to decompile only matching methods/properties/fields (e.g. 'ApplyPatch').")] string? memberName = null,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Optional 1-based start line (default 1).")] int? startLine = null,
        [Description("Optional 1-based end line (default startLine + 249).")] int? endLine = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullTypeName))
                throw new ArgumentException("fullTypeName is required (use parameter 'fullTypeName', not 'typeName').", nameof(fullTypeName));

            var profile = registry.ResolveInstall(version);
            var location = apiIndex.FindTypeLocation(profile, fullTypeName);
            var canonicalName = location?.CanonicalFullTypeName ?? fullTypeName;
            var code = decompiler.DecompileType(profile, canonicalName, memberName, location?.AssemblyPath);

            var lines = code.Replace("\r\n", "\n").Split('\n');
            var totalLines = lines.Length;
            var s = Math.Clamp(startLine ?? 1, 1, Math.Max(1, totalLines));
            var e = Math.Clamp(endLine ?? Math.Min(totalLines, s + 249), s, Math.Max(1, totalLines));
            var sliced = string.Join('\n', lines.Skip(s - 1).Take(e - s + 1));

            return $"// {canonicalName}{(memberName is null ? "" : "." + memberName)} ({profile.VersionId} | lines {s}-{e} of {totalLines})\n{sliced}";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
