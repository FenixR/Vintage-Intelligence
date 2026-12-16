using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Porting;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class PortingTools
{
    private readonly VersionDiffService _diffService;

    public PortingTools(VersionDiffService diffService)
    {
        _diffService = diffService;
    }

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
            var report = _diffService.DiffVersions(
                fromVersion,
                toVersion,
                modPath,
                scope,
                query,
                assemblyName,
                domain,
                category,
                breakingOnly,
                buildCode,
                limit);

            var sb = new StringBuilder();
            sb.AppendLine($"[Diff: {report.FromVersionResolved ?? report.FromVersionRequested ?? "?"} -> {report.ToVersionResolved ?? report.ToVersionRequested ?? "?"} | Scope: {scope} | LiveAPI: {(report.LiveBinaryDiffExecuted ? "yes" : "no")} | LiveAssets: {(report.LiveAssetDiffExecuted ? "yes" : "no")}]");

            if (!string.IsNullOrWhiteSpace(report.FallbackNotice))
            {
                sb.AppendLine($"> **Note:** {report.FallbackNotice}");
            }

            if (!string.IsNullOrWhiteSpace(report.AuditedModPath))
            {
                sb.AppendLine();
                sb.AppendLine($"### Mod Porting Audit (`{report.AuditedModId ?? "unknown"}`, side=`{report.AuditedModSide}`, Errors: {report.PortingErrorCount}, Warnings: {report.PortingWarningCount})");
                if (report.PortingFindings.Count == 0)
                {
                    sb.AppendLine("No porting issues detected.");
                }
                else
                {
                    sb.AppendLine("| Severity | Rule | File | Line | Message |");
                    sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
                    foreach (var f in report.PortingFindings)
                    {
                        var lineStr = f.Line?.ToString() ?? "-";
                        var msg = f.Suggestion is null ? f.Message : $"{f.Message} Suggestion: {f.Suggestion}";
                        sb.AppendLine($"| {f.Severity} | `{f.RuleId}` | `{f.FilePath}` | {lineStr} | {EscapeCell(msg)} |");
                    }
                }
            }

            if (report.LiveBinaryDiffExecuted)
            {
                sb.AppendLine();
                sb.AppendLine($"### C# API Diff (Total: {report.TotalApiChanges} | Breaking: {report.BreakingApiChanges} | Returned: {report.ApiChanges.Count})");
                if (report.ApiChanges.Count > 0)
                {
                    sb.AppendLine("| Kind | Breaking | Assembly | Type | Member / Detail |");
                    sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
                    foreach (var a in report.ApiChanges)
                    {
                        var detail = BuildApiDetail(a);
                        sb.AppendLine($"| {a.Kind} | {(a.IsBreaking ? "YES" : "no")} | `{a.AssemblyName}` | `{a.FullTypeName}` | {EscapeCell(detail)} |");
                    }
                }
            }

            if (report.LiveAssetDiffExecuted)
            {
                sb.AppendLine();
                sb.AppendLine($"### Vanilla Asset Diff (Total: {report.TotalAssetChanges} | +{report.TotalAssetAdded} / -{report.TotalAssetRemoved} / ~{report.TotalAssetSchemaChanged} | Returned: {report.AssetChanges.Count})");
                if (report.AssetChanges.Count > 0)
                {
                    sb.AppendLine("| Kind | Asset Path | Category | Schema Summary |");
                    sb.AppendLine("| :--- | :--- | :--- | :--- |");
                    foreach (var a in report.AssetChanges)
                    {
                        sb.AppendLine($"| {a.Kind} | `{a.FullAssetPath}` | {a.Category} | {EscapeCell(a.ChangeSummary ?? "-")} |");
                    }
                }
            }

            if (report.Suggestions.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"0 matches for query `{query}` (scope: `{scope}`, assembly: `{assemblyName ?? "all"}`, domain: `{domain ?? "all"}`, category: `{category ?? "all"}`). Did you mean: {string.Join(", ", report.Suggestions.Select(s => $"`{s}`"))}");
            }
            else if (!string.IsNullOrWhiteSpace(query) &&
                     (report.LiveBinaryDiffExecuted || report.LiveAssetDiffExecuted) &&
                     report.TotalApiChanges == 0 &&
                     report.TotalAssetChanges == 0)
            {
                sb.AppendLine();
                sb.AppendLine($"0 matches for query `{query}` (scope: `{scope}`, assembly: `{assemblyName ?? "all"}`, domain: `{domain ?? "all"}`, category: `{category ?? "all"}`).");
            }

            if (report.BuiltInMigrationRules.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Built-In 1.22.7 <-> 1.23.0 Migration Rules");
                sb.AppendLine("| Rule | Title | Summary | Remediation |");
                sb.AppendLine("| :--- | :--- | :--- | :--- |");
                foreach (var r in report.BuiltInMigrationRules)
                {
                    sb.AppendLine($"| `{r.RuleId}` | {EscapeCell(r.Title)} | {EscapeCell(r.Summary)} | {EscapeCell(r.Remediation)} |");
                }
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    private static string BuildApiDetail(ApiDiffEntry a) => a.Kind switch
    {
        ApiDiffKind.TypeAdded => a.AfterDetail ?? "",
        ApiDiffKind.TypeRemoved => a.BeforeDetail ?? "",
        ApiDiffKind.TypeChanged => a.AfterDetail ?? "",
        ApiDiffKind.MemberAdded => a.MemberSignature ?? a.AfterDetail ?? "",
        ApiDiffKind.MemberRemoved => a.MemberSignature ?? a.BeforeDetail ?? "",
        ApiDiffKind.MemberObsoleted => $"{a.MemberSignature} -> {a.AfterDetail}",
        ApiDiffKind.MemberChanged => $"{a.BeforeDetail} -> {a.AfterDetail}",
        _ => a.MemberSignature ?? a.AfterDetail ?? ""
    };

    private static string EscapeCell(string text) =>
        text.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
}
