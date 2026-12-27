using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed partial class PatchTools(JsonPatchSimulatorService simulator)
{
    [McpServerTool(Name = "vs_simulate_patches", Title = "Simulate Vintage Story JsonPatch & Modpack Load Order")]
    [Description(
        "Dry-run Vintage Story JSON patches (add, addmerge, addeach, remove, replace, copy, move; wildcard file; dependsOn; condition; side; enabled; compatibility/<modid>/ remapping) " +
        "against indexed vanilla assets and optional modpack load order. Reports exact failing JSON pointer prefixes, earlier-mod collision attribution, and before/after diffs.")]
    public string SimulatePatches(
        [Description("Path to mod directory, packaged .zip mod archive, or standalone patch .json file.")] string modPath,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Simulated app side: 'Universal' (default), 'Server', or 'Client'.")] string side = "Universal",
        [Description("If true, also load and apply patches from the registered install's ModPaths in dependency load order.")] bool includeInstalledModpack = false,
        [Description("Optional paths to additional mod folders/.zips for load-order simulation (semicolon, OS path separator, or JSON string array).")] string? extraModPathsCsv = null,
        [Description("Optional comma- or semicolon-separated extra enabled mod IDs for dependsOn and compatibility/ checks.")] string? enabledModIdsCsv = null,
        [Description("Optional JSON object of simulated worldConfig key/values for condition checks (e.g. '{\"hideRocks\":true}').")] string? worldConfigJson = null,
        [Description("Optional substring filter to inspect only matching target asset paths.")] string? targetFilter = null,
        [Description("Include compact unified diffs for modified assets (default true).")] bool showDiffs = true)
    {
        try
        {
            var extraPaths = ParseExtraModPaths(extraModPathsCsv);
            var enabledIds = string.IsNullOrWhiteSpace(enabledModIdsCsv)
                ? null
                : enabledModIdsCsv.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var report = simulator.SimulatePatches(
                modPath, version, side, includeInstalledModpack, extraPaths, enabledIds, worldConfigJson, targetFilter);
            return FormatPatchReport(report, showDiffs);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatPatchReport(PatchSimulationReport report, bool showDiffs)
    {
        var sb = new StringBuilder();
        var status = report.ErrorCount == 0 && report.NotFoundCount == 0 ? "PASS" : "FAIL";
        sb.AppendLine($"[{status} | Mod: {report.TargetModId} | Target: {report.TargetVersion} | Side: {report.SimulatedSide} | Applied: {report.AppliedCount} | Skipped: {report.SkippedCount} | NotFound: {report.NotFoundCount} | Errors: {report.ErrorCount}]");
        if (report.LoadOrder.Count > 1)
            sb.AppendLine($"Load order ({report.LoadOrder.Count} mods): {string.Join(" -> ", report.LoadOrder)}");

        AppendPatchEntries(sb, report.Entries);
        if (showDiffs)
            AppendPatchDiffs(sb, report.ModifiedAssets);

        return sb.ToString().TrimEnd();
    }

    private static void AppendPatchEntries(StringBuilder sb, IReadOnlyList<PatchOutcomeEntry> entries)
    {
        if (entries.Count == 0) return;
        sb.AppendLine("| Status | Patch File | # | Op | Target Asset | Path | Message |");
        sb.AppendLine("| :--- | :--- | ---: | :--- | :--- | :--- | :--- |");
        foreach (var e in entries.Take(100))
        {
            sb.AppendLine($"| {e.Status} | `{e.PatchFile}` | {e.PatchIndex} | `{e.Op}` | `{e.TargetAsset}` | `{e.PointerPath}` | {ModTemplateHelpers.EscapeMarkdownCell(e.Message)} |");
        }
        if (entries.Count > 100)
            sb.AppendLine($"... ({entries.Count - 100} additional entries truncated)");
    }

    private static void AppendPatchDiffs(StringBuilder sb, IReadOnlyList<ModifiedAssetDiff> modifiedAssets)
    {
        foreach (var diff in modifiedAssets.Take(10))
        {
            sb.AppendLine();
            sb.AppendLine($"### Diff: `{diff.AssetPath}` (modified by: {string.Join(", ", diff.ModifiedByMods)})");
            sb.AppendLine("```diff");
            sb.AppendLine(diff.UnifiedDiff);
            sb.AppendLine("```");
        }
    }

    public static IReadOnlyList<string>? ParseExtraModPaths(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed.StartsWith('[')
            ? ParseJsonPathArray(trimmed)
            : ExtraPathSplitRegex().Split(trimmed)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToList();
    }

    private static List<string> ParseJsonPathArray(string trimmed)
    {
        JToken parsed;
        try
        {
            parsed = RelaxedJsonParser.Parse(trimmed);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Invalid JSON array for extraModPathsCsv: {ex.Message}");
        }

        if (parsed is not JArray arr)
            throw new InvalidOperationException("extraModPathsCsv starting with '[' must be a JSON string array.");

        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item.Type != JTokenType.String)
                throw new InvalidOperationException("extraModPathsCsv JSON array must contain only string paths.");
            var val = item.Value<string>()?.Trim();
            if (!string.IsNullOrEmpty(val))
                list.Add(val);
        }
        return list;
    }

    // Split on ';', newlines, or POSIX ':' followed by '/' when not a Windows drive prefix (e.g. C:/)
    [GeneratedRegex(@"[;\r\n]+|(?<!(?:^|[;\r\n\s])[A-Za-z]):(?=/)")]
    private static partial Regex ExtraPathSplitRegex();
}
