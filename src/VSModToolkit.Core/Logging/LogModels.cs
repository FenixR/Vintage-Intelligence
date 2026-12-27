namespace VSModToolkit.Core.Logging;

public enum LogFindingSeverity
{
    Warning,
    Error,
    Fatal
}

public sealed record DisabledModEntry(
    string ModId,
    string Side,
    string LogFile,
    int Line
);

public sealed record JsonPatchLoaderSummary(
    int Applied,
    int NotFound,
    int UnmetConditions,
    int Errors,
    string RawSummary
);

public sealed record SmokeMilestones(
    bool TagsRegistriesLocked,
    bool ServerAssetsFinalized,
    bool ServerRunning,
    bool ClientLevelFinalized,
    bool ClientLoginRequired
);

public sealed record LogFinding(
    LogFindingSeverity Severity,
    string Category,
    string? AttributedModId,
    bool IsTargetMod,
    string LogFile,
    int Line,
    string Timestamp,
    string Message
);

public sealed record LogPatternMatch(
    string LogFile,
    int Line,
    string Text
);

public sealed record LogAnalysisReport(
    string AnalyzedPath,
    IReadOnlyList<string> FilesParsed,
    string? GameVersion,
    string? TargetModId,
    IReadOnlyList<string> LoadedModIds,
    IReadOnlyList<DisabledModEntry> DisabledMods,
    JsonPatchLoaderSummary? PatchSummary,
    SmokeMilestones Milestones,
    IReadOnlyList<LogFinding> Findings,
    int TotalErrorCount,
    int TotalWarningCount,
    int TargetModErrorCount,
    int TargetModWarningCount,
    int BackgroundErrorCount,
    int BackgroundWarningCount,
    int CrashCount
);
