using VSModToolkit.Core.Logging;

namespace VSModToolkit.Core.Smoke;

public enum SmokeOutcome
{
    Completed,
    RefusedSideMismatch,
    UnsafePathRejected,
    BuildFailed,
    ClientAuthRequired,
    TimedOut,
    CrashedOrFailed
}

public sealed record SmokeRunRequest(
    string ModPath,
    string? Version = null,
    string Mode = "server",
    bool IncludeInstalledModpack = false,
    IReadOnlyList<string>? ExtraModPaths = null,
    int TimeoutSeconds = 90,
    bool BuildCode = true,
    bool KeepLogs = false,
    bool FailOnBackgroundErrors = false,
    IReadOnlyList<string>? ServerCommands = null,
    int CommandWaitSeconds = 2,
    bool KeepOpen = false
);

public sealed record SmokeTestReport(
    bool IsSuccess,
    SmokeOutcome Outcome,
    string Mode,
    string TargetVersion,
    string? ModId,
    string? ModSide,
    string SandboxDataPath,
    string SandboxLogPath,
    bool LogsRetained,
    double DurationSeconds,
    int? ExitCode,
    string SummaryMessage,
    LogAnalysisReport? LogReport,
    LogAnalysisReport? ClientLogReport = null,
    IReadOnlyList<string>? ExecutedCommands = null,
    string? CommandOutputExcerpt = null
);
