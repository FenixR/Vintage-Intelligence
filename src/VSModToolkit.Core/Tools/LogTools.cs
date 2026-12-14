using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Logging;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class LogTools
{
    private readonly LogAnalyzerService _analyzer;

    public LogTools(LogAnalyzerService analyzer)
    {
        _analyzer = analyzer;
    }

    [McpServerTool(Name = "vs_analyze_logs", Title = "Analyze Vintage Story Logs with ModID Attribution")]
    [Description(
        "Parse Vintage Story server/client logs (server-main.log, server-debug.log, server-crash.log, client-main.log, client-debug.log, client-crash.log) " +
        "or a single log file. Attributes errors, warnings, ModJsonPatchLoader failures, Harmony exceptions, 1.23 side-loading failures, and crashes to modids, " +
        "separating target-mod findings from background modpack noise.")]
    public string AnalyzeLogs(
        [Description("Path to a Vintage Story Logs directory or a single .log file.")] string logPath,
        [Description("Optional modid under test to separate target-mod issues from background modpack issues.")] string? targetModId = null,
        [Description("Include [Warning] entries alongside errors and crashes (default true).")] bool includeWarnings = true,
        [Description("When true and targetModId is set, display only findings attributed to targetModId (default false).")] bool onlyTargetMod = false,
        [Description("Maximum number of finding rows to display (1-500, default 100).")] int maxFindings = 100)
    {
        try
        {
            var report = _analyzer.AnalyzeLogs(logPath, targetModId, includeWarnings);
            return FormatReport(report, onlyTargetMod, Math.Clamp(maxFindings, 1, 500));
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatReport(LogAnalysisReport report, bool onlyTargetMod, int maxFindings)
    {
        var sb = new StringBuilder();
        var hasIssues = report.TargetModId is not null
            ? (report.TargetModErrorCount > 0 || report.CrashCount > 0)
            : (report.TotalErrorCount > 0 || report.CrashCount > 0);
        var status = hasIssues ? "ISSUES" : "CLEAN";

        sb.AppendLine(
            $"[{status} | Version: {report.GameVersion ?? "unknown"} | TargetMod: {report.TargetModId ?? "all"} | " +
            $"TargetErrors: {report.TargetModErrorCount} | TargetWarnings: {report.TargetModWarningCount} | " +
            $"BackgroundErrors: {report.BackgroundErrorCount} | BackgroundWarnings: {report.BackgroundWarningCount} | " +
            $"Crashes: {report.CrashCount} | Files: {report.FilesParsed.Count}]");

        if (report.LoadedModIds.Count > 0)
        {
            sb.AppendLine($"Loaded mods ({report.LoadedModIds.Count}): {string.Join(", ", report.LoadedModIds.Take(30))}{(report.LoadedModIds.Count > 30 ? $" ... (+{report.LoadedModIds.Count - 30} more)" : "")}");
        }

        if (report.DisabledMods.Count > 0)
        {
            sb.AppendLine($"Side-disabled mods ({report.DisabledMods.Count}): {string.Join(", ", report.DisabledMods.Select(d => $"{d.ModId} ({d.Side})"))}");
        }

        if (report.PatchSummary is not null)
        {
            sb.AppendLine($"JsonPatch Loader: {report.PatchSummary.RawSummary}");
        }

        var display = onlyTargetMod && report.TargetModId is not null
            ? report.Findings.Where(f => f.IsTargetMod || f.Severity == LogFindingSeverity.Fatal).ToList()
            : report.Findings.ToList();

        if (display.Count == 0)
        {
            sb.Append("No matching warnings or errors found.");
            return sb.ToString();
        }

        sb.AppendLine("| Severity | Category | ModID | File | Line | Message |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | ---: | :--- |");
        foreach (var f in display.Take(maxFindings))
        {
            var modLabel = f.AttributedModId ?? "engine/unattributed";
            if (f.IsTargetMod) modLabel = $"**{modLabel}**";
            var safeMsg = f.Message.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
            sb.AppendLine($"| {f.Severity} | `{f.Category}` | {modLabel} | `{f.LogFile}` | {f.Line} | {safeMsg} |");
        }

        if (display.Count > maxFindings)
        {
            sb.AppendLine($"... ({display.Count - maxFindings} additional findings truncated)");
        }

        return sb.ToString().TrimEnd();
    }
}
