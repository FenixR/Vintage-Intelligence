namespace VSModToolkit.Core.Smoke;

public enum SmokeSignal
{
    Continue,
    SendServerStop,
    TerminateClientWindow
}

public sealed record SmokeProcessSpec(
    string FileName,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    string LogDirectory,
    string PrimaryLogFileName,
    int TimeoutSeconds,
    int GracefulShutdownSeconds = 20,
    bool IsHeadlessServer = true,
    bool GracefulStopOnTimeout = false
);

public sealed record SmokeMonitorContext(
    string? LatestOutputLine,
    string LogFileSnapshot,
    Action<string>? SendStdinLine = null
);

public sealed record SmokeProcessResult(
    int? ExitCode,
    bool TimedOut,
    bool StopSignalSent,
    string StdOut,
    string StdErr
);

public interface ISmokeProcessRunner
{
    SmokeProcessResult Run(SmokeProcessSpec spec, Func<SmokeMonitorContext, SmokeSignal> monitor);
}
