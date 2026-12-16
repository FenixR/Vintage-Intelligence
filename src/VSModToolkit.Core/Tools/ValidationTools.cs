using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Validation;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class ValidationTools
{
    private readonly ModValidatorService _validator;

    public ValidationTools(ModValidatorService validator)
    {
        _validator = validator;
    }

    [McpServerTool(Name = "vs_validate_mod", Title = "Validate Vintage Story Mod (Static & 1.23 CIL Checks)")]
    [Description(
        "Run fast offline static validation on a Vintage Story mod folder or .zip archive: modinfo.json schema & ModID, " +
        "relaxed Newtonsoft.Json syntax (BR-02), *byType wildcard reachability (BR-06), combinatorial variant explosion, " +
        "1.23 entity multiply domain & $type checks, missing texture/shape/sound refs, C# dotnet build, and 1.23 CIL side-isolation scanning (BR-05).")]
    public string ValidateMod(
        [Description("Path to unpacked mod directory or packaged .zip mod archive.")] string modPath,
        [Description("Optional registered Vintage Story version or alias for vanilla asset/API checks.")] string? version = null,
        [Description("Compile any .csproj found in modPath before running CIL side-isolation analysis (default true).")] bool buildCode = true)
    {
        try
        {
            var report = _validator.ValidateMod(modPath, version, buildCode);
            var sb = new StringBuilder();
            var status = report.IsValid ? "PASS" : "FAIL";
            sb.AppendLine($"[{status} | Mod: {report.ModId ?? "unknown"} ({report.ModType ?? "?"}, side={report.Side}) | Target: {report.TargetVersion ?? "offline"} | Files: {report.FilesScanned} | Errors: {report.ErrorCount} | Warnings: {report.WarningCount}]");

            if (report.Diagnostics.Count == 0)
            {
                sb.Append("No issues found.");
                return sb.ToString();
            }

            sb.AppendLine("| Severity | Rule | File | Line | Message |");
            sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
            foreach (var d in report.Diagnostics)
            {
                var lineStr = d.Line?.ToString() ?? "-";
                var msg = d.Suggestion is null ? d.Message : $"{d.Message} Suggestion: {d.Suggestion}";
                sb.AppendLine($"| {d.Severity} | `{d.RuleId}` | `{d.FilePath}` | {lineStr} | {msg.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ")} |");
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
