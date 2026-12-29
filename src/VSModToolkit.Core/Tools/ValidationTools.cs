using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Shared;
using VSModToolkit.Core.Validation;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class ValidationTools(ModValidatorService validator)
{
    [McpServerTool(Name = "vs_validate_mod", Title = "Validate Vintage Story Mod (Static & 1.23 CIL Checks)")]
    [Description(
        "Run fast offline static validation on a Vintage Story mod folder or .zip archive: modinfo.json schema & ModID, " +
        "relaxed Newtonsoft.Json syntax (BR-02), *byType wildcard reachability (BR-06), combinatorial variant explosion, " +
        "1.23 entity multiply domain & $type checks, missing texture/shape/sound refs, C# dotnet build, and 1.23 CIL side-isolation scanning (BR-05). " +
        "Use parameter 'modPath' (not 'path').")]
    public string ValidateMod(
        [Description("Path to unpacked mod directory or packaged .zip mod archive.")] string? modPath = null,
        [Description("Optional registered Vintage Story version or alias for vanilla asset/API checks.")] string? version = null,
        [Description("Compile any .csproj found in modPath before running CIL side-isolation analysis (default true).")] bool buildCode = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modPath))
                throw new ArgumentException("modPath is required (use parameter 'modPath', not 'path').", nameof(modPath));

            return FormatReport(validator.ValidateMod(modPath, version, buildCode));
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    internal static string FormatReport(ModValidationReport report)
    {
        var sb = new StringBuilder();
        var status = report.IsValid ? "PASS" : "FAIL";
        sb.AppendLine($"[{status} | Mod: {report.ModId ?? "unknown"} ({report.ModType ?? "?"}, side={report.Side}) | Target: {report.TargetVersion ?? "offline"} | Files: {report.FilesScanned} | Errors: {report.ErrorCount} | Warnings: {report.WarningCount}]");

        if (report.Diagnostics.Count == 0)
            return sb.Append("No issues found.").ToString();

        sb.AppendLine("| Severity | Rule | File | Line | Message |");
        sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
        foreach (var d in report.Diagnostics)
        {
            var msg = d.Suggestion is null ? d.Message : $"{d.Message} Suggestion: {d.Suggestion}";
            sb.AppendLine($"| {d.Severity} | `{d.RuleId}` | `{d.FilePath}` | {d.Line?.ToString() ?? "-"} | {ModTemplateHelpers.EscapeMarkdownCell(msg)} |");
        }

        return sb.ToString().TrimEnd();
    }
}
