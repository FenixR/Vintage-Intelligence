using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Patches;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class PatchTools
{
    private readonly JsonPatchSimulatorService _simulator;

    public PatchTools(JsonPatchSimulatorService simulator)
    {
        _simulator = simulator;
    }

    [McpServerTool(Name = "vs_simulate_patches", Title = "Simulate Vintage Story JsonPatch & Modpack Load Order")]
    [Description(
        "Dry-run Vintage Story JSON patches (add, addmerge, addeach, remove, replace, copy, move; wildcard file; dependsOn; condition; side; enabled; compatibility/<modid>/ remapping) " +
        "against indexed vanilla assets and optional modpack load order. Reports exact failing JSON pointer prefixes, earlier-mod collision attribution, and before/after diffs.")]
    public string SimulatePatches(
        [Description("Path to mod directory, packaged .zip mod archive, or standalone patch .json file.")] string modPath,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Simulated app side: 'Universal' (default), 'Server', or 'Client'.")] string side = "Universal",
        [Description("If true, also load and apply patches from the registered install's ModPaths in dependency load order.")] bool includeInstalledModpack = false,
        [Description("Optional semicolon-separated paths to additional mod folders/.zips to include in load-order simulation.")] string? extraModPathsCsv = null,
        [Description("Optional comma- or semicolon-separated extra enabled mod IDs for dependsOn and compatibility/ checks.")] string? enabledModIdsCsv = null,
        [Description("Optional JSON object of simulated worldConfig key/values for condition checks (e.g. '{\"hideRocks\":true}').")] string? worldConfigJson = null,
        [Description("Optional substring filter to inspect only matching target asset paths.")] string? targetFilter = null,
        [Description("Include compact unified diffs for modified assets (default true).")] bool showDiffs = true)
    {
        try
        {
            var extraPaths = string.IsNullOrWhiteSpace(extraModPathsCsv)
                ? null
                : extraModPathsCsv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var enabledIds = string.IsNullOrWhiteSpace(enabledModIdsCsv)
                ? null
                : enabledModIdsCsv.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var report = _simulator.SimulatePatches(
                modPath,
                version,
                side,
                includeInstalledModpack,
                extraPaths,
                enabledIds,
                worldConfigJson,
                targetFilter);

            var sb = new StringBuilder();
            var status = report.ErrorCount == 0 && report.NotFoundCount == 0 ? "PASS" : "FAIL";
            sb.AppendLine($"[{status} | Mod: {report.TargetModId} | Target: {report.TargetVersion} | Side: {report.SimulatedSide} | Applied: {report.AppliedCount} | Skipped: {report.SkippedCount} | NotFound: {report.NotFoundCount} | Errors: {report.ErrorCount}]");
            if (report.LoadOrder.Count > 1)
            {
                sb.AppendLine($"Load order ({report.LoadOrder.Count} mods): {string.Join(" -> ", report.LoadOrder)}");
            }

            if (report.Entries.Count > 0)
            {
                sb.AppendLine("| Status | Patch File | # | Op | Target Asset | Path | Message |");
                sb.AppendLine("| :--- | :--- | ---: | :--- | :--- | :--- | :--- |");
                foreach (var e in report.Entries.Take(100))
                {
                    sb.AppendLine($"| {e.Status} | `{e.PatchFile}` | {e.PatchIndex} | `{e.Op}` | `{e.TargetAsset}` | `{e.PointerPath}` | {e.Message.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ")} |");
                }
                if (report.Entries.Count > 100)
                {
                    sb.AppendLine($"... ({report.Entries.Count - 100} additional entries truncated)");
                }
            }

            if (showDiffs && report.ModifiedAssets.Count > 0)
            {
                foreach (var diff in report.ModifiedAssets.Take(10))
                {
                    sb.AppendLine();
                    sb.AppendLine($"### Diff: `{diff.AssetPath}` (modified by: {string.Join(", ", diff.ModifiedByMods)})");
                    sb.AppendLine("```diff");
                    sb.AppendLine(diff.UnifiedDiff);
                    sb.AppendLine("```");
                }
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
