using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Export;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class ExportTools
{
    private readonly MergedAssetExportService _exporter;

    public ExportTools(MergedAssetExportService exporter)
    {
        _exporter = exporter;
    }

    [McpServerTool(Name = "vs_export_merged_assets", Title = "Export Post-Load Merged Vintage Story Assets")]
    [Description(
        "Dump post-load merged assets (rewritten per world, excluded from the 500 MB toolkit cache/sandbox cap) to '<cwd>/merged-assets/<worldKey>' or a custom outputDir. " +
        "Defaults to runtime mode ('server'/'client') which captures C# AssetsLoaded/AssetsFinalize/StartServerSide mutations and registry snapshots; use mode='static' for fast offline JSON-patch-only export.")]
    public string ExportMergedAssets(
        [Description("Path to target mod folder or .zip (optional in runtime mode to dump vanilla + modpack only; required in mode='static').")] string? modPath = null,
        [Description("Optional registered Vintage Story version or alias (supports 1.21.x, 1.22.7, 1.23.0, etc.).")] string? version = null,
        [Description("Export mode: 'server' (default, captures C# AssetsLoaded/AssetsFinalize), 'client' (client-side C#), 'static' (offline JSON patches only), or 'diff' (compare outputDir vs compareDir).")] string mode = "server",
        [Description("World key subfolder name under '<cwd>/merged-assets/' (rewritten each run).")] string worldKey = "default",
        [Description("Optional custom output directory override (must be empty or contain _manifest.json). Left directory in mode='diff'.")] string? outputDir = null,
        [Description("Right export directory to compare against outputDir when mode='diff'.")] string? compareDir = null,
        [Description("If true, also include untouched vanilla JSON assets (default false).")] bool includeUntouchedVanilla = false,
        [Description("If true, also load mods from the registered install's ModPaths.")] bool includeInstalledModpack = false,
        [Description("Optional extra mod folder/.zip paths (semicolon, OS path separator, or JSON string array).")] string? extraModPathsCsv = null,
        [Description("Optional comma- or semicolon-separated enabled mod IDs for static dependsOn checks.")] string? enabledModIdsCsv = null,
        [Description("Optional JSON object of worldConfig key/values for static condition checks.")] string? worldConfigJson = null,
        [Description("Timeout in seconds for runtime server/client export (default 180, clamped 30-600).")] int timeoutSeconds = 180)
    {
        try
        {
            var extraPaths = PatchTools.ParseExtraModPaths(extraModPathsCsv);
            var enabledIds = string.IsNullOrWhiteSpace(enabledModIdsCsv)
                ? null
                : enabledModIdsCsv.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var report = _exporter.ExportMergedAssets(new MergedAssetExportRequest(
                ModPath: modPath,
                Version: version,
                Mode: mode,
                WorldKey: worldKey,
                OutputDir: outputDir,
                IncludeUntouchedVanilla: includeUntouchedVanilla,
                IncludeInstalledModpack: includeInstalledModpack,
                ExtraModPaths: extraPaths,
                EnabledModIds: enabledIds,
                WorldConfigJson: worldConfigJson,
                TimeoutSeconds: timeoutSeconds,
                CompareDir: compareDir));

            var sb = new StringBuilder();
            var status = report.IsSuccess ? "PASS" : "FAIL";
            sb.AppendLine($"[{status} | Mode: {report.Mode} | Target: {report.TargetVersion} | World: {report.WorldKey} | RuntimeCSharp: {report.IncludesRuntimeCSharpMutations} | {report.DurationSeconds:F2}s]");
            sb.AppendLine($"Output: {report.OutputDirectory}");
            sb.AppendLine($"Assets written: {report.JsonAssetsWritten} | Blocks: {report.BlocksCount} | Items: {report.ItemsCount} | Entities: {report.EntitiesCount} | Recipes: {report.RecipesCount}");
            sb.AppendLine(report.SummaryMessage);
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
