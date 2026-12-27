using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class PortingTools(VersionDiffService diffService)
{
    [McpServerTool(Name = "vs_diff_versions", Title = "Diff Vintage Story Versions & Audit Mod Porting (1.22.7 <-> 1.23.0)")]
    [Description(
        "Diff C# public/protected API signatures (including [Obsolete] & ref BinarySpanReader changes) and vanilla relaxed-JSON asset paths/schemas " +
        "between two registered Vintage Story installs, and/or audit a mod folder or .zip against built-in 1.22.7 <-> 1.23.0 migration rules (BR-09) " +
        "plus live target-install binary MemberRef/TypeRef and JsonPatch target verification.")]
    public string DiffVersions(
        [Description("Source Vintage Story version or alias (e.g. '1.22.7', 'v121'). Defaults to '1.22.7' for mod audits or the next-older registered install.")] string? fromVersion = null,
        [Description("Target Vintage Story version or alias (e.g. 'pre123', '1.23.0-pre.3'). Defaults to the default registered install.")] string? toVersion = null,
        [Description("Optional path to an unpacked mod directory or packaged .zip archive to run 1.22.7 <-> 1.23.0 porting & target-compatibility audit.")] string? modPath = null,
        [Description("Diff scope: 'all' (default), 'api' (C# assemblies only), 'assets' (vanilla assets only), or 'rules' (built-in 1.22.7 <-> 1.23.0 guide).")] string scope = "all",
        [Description("Optional substring filter applied to type names, member signatures, asset paths, or schema change summaries.")] string? query = null,
        [Description("Optional core assembly filter for API diff (e.g. 'VintagestoryAPI', 'VSSurvivalMod', 'VSEssentials').")] string? assemblyName = null,
        [Description("Optional asset domain filter for vanilla asset diff (e.g. 'game', 'survival', 'creative').")] string? domain = null,
        [Description("Optional asset category filter for vanilla asset diff (e.g. 'itemtypes', 'entities', 'recipes', 'abilities').")] string? category = null,
        [Description("When true, show only breaking C# API changes (removals, signature changes, sealed/virtual breaks, [Obsolete(error:true)]).")] bool breakingOnly = false,
        [Description("When true and auditing a C# mod folder with a .csproj, attempt 'dotnet build' against toVersion before scanning DLLs (default false).")] bool buildCode = false,
        [Description("Maximum number of API diff rows and asset diff rows to return (1-200, default 40).")] int limit = 40)
    {
        try
        {
            var report = diffService.DiffVersions(
                fromVersion, toVersion, modPath, scope, query, assemblyName, domain, category, breakingOnly, buildCode, limit);
            return FormatDiffReport(report, scope, query, assemblyName, domain, category);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatDiffReport(
        VersionDiffReport report,
        string scope,
        string? query = null,
        string? assemblyName = null,
        string? domain = null,
        string? category = null)
    {
        var sb = new StringBuilder();
        var fromLabel = report.FromVersionResolved ?? report.FromVersionRequested ?? "?";
        var toLabel = report.ToVersionResolved ?? report.ToVersionRequested ?? "?";
        sb.AppendLine($"[Diff: {fromLabel} -> {toLabel} | Scope: {scope} | LiveAPI: {YesNo(report.LiveBinaryDiffExecuted)} | LiveAssets: {YesNo(report.LiveAssetDiffExecuted)}]");

        if (!string.IsNullOrWhiteSpace(report.FallbackNotice))
            sb.AppendLine($"> **Note:** {report.FallbackNotice}");

        AppendPortingAuditSection(sb, report);
        AppendApiDiffSection(sb, report);
        AppendAssetDiffSection(sb, report);
        AppendEmptyQueryHint(sb, report, scope, query, assemblyName, domain, category);
        AppendMigrationRulesSection(sb, report);
        return sb.ToString().TrimEnd();
    }

    private static void AppendPortingAuditSection(StringBuilder sb, VersionDiffReport report)
    {
        if (string.IsNullOrWhiteSpace(report.AuditedModPath)) return;
        sb.AppendLine();
        sb.AppendLine($"### Mod Porting Audit (`{report.AuditedModId ?? "unknown"}`, side=`{report.AuditedModSide}`, Errors: {report.PortingErrorCount}, Warnings: {report.PortingWarningCount})");
        if (report.PortingFindings.Count == 0)
        {
            sb.AppendLine("No porting issues detected.");
            return;
        }

        sb.AppendLine("| Severity | Rule | File | Line | Message |");
        sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
        foreach (var f in report.PortingFindings)
        {
            var msg = f.Suggestion is null ? f.Message : $"{f.Message} Suggestion: {f.Suggestion}";
            sb.AppendLine($"| {f.Severity} | `{f.RuleId}` | `{f.FilePath}` | {f.Line?.ToString() ?? "-"} | {ModTemplateHelpers.EscapeMarkdownCell(msg)} |");
        }
    }

    private static void AppendApiDiffSection(StringBuilder sb, VersionDiffReport report)
    {
        if (!report.LiveBinaryDiffExecuted) return;
        sb.AppendLine();
        sb.AppendLine($"### C# API Diff (Total: {report.TotalApiChanges} | Breaking: {report.BreakingApiChanges} | Returned: {report.ApiChanges.Count})");
        if (report.ApiChanges.Count == 0) return;

        sb.AppendLine("| Kind | Breaking | Assembly | Type | Member / Detail |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
        foreach (var a in report.ApiChanges)
        {
            sb.AppendLine($"| {a.Kind} | {(a.IsBreaking ? "YES" : "no")} | `{a.AssemblyName}` | `{a.FullTypeName}` | {ModTemplateHelpers.EscapeMarkdownCell(BuildApiDetail(a))} |");
        }
    }

    private static void AppendAssetDiffSection(StringBuilder sb, VersionDiffReport report)
    {
        if (!report.LiveAssetDiffExecuted) return;
        sb.AppendLine();
        sb.AppendLine($"### Vanilla Asset Diff (Total: {report.TotalAssetChanges} | +{report.TotalAssetAdded} / -{report.TotalAssetRemoved} / ~{report.TotalAssetSchemaChanged} | Returned: {report.AssetChanges.Count})");
        if (report.AssetChanges.Count == 0) return;

        sb.AppendLine("| Kind | Asset Path | Category | Schema Summary |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");
        foreach (var a in report.AssetChanges)
        {
            sb.AppendLine($"| {a.Kind} | `{a.FullAssetPath}` | {a.Category} | {ModTemplateHelpers.EscapeMarkdownCell(a.ChangeSummary ?? "-")} |");
        }
    }

    private static void AppendEmptyQueryHint(
        StringBuilder sb,
        VersionDiffReport report,
        string scope,
        string? query,
        string? assemblyName,
        string? domain,
        string? category)
    {
        if (string.IsNullOrWhiteSpace(query) && report.Suggestions.Count == 0) return;
        var filterCtx = $"scope: `{scope}`, assembly: `{assemblyName ?? "all"}`, domain: `{domain ?? "all"}`, category: `{category ?? "all"}`";
        if (report.Suggestions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"0 matches for query `{query}` ({filterCtx}). Did you mean: {string.Join(", ", report.Suggestions.Select(s => $"`{s}`"))}");
            return;
        }
        if (IsEmptyLiveQueryResult(report))
        {
            sb.AppendLine();
            sb.AppendLine($"0 matches for query `{query}` ({filterCtx}).");
        }
    }

    private static bool IsEmptyLiveQueryResult(VersionDiffReport report) =>
        (report.LiveBinaryDiffExecuted || report.LiveAssetDiffExecuted) &&
        report.TotalApiChanges == 0 &&
        report.TotalAssetChanges == 0;

    private static void AppendMigrationRulesSection(StringBuilder sb, VersionDiffReport report)
    {
        if (report.BuiltInMigrationRules.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine("### Built-In 1.22.7 <-> 1.23.0 Migration Rules");
        sb.AppendLine("| Rule | Title | Summary | Remediation |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");
        foreach (var r in report.BuiltInMigrationRules)
        {
            sb.AppendLine($"| `{r.RuleId}` | {ModTemplateHelpers.EscapeMarkdownCell(r.Title)} | {ModTemplateHelpers.EscapeMarkdownCell(r.Summary)} | {ModTemplateHelpers.EscapeMarkdownCell(r.Remediation)} |");
        }
    }

    private static readonly Dictionary<ApiDiffKind, Func<ApiDiffEntry, string>> ApiDetailFormatters = new()
    {
        [ApiDiffKind.TypeAdded] = static a => a.AfterDetail ?? "",
        [ApiDiffKind.TypeChanged] = static a => a.AfterDetail ?? "",
        [ApiDiffKind.TypeRemoved] = static a => a.BeforeDetail ?? "",
        [ApiDiffKind.MemberRemoved] = static a => a.MemberSignature ?? a.BeforeDetail ?? "",
        [ApiDiffKind.MemberObsoleted] = static a => $"{a.MemberSignature} -> {a.AfterDetail}",
        [ApiDiffKind.MemberChanged] = static a => $"{a.BeforeDetail} -> {a.AfterDetail}"
    };

    internal static string BuildApiDetail(ApiDiffEntry a) =>
        ApiDetailFormatters.TryGetValue(a.Kind, out var fmt) ? fmt(a) : a.MemberSignature ?? a.AfterDetail ?? "";

    private static string YesNo(bool flag) => flag ? "yes" : "no";
}
