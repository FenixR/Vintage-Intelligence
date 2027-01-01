using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class LogTools(LogAnalyzerService analyzer)
{
    [McpServerTool(Name = "vs_analyze_logs", Title = "Analyze Vintage Story Logs with ModID Attribution")]
    [Description(
        "ALWAYS call this tool BEFORE grepping, reading, or parsing Vintage Story .log or crash files manually. " +
        "Parse server/client logs (server-main.log, server-debug.log, server-crash.log, client-main.log, client-debug.log, client-crash.log) " +
        "or a single log file. Attributes errors, warnings, ModJsonPatchLoader failures, Harmony exceptions, 1.23 side-loading failures, and crashes to modids, " +
        "separating target-mod findings from background modpack noise.")]
    public string AnalyzeLogs(
        [Description("Path to a Vintage Story Logs directory or a single .log file.")] string logPath,
        [Description("Optional modid under test to separate target-mod issues from background modpack issues.")] string? targetModId = null,
        [Description("Include [Warning] entries alongside errors and crashes (default true).")] bool includeWarnings = true,
        [Description("When true and targetModId is set, display only findings attributed to targetModId (default false).")] bool onlyTargetMod = false,
        [Description("Maximum number of finding rows to display (1-500, default 100).")] int maxFindings = 100,
        [Description("Optional case-insensitive regex or substring to grep raw log lines (capped at maxFindings).")] string? pattern = null)
    {
        try
        {
            var cap = Math.Clamp(maxFindings, 1, 500);
            var report = analyzer.AnalyzeLogs(logPath, targetModId, includeWarnings);
            var output = FormatReport(report, onlyTargetMod, cap);
            if (string.IsNullOrWhiteSpace(pattern))
                return output;

            var matches = analyzer.FindMatchingLines(logPath, pattern, cap);
            return $"{output}\n\n{FormatPatternMatches(pattern, matches, cap)}";
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatPatternMatches(string pattern, IReadOnlyList<LogPatternMatch> matches, int maxFindings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Pattern Matches (`{pattern}`) — {matches.Count}{(matches.Count >= maxFindings ? " (capped)" : "")}");
        if (matches.Count == 0)
            return sb.Append("No lines matched.").ToString();

        foreach (var m in matches)
            sb.AppendLine($"- `{m.LogFile}:{m.Line}` {m.Text}");
        return sb.ToString().TrimEnd();
    }

    internal static string FormatReport(LogAnalysisReport report, bool onlyTargetMod, int maxFindings)
    {
        var sb = new StringBuilder();
        AppendHeader(sb, report);

        var display = onlyTargetMod && report.TargetModId is not null
            ? report.Findings.Where(f => f.IsTargetMod || f.Severity == LogFindingSeverity.Fatal).ToList()
            : report.Findings.ToList();

        if (display.Count == 0)
            return sb.Append("No matching warnings or errors found.").ToString();

        AppendFindingsTable(sb, display, maxFindings);
        return sb.ToString().TrimEnd();
    }

    private static void AppendHeader(StringBuilder sb, LogAnalysisReport report)
    {
        var hasIssues = report.CrashCount > 0 || (report.TargetModId is not null ? report.TargetModErrorCount : report.TotalErrorCount) > 0;
        sb.AppendLine(
            $"[{(hasIssues ? "ISSUES" : "CLEAN")} | Version: {report.GameVersion ?? "unknown"} | TargetMod: {report.TargetModId ?? "all"} | " +
            $"TargetErrors: {report.TargetModErrorCount} | TargetWarnings: {report.TargetModWarningCount} | " +
            $"BackgroundErrors: {report.BackgroundErrorCount} | BackgroundWarnings: {report.BackgroundWarningCount} | " +
            $"Crashes: {report.CrashCount} | Files: {report.FilesParsed.Count}]");

        AppendModSummaryLines(sb, report);
    }

    private static void AppendModSummaryLines(StringBuilder sb, LogAnalysisReport report)
    {
        if (report.LoadedModIds.Count > 0)
        {
            var extra = report.LoadedModIds.Count > 30 ? $" ... (+{report.LoadedModIds.Count - 30} more)" : "";
            sb.AppendLine($"Loaded mods ({report.LoadedModIds.Count}): {string.Join(", ", report.LoadedModIds.Take(30))}{extra}");
        }
        if (report.DisabledMods.Count > 0)
            sb.AppendLine($"Side-disabled mods ({report.DisabledMods.Count}): {string.Join(", ", report.DisabledMods.Select(d => $"{d.ModId} ({d.Side})"))}");
        if (report.PatchSummary is not null)
            sb.AppendLine($"JsonPatch Loader: {report.PatchSummary.RawSummary}");
    }

    private static void AppendFindingsTable(StringBuilder sb, List<LogFinding> display, int maxFindings)
    {
        sb.AppendLine("| Severity | Category | ModID | File | Line | Message |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | ---: | :--- |");
        foreach (var f in display.Take(maxFindings))
        {
            var modLabel = f.AttributedModId ?? "engine/unattributed";
            if (f.IsTargetMod) modLabel = $"**{modLabel}**";
            sb.AppendLine($"| {f.Severity} | `{f.Category}` | {modLabel} | `{f.LogFile}` | {f.Line} | {ModTemplateHelpers.EscapeMarkdownCell(f.Message)} |");
        }

        if (display.Count > maxFindings)
            sb.AppendLine($"... ({display.Count - maxFindings} additional findings truncated)");
    }
}
