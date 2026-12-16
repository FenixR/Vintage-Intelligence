namespace VSModToolkit.Core.Validation;

public enum ValidationSeverity
{
    Info,
    Warning,
    Error
}

public sealed record ValidationDiagnostic(
    string RuleId,
    ValidationSeverity Severity,
    string FilePath,
    int? Line,
    string Message,
    string? Suggestion = null);

public sealed record ModValidationReport(
    string ModPath,
    string? ModId,
    string? ModType,
    string Side,
    string? TargetVersion,
    int FilesScanned,
    IReadOnlyList<ValidationDiagnostic> Diagnostics)
{
    public int ErrorCount => Diagnostics.Count(d => d.Severity == ValidationSeverity.Error);
    public int WarningCount => Diagnostics.Count(d => d.Severity == ValidationSeverity.Warning);
    public bool IsValid => ErrorCount == 0;
}
