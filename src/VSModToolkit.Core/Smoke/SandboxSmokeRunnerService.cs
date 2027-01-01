using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Smoke;

public sealed class SandboxSmokeRunnerService(
    InstallRegistryService _registry,
    LogAnalyzerService _logAnalyzer,
    ISmokeProcessRunner _processRunner)
{
    private static readonly HashSet<string> GameProvidedDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "VintagestoryAPI.dll",
        "VintagestoryLib.dll",
        "VSEssentials.dll",
        "VSSurvivalMod.dll",
        "VSCreativeMod.dll",
        "0Harmony.dll",
        "protobuf-net.dll",
        "cairo-sharp.dll",
        "Tavis.JsonPatch.dll",
        "Newtonsoft.Json.dll",
        "SkiaSharp.dll",
        "CommandLine.dll",
        "ProperVersion.dll",
        "Microsoft.Data.Sqlite.dll"
    };

    private static bool IsGameProvidedDll(string fileName) =>
        GameProvidedDlls.Contains(fileName) ||
        fileName.StartsWith("OpenTK.", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("SQLitePCLRaw.", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules"
    };

    private const int MaxCommandOutputChars = 8_192;

    internal static IReadOnlyList<string> ParseServerCommands(string? rawCommands) =>
        string.IsNullOrWhiteSpace(rawCommands)
            ? []
            : rawCommands.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool HasClientSessionFile(string clientDataPath) =>
        File.Exists(Path.Combine(clientDataPath, "clientsettings.json"));

    internal static string BuildClientAuthRequiredMessage(string clientDataPath, string mode) =>
        $"Client sandbox profile at '{clientDataPath}' has no cached Vintage Story login session yet. " +
        $"Launch Vintagestory.exe once with --dataPath \"{clientDataPath}\" to sign in cleanly without touching your production Data folder, then re-run {mode} smoke tests.";

    private sealed record ValidatedSmokeRequest(
        string FullModPath,
        bool IsZip,
        string Mode,
        List<string> Commands,
        int CommandWaitSec,
        VsInstallProfile Profile,
        string? ModId,
        string? ModSide);

    private sealed class SingleRunState
    {
        public bool ReadyObserved;
        public bool AuthRequiredObserved;
        public bool CommandsDispatched;
        public DateTime? CommandsDispatchedUtc;
        public readonly List<string> ExecutedCommands = [];
        public readonly StringBuilder CommandOutputSb = new();
    }

    private sealed class MultiplayerRunState
    {
        public bool ServerReadyObserved;
        public bool ClientStarted;
        public bool ClientFinalized;
        public bool ServerPlayerJoined;
        public bool AuthRequiredObserved;
        public bool CommandsDispatched;
        public DateTime? CommandsDispatchedUtc;
        public long ServerLogOffset;
        public readonly List<string> ExecutedCommands = [];
        public readonly StringBuilder CommandOutputSb = new();
        public SmokeProcessResult? ClientProcResult;
    }

    private static SmokeTestReport BuildEarlyFailure(
        SmokeOutcome outcome,
        string mode,
        string targetVersion,
        string? modId,
        string? modSide,
        string dataPath,
        string logPath,
        double durationSec,
        string summary) =>
        new(false, outcome, mode, targetVersion, modId, modSide, dataPath, logPath, false, durationSec, null, summary, null);

    private (ValidatedSmokeRequest? Request, SmokeTestReport? Refusal) ValidateSmokeRequest(SmokeRunRequest request)
    {
        var (fullModPath, isZip, mode, commands) = ParseAndValidateSmokeInputs(request);
        var commandWaitSec = Math.Clamp(request.CommandWaitSeconds, 0, 30);
        var profile = _registry.ResolveInstall(request.Version);
        var (modId, modSide, modInfoError) = ReadModIdentity(fullModPath, isZip);
        if (modInfoError is not null)
        {
            return (null, BuildEarlyFailure(SmokeOutcome.CrashedOrFailed, mode, profile.VersionId, modId, modSide, "", "", 0,
                $"Cannot smoke-test mod '{fullModPath}': {modInfoError}"));
        }

        // BR-08: Refuse silent pass for Client-only mods in headless server mode.
        if (mode == "server" && string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase))
        {
            return (null, BuildEarlyFailure(SmokeOutcome.RefusedSideMismatch, mode, profile.VersionId, modId, modSide, "", "", 0,
                $"BR-08 refusal: Mod '{modId ?? Path.GetFileName(fullModPath)}' declares \"side\": \"Client\". " +
                "VintagestoryServer.exe disables client-only mods without loading them. Re-run vs_run_smoke_test with mode=\"client\"."));
        }

        return (new ValidatedSmokeRequest(fullModPath, isZip, mode, commands, commandWaitSec, profile, modId, modSide), null);
    }

    private static (string FullModPath, bool IsZip, string Mode, List<string> Commands) ParseAndValidateSmokeInputs(SmokeRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModPath))
            throw new InvalidOperationException("modPath must not be empty.");

        var fullModPath = Path.GetFullPath(request.ModPath.Trim());
        var isZip = File.Exists(fullModPath) && fullModPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!isZip && !Directory.Exists(fullModPath))
            throw new InvalidOperationException($"Mod path '{fullModPath}' does not exist as a directory or .zip archive.");

        var (mode, commands) = ParseSmokeModeAndCommands(request);
        return (fullModPath, isZip, mode, commands);
    }

    private static (string Mode, List<string> Commands) ParseSmokeModeAndCommands(SmokeRunRequest request)
    {
        var mode = (request.Mode ?? "server").Trim().ToLowerInvariant();
        if (mode is not ("server" or "client" or "multiplayer"))
            throw new InvalidOperationException($"Invalid smoke mode '{request.Mode}'. Expected 'server', 'client', or 'multiplayer'.");

        var commands = request.ServerCommands?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList() ?? [];
        if (commands.Count > 0 && mode == "client")
            throw new InvalidOperationException(
                "serverCommands is only supported in 'server' and 'multiplayer' modes because Vintagestory.exe has no ServerConsole stdin. Use mode=\"server\"/\"multiplayer\" or vs_debug_session.");
        return (mode, commands);
    }

    public SmokeTestReport RunSmokeTest(SmokeRunRequest request)
    {
        var (validated, refusal) = ValidateSmokeRequest(request);
        if (refusal is not null || validated is null) return refusal!;

        var runId = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var runDir = Path.Combine(_registry.Paths.SandboxRunsDirectory, runId);
        var dataPath = validated.Mode == "client" ? _registry.Paths.SandboxClientDataDirectory : Path.Combine(runDir, "data");
        var logPath = Path.Combine(runDir, "logs");

        ValidateIsolatedSandboxPaths(dataPath, logPath, validated.Profile);

        // Pre-check session file existence only (never read/print/copy clientsettings.json).
        if (validated.Mode is "client" or "multiplayer" && !HasClientSessionFile(_registry.Paths.SandboxClientDataDirectory))
        {
            var clientDataDir = _registry.Paths.SandboxClientDataDirectory;
            return BuildEarlyFailure(SmokeOutcome.ClientAuthRequired, validated.Mode, validated.Profile.VersionId,
                validated.ModId, validated.ModSide, clientDataDir, "", 0, BuildClientAuthRequiredMessage(clientDataDir, validated.Mode));
        }

        var sw = Stopwatch.StartNew();
        var clientWorldName = $"vsmodsmoke_{runId}";
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(logPath);

        ClientQueueLease? clientLease = null;
        try
        {
            if (validated.Mode is "client" or "multiplayer")
            {
                var leaseDuration = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 15, 600) + 120);
                clientLease = new ClientProfileQueue(_registry.Paths.SandboxClientLocksDirectory).Acquire(
                    "smoke-test", validated.Mode, runId, validated.ModId, leaseDuration);
            }

            var stagedModsDir = Path.Combine(runDir, "staged-mods");
            var buildError = StageTargetMod(validated.FullModPath, validated.IsZip, validated.ModId,
                validated.Profile.GamePath, request.BuildCode, stagedModsDir, Path.Combine(runDir, "build-out"));
            if (buildError is not null)
            {
                sw.Stop();
                return BuildEarlyFailure(SmokeOutcome.BuildFailed, validated.Mode, validated.Profile.VersionId,
                    validated.ModId, validated.ModSide, dataPath, logPath, Math.Round(sw.Elapsed.TotalSeconds, 2),
                    buildError + (clientLease?.FormatWaitNote() ?? ""));
            }

            var modSearchDirs = BuildModSearchPaths(validated.Profile, request.IncludeInstalledModpack,
                request.ExtraModPaths, Path.Combine(runDir, "staged-extra-mods"), stagedModsDir);

            var report = validated.Mode == "multiplayer"
                ? RunMultiplayerSmoke(request, validated.Profile, validated.ModId, validated.ModSide, runDir, modSearchDirs, validated.Commands, validated.CommandWaitSec, sw)
                : RunSingleModeSmoke(request, validated, dataPath, logPath, clientWorldName, modSearchDirs, sw);
            var waitNote = clientLease?.FormatWaitNote() ?? "";
            return string.IsNullOrEmpty(waitNote) ? report : report with { SummaryMessage = report.SummaryMessage + waitNote };
        }
        catch (TimeoutException ex)
        {
            sw.Stop();
            return BuildEarlyFailure(SmokeOutcome.CrashedOrFailed, validated.Mode, validated.Profile.VersionId,
                validated.ModId, validated.ModSide, dataPath, logPath, Math.Round(sw.Elapsed.TotalSeconds, 2), ex.Message);
        }
        finally
        {
            clientLease?.Dispose();
            CleanupRunArtifacts(validated.Mode, runDir, dataPath, clientWorldName, request.KeepLogs);
            new StorageHygieneService(_registry.Paths).PruneIfNeeded(protectedPaths: request.KeepLogs ? [runDir] : null);
        }
    }

    private SmokeTestReport RunSingleModeSmoke(
        SmokeRunRequest request,
        ValidatedSmokeRequest v,
        string dataPath,
        string logPath,
        string clientWorldName,
        List<string> modSearchDirs,
        Stopwatch sw)
    {
        var exePath = ResolveExecutablePath(v.Profile.GamePath, v.Mode);
        var args = BuildProcessArguments(v.Mode, dataPath, logPath, clientWorldName, modSearchDirs);
        var primaryLogFile = v.Mode == "client" ? "client-main.log" : "server-main.log";
        var timeoutSec = Math.Clamp(request.TimeoutSeconds, 15, 600);
        var state = new SingleRunState();

        var spec = new SmokeProcessSpec(exePath, v.Profile.GamePath, args, logPath, primaryLogFile, timeoutSec,
            IsHeadlessServer: v.Mode == "server", GracefulStopOnTimeout: request.KeepOpen);
        var procResult = _processRunner.Run(spec, ctx =>
            v.Mode == "server"
                ? HandleSingleServerTick(ctx, v.Commands, v.CommandWaitSec, request.KeepOpen, state)
                : HandleSingleClientTick(ctx, request.KeepOpen, state));

        sw.Stop();
        return EvaluateSingleModeReport(request, v, dataPath, logPath, timeoutSec, state, procResult, sw);
    }

    private static SmokeSignal HandleSingleServerTick(
        SmokeMonitorContext ctx,
        IReadOnlyList<string> commands,
        int commandWaitSec,
        bool keepOpen,
        SingleRunState state)
    {
        var combined = (ctx.LatestOutputLine ?? "") + "\n" + ctx.LogFileSnapshot;
        if (ContainsServerReady(combined)) state.ReadyObserved = true;
        if (!state.ReadyObserved) return SmokeSignal.Continue;

        if (commands.Count > 0 && !state.CommandsDispatched)
        {
            foreach (var cmd in commands)
            {
                ctx.SendStdinLine?.Invoke(cmd);
                state.ExecutedCommands.Add(cmd);
            }
            state.CommandsDispatched = true;
            state.CommandsDispatchedUtc = DateTime.UtcNow;
        }
        else if (state.CommandsDispatched)
        {
            AppendBoundedCommandOutput(state.CommandOutputSb, combined);
        }

        if (ShouldDwellForCommands(state.CommandsDispatched, commandWaitSec, state.CommandsDispatchedUtc, DateTime.UtcNow))
            return SmokeSignal.Continue;

        return keepOpen ? SmokeSignal.Continue : SmokeSignal.SendServerStop;
    }

    private static SmokeSignal HandleSingleClientTick(SmokeMonitorContext ctx, bool keepOpen, SingleRunState state)
    {
        var combined = (ctx.LatestOutputLine ?? "") + "\n" + ctx.LogFileSnapshot;
        if (ContainsClientAuthRequired(combined))
        {
            state.AuthRequiredObserved = true;
            return SmokeSignal.TerminateClientWindow;
        }

        if (combined.Contains("Received level finalize", StringComparison.OrdinalIgnoreCase))
        {
            state.ReadyObserved = true;
            return keepOpen ? SmokeSignal.Continue : SmokeSignal.TerminateClientWindow;
        }

        return SmokeSignal.Continue;
    }

    private SmokeTestReport EvaluateSingleModeReport(
        SmokeRunRequest request,
        ValidatedSmokeRequest v,
        string dataPath,
        string logPath,
        int timeoutSec,
        SingleRunState state,
        SmokeProcessResult procResult,
        Stopwatch sw)
    {
        var duration = Math.Round(sw.Elapsed.TotalSeconds, 2);
        var logReport = AnalyzeLogsIfPresent(logPath, v.ModId);

        if (state.AuthRequiredObserved || logReport?.Milestones.ClientLoginRequired == true)
        {
            return new SmokeTestReport(false, SmokeOutcome.ClientAuthRequired, v.Mode, v.Profile.VersionId, v.ModId, v.ModSide,
                dataPath, logPath, request.KeepLogs, duration, procResult.ExitCode, BuildClientAuthRequiredMessage(dataPath, v.Mode), logReport);
        }

        bool milestoneReady = IsSingleMilestoneReady(v.Mode, state.ReadyObserved, logReport);
        if (procResult.TimedOut && !milestoneReady)
        {
            return new SmokeTestReport(false, SmokeOutcome.TimedOut, v.Mode, v.Profile.VersionId, v.ModId, v.ModSide,
                dataPath, logPath, request.KeepLogs, duration, procResult.ExitCode,
                $"Vintage Story {v.Mode} smoke test timed out after {timeoutSec}s before reaching startup readiness.", logReport);
        }

        return BuildFinalSingleModeReport(request, v, dataPath, logPath, timeoutSec, duration, milestoneReady, state, logReport, procResult);
    }

    private static bool IsSingleMilestoneReady(string mode, bool readyObserved, LogAnalysisReport? logReport) =>
        readyObserved ||
        (mode == "server" && logReport?.Milestones.ServerRunning == true) ||
        (mode == "client" && logReport?.Milestones.ClientLevelFinalized == true);

    private static SmokeTestReport BuildFinalSingleModeReport(
        SmokeRunRequest request,
        ValidatedSmokeRequest v,
        string dataPath,
        string logPath,
        int timeoutSec,
        double duration,
        bool milestoneReady,
        SingleRunState state,
        LogAnalysisReport? logReport,
        SmokeProcessResult procResult)
    {
        bool modLoaded = IsModLoaded(logReport, v.ModId);
        bool modDisabled = IsModUnexpectedlyDisabled(logReport, v.Mode, v.ModId, v.ModSide);
        var (crashes, targetErrors, bgErrors) = SumLogCounts(logReport, null);
        bool isSuccess = IsSmokeSuccess(milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors, request.FailOnBackgroundErrors);

        var summary = BuildSummaryMessage(isSuccess, v.Mode, v.ModId, milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors, logReport, procResult)
            + FormatKeepOpenSuffix(request.KeepOpen, milestoneReady, procResult.TimedOut, timeoutSec);
        var excerpt = state.CommandOutputSb.Length > 0 ? state.CommandOutputSb.ToString().Trim() : null;

        return new SmokeTestReport(isSuccess, isSuccess ? SmokeOutcome.Completed : SmokeOutcome.CrashedOrFailed, v.Mode, v.Profile.VersionId,
            v.ModId, v.ModSide, dataPath, logPath, request.KeepLogs, duration, procResult.ExitCode, summary, logReport,
            ExecutedCommands: state.ExecutedCommands.Count > 0 ? state.ExecutedCommands : null, CommandOutputExcerpt: excerpt);
    }

    private static string FormatKeepOpenSuffix(bool keepOpen, bool milestoneReady, bool timedOut, int timeoutSec) =>
        !keepOpen || !milestoneReady
            ? ""
            : timedOut
                ? $" (keepOpen bounded timeout reached at {timeoutSec}s)"
                : " (keepOpen ended after manual close)";

    private SmokeTestReport RunMultiplayerSmoke(
        SmokeRunRequest request,
        VsInstallProfile profile,
        string? modId,
        string? modSide,
        string runDir,
        List<string> modSearchDirs,
        IReadOnlyList<string> commands,
        int commandWaitSec,
        Stopwatch sw)
    {
        var serverDataPath = Path.Combine(runDir, "server-data");
        var serverLogPath = Path.Combine(runDir, "server-logs");
        var clientDataPath = _registry.Paths.SandboxClientDataDirectory;
        var clientLogPath = Path.Combine(runDir, "client-logs");

        ValidateIsolatedSandboxPaths(serverDataPath, serverLogPath, profile);
        ValidateIsolatedSandboxPaths(clientDataPath, clientLogPath, profile);
        Directory.CreateDirectory(serverDataPath);
        Directory.CreateDirectory(serverLogPath);
        Directory.CreateDirectory(clientDataPath);
        Directory.CreateDirectory(clientLogPath);

        var port = AllocateEphemeralLoopbackPort();
        var timeoutSec = Math.Clamp(request.TimeoutSeconds, 15, 600);
        var serverSpec = new SmokeProcessSpec(
            ResolveExecutablePath(profile.GamePath, "server"), profile.GamePath,
            BuildServerArguments(serverDataPath, serverLogPath, port, modSearchDirs),
            serverLogPath, "server-main.log", timeoutSec, IsHeadlessServer: true, GracefulStopOnTimeout: request.KeepOpen);
        var clientExe = ResolveExecutablePath(profile.GamePath, "client");
        var clientArgs = BuildMultiplayerClientArguments(clientDataPath, clientLogPath, port, modSearchDirs);
        var serverMainLogFile = Path.Combine(serverLogPath, "server-main.log");
        var state = new MultiplayerRunState();

        var serverProcResult = _processRunner.Run(serverSpec, serverCtx =>
        {
            var combined = (serverCtx.LatestOutputLine ?? "") + "\n" + serverCtx.LogFileSnapshot;
            if (!ContainsServerReady(combined) || state.ClientStarted) return SmokeSignal.Continue;

            state.ServerReadyObserved = true;
            state.ClientStarted = true;
            var remainingSec = Math.Clamp(timeoutSec - (int)sw.Elapsed.TotalSeconds, 15, timeoutSec);
            var clientSpec = new SmokeProcessSpec(clientExe, profile.GamePath, clientArgs, clientLogPath, "client-main.log", remainingSec,
                IsHeadlessServer: false, GracefulStopOnTimeout: request.KeepOpen);
            state.ClientProcResult = _processRunner.Run(clientSpec, clientCtx =>
                HandleMultiplayerClientTick(clientCtx, serverCtx.SendStdinLine, serverMainLogFile, commands, commandWaitSec, request.KeepOpen, state));

            if (state.CommandsDispatched)
            {
                AppendBoundedCommandOutput(state.CommandOutputSb, SystemSmokeProcessRunner.ReadIncrementalLogChunkSafe(serverMainLogFile, ref state.ServerLogOffset));
            }
            return SmokeSignal.SendServerStop;
        });

        sw.Stop();
        return EvaluateMultiplayerReport(request, profile, modId, modSide, runDir, serverDataPath, serverLogPath, clientDataPath, clientLogPath, serverMainLogFile, timeoutSec, state, serverProcResult, sw);
    }

    private static SmokeSignal HandleMultiplayerClientTick(
        SmokeMonitorContext clientCtx,
        Action<string>? serverSendStdin,
        string serverMainLogFile,
        IReadOnlyList<string> commands,
        int commandWaitSec,
        bool keepOpen,
        MultiplayerRunState state)
    {
        var clientCombined = (clientCtx.LatestOutputLine ?? "") + "\n" + clientCtx.LogFileSnapshot;
        if (ContainsClientAuthRequired(clientCombined))
        {
            state.AuthRequiredObserved = true;
            return SmokeSignal.TerminateClientWindow;
        }

        UpdateMultiplayerClientMilestones(clientCombined, serverMainLogFile, state);
        if (!state.ClientFinalized || !state.ServerPlayerJoined) return SmokeSignal.Continue;

        DispatchMultiplayerCommandsIfNeeded(serverSendStdin, serverMainLogFile, commands, state);
        if (ShouldDwellForCommands(state.CommandsDispatched, commandWaitSec, state.CommandsDispatchedUtc, DateTime.UtcNow))
            return SmokeSignal.Continue;

        return keepOpen ? SmokeSignal.Continue : SmokeSignal.TerminateClientWindow;
    }

    private static void UpdateMultiplayerClientMilestones(string clientCombined, string serverMainLogFile, MultiplayerRunState state)
    {
        if (clientCombined.Contains("Received level finalize", StringComparison.OrdinalIgnoreCase))
            state.ClientFinalized = true;
        if (!state.ServerPlayerJoined && FileHasPlayerJoin(serverMainLogFile))
            state.ServerPlayerJoined = true;
    }

    private static void DispatchMultiplayerCommandsIfNeeded(
        Action<string>? serverSendStdin,
        string serverMainLogFile,
        IReadOnlyList<string> commands,
        MultiplayerRunState state)
    {
        if (commands.Count > 0 && !state.CommandsDispatched)
        {
            state.ServerLogOffset = GetFileLengthSafe(serverMainLogFile);
            foreach (var cmd in commands)
            {
                serverSendStdin?.Invoke(cmd);
                state.ExecutedCommands.Add(cmd);
            }
            state.CommandsDispatched = true;
            state.CommandsDispatchedUtc = DateTime.UtcNow;
        }
        else if (state.CommandsDispatched)
        {
            AppendBoundedCommandOutput(state.CommandOutputSb, SystemSmokeProcessRunner.ReadIncrementalLogChunkSafe(serverMainLogFile, ref state.ServerLogOffset));
        }
    }

    private SmokeTestReport EvaluateMultiplayerReport(
        SmokeRunRequest request,
        VsInstallProfile profile,
        string? modId,
        string? modSide,
        string runDir,
        string serverDataPath,
        string serverLogPath,
        string clientDataPath,
        string clientLogPath,
        string serverMainLogFile,
        int timeoutSec,
        MultiplayerRunState state,
        SmokeProcessResult serverProcResult,
        Stopwatch sw)
    {
        var duration = Math.Round(sw.Elapsed.TotalSeconds, 2);
        var serverLogReport = AnalyzeLogsIfPresent(serverLogPath, modId);
        var clientLogReport = AnalyzeLogsIfPresent(clientLogPath, modId);

        if (state.AuthRequiredObserved || clientLogReport?.Milestones.ClientLoginRequired == true)
        {
            return new SmokeTestReport(false, SmokeOutcome.ClientAuthRequired, "multiplayer", profile.VersionId, modId, modSide,
                clientDataPath, runDir, request.KeepLogs, duration, state.ClientProcResult?.ExitCode ?? serverProcResult.ExitCode,
                BuildClientAuthRequiredMessage(clientDataPath, "multiplayer"), serverLogReport, clientLogReport);
        }

        var serverReady = state.ServerReadyObserved || serverLogReport?.Milestones.ServerRunning == true;
        if (!serverReady)
            return BuildMultiplayerServerNotReadyReport(profile.VersionId, modId, modSide, serverDataPath, runDir, request.KeepLogs, duration, serverLogReport, clientLogReport, serverProcResult);

        return EvaluateMultiplayerClientAndFinalReport(request, profile.VersionId, modId, modSide, serverDataPath, runDir, serverMainLogFile, timeoutSec, duration, serverLogReport, clientLogReport, state, serverProcResult);
    }

    private static SmokeTestReport EvaluateMultiplayerClientAndFinalReport(
        SmokeRunRequest request, string versionId, string? modId, string? modSide, string serverDataPath, string runDir,
        string serverMainLogFile, int timeoutSec, double duration, LogAnalysisReport? serverLogReport, LogAnalysisReport? clientLogReport,
        MultiplayerRunState state, SmokeProcessResult serverProcResult)
    {
        var clientReady = state.ClientFinalized || clientLogReport?.Milestones.ClientLevelFinalized == true;
        var joinObserved = state.ServerPlayerJoined || FileHasPlayerJoin(serverMainLogFile);
        var milestoneReady = clientReady && joinObserved;

        if (state.ClientProcResult?.TimedOut == true && !milestoneReady)
        {
            return new SmokeTestReport(false, SmokeOutcome.TimedOut, "multiplayer", versionId, modId, modSide,
                serverDataPath, runDir, request.KeepLogs, duration, state.ClientProcResult.ExitCode,
                $"Vintage Story multiplayer smoke test timed out after {timeoutSec}s (clientFinalized={clientReady}, serverJoined={joinObserved}).",
                serverLogReport, clientLogReport);
        }

        return BuildFinalMultiplayerReport(request, versionId, modId, modSide, serverDataPath, runDir, duration, timeoutSec, milestoneReady, serverLogReport, clientLogReport, state, serverProcResult);
    }

    private static SmokeTestReport BuildMultiplayerServerNotReadyReport(
        string versionId, string? modId, string? modSide, string serverDataPath, string runDir, bool keepLogs,
        double duration, LogAnalysisReport? serverLogReport, LogAnalysisReport? clientLogReport, SmokeProcessResult serverProcResult)
    {
        var outcome = serverProcResult.TimedOut ? SmokeOutcome.TimedOut : SmokeOutcome.CrashedOrFailed;
        var msg = BuildSummaryMessage(false, "multiplayer (server)", modId, false, IsModLoaded(serverLogReport, modId),
            IsModUnexpectedlyDisabled(serverLogReport, "multiplayer", modId, modSide), serverLogReport?.CrashCount ?? 0,
            serverLogReport?.TargetModErrorCount ?? 0, serverLogReport?.BackgroundErrorCount ?? 0, serverLogReport, serverProcResult);
        return new SmokeTestReport(false, outcome, "multiplayer", versionId, modId, modSide, serverDataPath, runDir, keepLogs, duration, serverProcResult.ExitCode, msg, serverLogReport, clientLogReport);
    }

    private static SmokeTestReport BuildFinalMultiplayerReport(
        SmokeRunRequest request, string versionId, string? modId, string? modSide, string serverDataPath, string runDir,
        double duration, int timeoutSec, bool milestoneReady, LogAnalysisReport? serverLogReport, LogAnalysisReport? clientLogReport,
        MultiplayerRunState state, SmokeProcessResult serverProcResult)
    {
        var serverLoaded = string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase) || IsModLoaded(serverLogReport, modId);
        var clientLoaded = string.Equals(modSide, "Server", StringComparison.OrdinalIgnoreCase) || IsModLoaded(clientLogReport, modId);
        var modLoaded = serverLoaded && clientLoaded;
        var modDisabled = IsModUnexpectedlyDisabled(serverLogReport, "multiplayer", modId, modSide)
            || IsModUnexpectedlyDisabled(clientLogReport, "multiplayer", modId, modSide);
        var (crashes, targetErrors, bgErrors) = SumLogCounts(serverLogReport, clientLogReport);
        var isSuccess = IsSmokeSuccess(milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors, request.FailOnBackgroundErrors);

        var procResult = state.ClientProcResult ?? serverProcResult;
        var anyTimedOut = state.ClientProcResult?.TimedOut == true || serverProcResult.TimedOut;
        var summary = BuildSummaryMessage(isSuccess, "multiplayer", modId, milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors,
            serverLogReport ?? clientLogReport, procResult)
            + FormatKeepOpenSuffix(request.KeepOpen, milestoneReady, anyTimedOut, timeoutSec);
        return new SmokeTestReport(isSuccess, isSuccess ? SmokeOutcome.Completed : SmokeOutcome.CrashedOrFailed, "multiplayer", versionId,
            modId, modSide, serverDataPath, runDir, request.KeepLogs, duration, procResult.ExitCode,
            summary, serverLogReport, clientLogReport,
            ExecutedCommands: state.ExecutedCommands.Count > 0 ? state.ExecutedCommands : null,
            CommandOutputExcerpt: NullIfEmpty(state.CommandOutputSb));
    }

    private static string? NullIfEmpty(StringBuilder sb) => sb.Length > 0 ? sb.ToString().Trim() : null;

    private static (int Crashes, int TargetErrors, int BgErrors) SumLogCounts(LogAnalysisReport? a, LogAnalysisReport? b) =>
        ((a?.CrashCount ?? 0) + (b?.CrashCount ?? 0),
         (a?.TargetModErrorCount ?? 0) + (b?.TargetModErrorCount ?? 0),
         (a?.BackgroundErrorCount ?? 0) + (b?.BackgroundErrorCount ?? 0));

    private static bool IsSmokeSuccess(bool milestoneReady, bool modLoaded, bool modDisabled, int crashes, int targetErrors, int bgErrors, bool failOnBgErrors) =>
        milestoneReady && modLoaded && !modDisabled && crashes == 0 && targetErrors == 0 && (!failOnBgErrors || bgErrors == 0);

    private LogAnalysisReport? AnalyzeLogsIfPresent(string logDir, string? modId) =>
        _logAnalyzer.AnalyzeLogsIfPresent(logDir, modId);

    private static bool IsModLoaded(LogAnalysisReport? report, string? modId) =>
        !string.IsNullOrWhiteSpace(modId) &&
        (report?.LoadedModIds.Any(m => m.Equals(modId, StringComparison.OrdinalIgnoreCase)) ?? false);

    private static bool IsModUnexpectedlyDisabled(LogAnalysisReport? report, string mode, string? modId, string? modSide) =>
        !string.IsNullOrWhiteSpace(modId) &&
        (report?.DisabledMods.Any(d =>
            d.ModId.Equals(modId, StringComparison.OrdinalIgnoreCase) &&
            IsUnexpectedSideDisable(mode, modSide, d.Side)) ?? false);

    internal static bool ShouldDwellForCommands(bool dispatched, int waitSeconds, DateTime? dispatchedUtc, DateTime nowUtc) =>
        dispatched && waitSeconds > 0 && dispatchedUtc.HasValue && (nowUtc - dispatchedUtc.Value).TotalSeconds < waitSeconds;

    internal static void AppendBoundedCommandOutput(StringBuilder sb, string text)
    {
        var remaining = MaxCommandOutputChars - sb.Length;
        if (string.IsNullOrWhiteSpace(text) || remaining <= 0)
        {
            return;
        }

        var trimmed = text.Trim();
        if (sb.Length > 0)
        {
            var sepLen = Environment.NewLine.Length;
            if (remaining <= sepLen)
            {
                return;
            }
            sb.AppendLine();
            remaining -= sepLen;
        }

        sb.Append(trimmed.Length <= remaining ? trimmed : trimmed.AsSpan(0, remaining));
    }

    internal static long GetFileLengthSafe(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static bool FileHasPlayerJoin(string serverMainLogFile)
    {
        try
        {
            if (!File.Exists(serverMainLogFile)) return false;
            using var fs = new FileStream(serverMainLogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            return ContainsServerPlayerJoin(sr.ReadToEnd());
        }
        catch
        {
            return false;
        }
    }

    public void ValidateIsolatedSandboxPaths(string dataPath, string logPath, VsInstallProfile profile)
    {
        if (string.IsNullOrWhiteSpace(dataPath) || string.IsNullOrWhiteSpace(logPath))
        {
            throw new InvalidOperationException("BR-07 violation: sandbox dataPath and logPath must not be empty.");
        }

        var fullData = NormalizeDirectoryPath(dataPath);
        var fullLog = NormalizeDirectoryPath(logPath);
        var sandboxRoot = NormalizeDirectoryPath(_registry.Paths.SandboxDirectory);

        if (!IsSubPathOrEqual(fullData, sandboxRoot) || !IsSubPathOrEqual(fullLog, sandboxRoot))
        {
            throw new InvalidOperationException(
                $"BR-07 violation: Smoke test dataPath ('{dataPath}') and logPath ('{logPath}') must reside inside the isolated toolkit sandbox ('{_registry.Paths.SandboxDirectory}').");
        }

        var forbidden = CollectForbiddenSandboxPaths(profile);
        foreach (var (label, forbiddenRaw) in forbidden)
        {
            var normForbidden = NormalizeDirectoryPath(forbiddenRaw);
            if (PathsOverlap(fullData, normForbidden) || PathsOverlap(fullLog, normForbidden))
            {
                throw new InvalidOperationException(
                    $"BR-07 violation: Refusing to run smoke test with path overlapping live/protected {label} ('{forbiddenRaw}').");
            }
        }
    }

    private static List<(string Label, string Path)> CollectForbiddenSandboxPaths(VsInstallProfile profile)
    {
        var forbidden = new List<(string Label, string Path)>
        {
            ("GamePath", profile.GamePath),
            ("GamePath/Data", Path.Combine(profile.GamePath, "Data"))
        };
        if (!string.IsNullOrWhiteSpace(profile.DefaultDataPath))
            forbidden.Add(("DefaultDataPath", profile.DefaultDataPath));

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            forbidden.Add(("%APPDATA%/VintagestoryData", Path.Combine(appData, "VintagestoryData")));

        foreach (var mp in profile.ModPaths.Where(m => !string.IsNullOrWhiteSpace(m)))
            forbidden.Add(("Registered ModPath", mp));
        return forbidden;
    }

    internal static (string? ModId, string? Side, string? Error) ReadModIdentity(string fullModPath, bool isZip)
    {
        string? content = null;
        if (isZip)
        {
            using var archive = ZipFile.OpenRead(fullModPath);
            var entry = archive.Entries.FirstOrDefault(e =>
                e.FullName.Replace('\\', '/').TrimStart('/').Equals("modinfo.json", StringComparison.OrdinalIgnoreCase));
            if (entry is not null)
            {
                using var sr = new StreamReader(entry.Open());
                content = sr.ReadToEnd();
            }
        }
        else
        {
            var miPath = Path.Combine(fullModPath, "modinfo.json");
            if (File.Exists(miPath))
            {
                content = File.ReadAllText(miPath);
            }
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return (null, null, "modinfo.json is missing or empty.");
        }

        try
        {
            if (RelaxedJsonParser.Parse(content) is JObject obj)
            {
                var modId = obj.Properties().FirstOrDefault(p => p.Name.Equals("modid", StringComparison.OrdinalIgnoreCase))?.Value?.ToString()?.Trim();
                var side = obj.Properties().FirstOrDefault(p => p.Name.Equals("side", StringComparison.OrdinalIgnoreCase))?.Value?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(modId))
                {
                    return (null, side, "modinfo.json is missing required 'modid'.");
                }
                return (modId, string.IsNullOrWhiteSpace(side) ? "Universal" : side, null);
            }

            return (null, null, "modinfo.json root must be a JSON object.");
        }
        catch (Exception ex)
        {
            return (null, null, $"modinfo.json failed to parse: {ex.Message}");
        }
    }

    internal static string ResolveExecutablePath(string gamePath, string mode)
    {
        var primaryName = mode == "client" ? "Vintagestory.exe" : "VintagestoryServer.exe";
        var primary = Path.Combine(gamePath, primaryName);
        if (File.Exists(primary))
        {
            return primary;
        }

        var unixName = mode == "client" ? "Vintagestory" : "VintagestoryServer";
        var unixPath = Path.Combine(gamePath, unixName);
        if (File.Exists(unixPath))
        {
            return unixPath;
        }

        throw new InvalidOperationException($"Could not find '{primaryName}' (or '{unixName}') inside '{gamePath}'.");
    }

    internal static string? StageTargetMod(
        string fullModPath,
        bool isZip,
        string? modId,
        string gamePath,
        bool buildCode,
        string stagedModsDir,
        string buildOutDir)
    {
        Directory.CreateDirectory(stagedModsDir);
        if (isZip)
        {
            File.Copy(fullModPath, Path.Combine(stagedModsDir, Path.GetFileName(fullModPath)), overwrite: true);
            return null;
        }

        var folderName = ToolkitPaths.SanitizeVersionId(string.IsNullOrWhiteSpace(modId) ? Path.GetFileName(fullModPath) : modId);
        var destDir = Path.Combine(stagedModsDir, folderName);
        Directory.CreateDirectory(destDir);

        CopyIfExists(Path.Combine(fullModPath, "modinfo.json"), Path.Combine(destDir, "modinfo.json"));
        CopyIfExists(Path.Combine(fullModPath, "modicon.png"), Path.Combine(destDir, "modicon.png"));
        CopyDirIfExists(Path.Combine(fullModPath, "assets"), Path.Combine(destDir, "assets"));
        CopyDirIfExists(Path.Combine(fullModPath, "native"), Path.Combine(destDir, "native"));

        var csprojs = FindCsprojs(fullModPath);
        if (buildCode && csprojs.Count > 0)
            return StageBuiltCsprojs(csprojs, gamePath, buildOutDir, destDir);

        var rootDlls = Directory.EnumerateFiles(fullModPath, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(d => !IsGameProvidedDll(Path.GetFileName(d)))
            .ToList();
        if (rootDlls.Count > 0)
        {
            foreach (var dll in rootDlls) CopyDllWithPdb(dll, destDir);
            return null;
        }

        CopyDirIfExists(Path.Combine(fullModPath, "src"), Path.Combine(destDir, "src"));
        return null;
    }

    private static List<string> FindCsprojs(string fullModPath)
    {
        var csprojs = Directory.EnumerateFiles(fullModPath, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        var srcDir = Path.Combine(fullModPath, "src");
        return csprojs.Count == 0 && Directory.Exists(srcDir)
            ? Directory.EnumerateFiles(srcDir, "*.csproj", SearchOption.TopDirectoryOnly).ToList()
            : csprojs;
    }

    internal static string? StageBuiltCsprojs(List<string> csprojs, string gamePath, string buildOutDir, string destDir)
    {
        Directory.CreateDirectory(buildOutDir);
        foreach (var csproj in csprojs)
        {
            var err = BuildCsprojToDirectory(csproj, gamePath, buildOutDir);
            if (err is not null) return err;
        }

        foreach (var dll in Directory.EnumerateFiles(buildOutDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            if (!IsGameProvidedDll(Path.GetFileName(dll)))
                CopyDllWithPdb(dll, destDir);
        }

        CopyDirIfExists(Path.Combine(buildOutDir, "native"), Path.Combine(destDir, "native"));
        return null;
    }

    private static void CopyDllWithPdb(string dllPath, string destDir)
    {
        File.Copy(dllPath, Path.Combine(destDir, Path.GetFileName(dllPath)), overwrite: true);
        var pdb = Path.ChangeExtension(dllPath, ".pdb");
        CopyIfExists(pdb, Path.Combine(destDir, Path.GetFileName(pdb)));
    }

    private static void CopyDirIfExists(string src, string dest)
    {
        if (Directory.Exists(src))
            CopyDirectoryRecursive(src, dest);
    }

    internal static string? BuildCsprojToDirectory(string csprojPath, string gamePath, string buildOutDir)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(csprojPath);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(buildOutDir);
        psi.ArgumentList.Add($"-p:VintageStoryPath={gamePath}");
        psi.Environment["VINTAGE_STORY"] = gamePath;

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return $"Failed to start 'dotnet build' for '{csprojPath}'.";
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            Task.WhenAll(stdoutTask, stderrTask).WaitAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return $"'dotnet build' timed out after 90s for '{Path.GetFileName(csprojPath)}'.";
        }

        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
        if (proc.ExitCode != 0)
        {
            var combined = (stdout + "\n" + stderr).Trim();
            var snippet = combined.Length > 800 ? combined[..800] + "..." : combined;
            return $"dotnet build failed (exit {proc.ExitCode}) before smoke launch: {snippet}";
        }

        return null;
    }

    private static bool ProcessExtraModPath(string raw, string stagedExtraModsDir, ref int extraIdx, Action<string> addDir)
    {
        var full = Path.GetFullPath(raw.Trim());
        if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(stagedExtraModsDir);
            File.Copy(full, Path.Combine(stagedExtraModsDir, Path.GetFileName(full)), overwrite: true);
            return true;
        }
        if (!Directory.Exists(full))
            throw new InvalidOperationException($"Extra mod path '{full}' does not exist.");
        if (!File.Exists(Path.Combine(full, "modinfo.json")))
        {
            addDir(full);
            return false;
        }
        Directory.CreateDirectory(stagedExtraModsDir);
        var uniqueName = $"{extraIdx++}_{ToolkitPaths.SanitizeVersionId(Path.GetFileName(full))}";
        StageUnpackedExtraMod(full, Path.Combine(stagedExtraModsDir, uniqueName));
        return true;
    }

    internal static List<string> BuildModSearchPaths(
        VsInstallProfile profile,
        bool includeInstalledModpack,
        IReadOnlyList<string>? extraModPaths,
        string stagedExtraModsDir,
        string stagedModsDir)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string dir)
        {
            var full = Path.GetFullPath(dir);
            if (Directory.Exists(full) && seen.Add(full))
            {
                dirs.Add(full);
            }
        }

        if (includeInstalledModpack)
        {
            foreach (var mp in profile.ModPaths)
            {
                AddDir(mp);
            }
        }

        bool usedStagedExtra = false;
        int extraIdx = 0;
        if (extraModPaths is not null)
        {
            foreach (var raw in extraModPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
                usedStagedExtra |= ProcessExtraModPath(raw, stagedExtraModsDir, ref extraIdx, AddDir);
        }

        if (usedStagedExtra)
        {
            AddDir(stagedExtraModsDir);
        }

        AddDir(stagedModsDir);
        return dirs;
    }

    internal static List<string> BuildProcessArguments(
        string mode,
        string dataPath,
        string logPath,
        string clientWorldName,
        List<string> modSearchDirs)
    {
        if (mode == "server")
        {
            return BuildServerArguments(dataPath, logPath, AllocateEphemeralLoopbackPort(), modSearchDirs);
        }

        var args = new List<string>
        {
            "--dataPath", dataPath,
            "--logPath", logPath,
            "--openWorld", clientWorldName,
            "-p", "creativebuilding"
        };
        AppendAddModPath(args, modSearchDirs);
        return args;
    }

    internal static List<string> BuildServerArguments(
        string dataPath,
        string logPath,
        int port,
        List<string> modSearchDirs)
    {
        var args = new List<string>
        {
            "--dataPath", dataPath,
            "--logPath", logPath,
            "--ip", "127.0.0.1",
            "--port", port.ToString(),
            "--maxclients", "1",
            "--reducedthreads",
            "--archiveLogFileCount", "0"
        };
        AppendAddModPath(args, modSearchDirs);
        return args;
    }

    internal static List<string> BuildMultiplayerClientArguments(
        string dataPath,
        string logPath,
        int port,
        List<string> modSearchDirs)
    {
        var args = new List<string>
        {
            "--dataPath", dataPath,
            "--logPath", logPath,
            "--connect", $"127.0.0.1:{port}"
        };
        AppendAddModPath(args, modSearchDirs);
        return args;
    }

    private static void AppendAddModPath(List<string> args, List<string> modSearchDirs)
    {
        if (modSearchDirs.Count > 0)
        {
            // VS CommandLine.Parser rejects repeated --addModPath flags; pass once followed by all directories.
            args.Add("--addModPath");
            args.AddRange(modSearchDirs);
        }
    }

    internal static int AllocateEphemeralLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static readonly string[] ServerReadyMarkers =
    [
        "Dedicated Server now running",
        "Singleplayer Server now running",
        "Threaded Server now running"
    ];

    private static readonly string[] ServerPlayerJoinMarkers =
    [
        "joins.",
        "joined the game",
        "now playing"
    ];

    private static bool ContainsAnyIgnoreCase(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsServerReady(string text) =>
        ContainsAnyIgnoreCase(text, ServerReadyMarkers);

    internal static bool ContainsClientAuthRequired(string text) =>
        ContainsAnyIgnoreCase(
            text,
            "Cached session key is invalid, require login",
            "Server validation response: Bad");

    private static bool ContainsServerPlayerJoin(string text) =>
        ContainsAnyIgnoreCase(text, ServerPlayerJoinMarkers);

    private static bool IsUnexpectedSideDisable(string mode, string? declaredModSide, string disabledOnSide)
    {
        if ((mode is "client" or "multiplayer") &&
            string.Equals(declaredModSide, "Client", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(disabledOnSide, "Server", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if ((mode is "client" or "multiplayer") &&
            string.Equals(declaredModSide, "Server", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(disabledOnSide, "Client", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static string BuildSummaryMessage(
        bool isSuccess,
        string mode,
        string? modId,
        bool milestoneReady,
        bool modLoaded,
        bool modDisabled,
        int crashes,
        int targetErrors,
        int bgErrors,
        LogAnalysisReport? logReport,
        SmokeProcessResult procResult)
    {
        if (isSuccess)
        {
            return $"Vintage Story {mode} smoke test passed: mod '{modId ?? "unknown"}' loaded cleanly with 0 target errors and 0 crashes" +
                   (bgErrors > 0 ? $" ({bgErrors} background modpack error(s) observed)." : ".");
        }

        var reasons = CollectFailureReasons(mode, modId, milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors, logReport);
        var detail = $"Vintage Story {mode} smoke test failed: {string.Join("; ", reasons)}.";
        return detail + FormatProcessOutputTail(milestoneReady, procResult);
    }

    private static List<string> CollectFailureReasons(
        string mode, string? modId, bool milestoneReady, bool modLoaded, bool modDisabled,
        int crashes, int targetErrors, int bgErrors, LogAnalysisReport? logReport)
    {
        var reasons = new List<string>();
        if (!milestoneReady) reasons.Add($"{mode} did not reach startup readiness");
        if (modDisabled) reasons.Add($"mod '{modId}' was disabled as side-incompatible");
        else if (!modLoaded) reasons.Add($"mod '{modId}' did not appear in loaded mods list");
        if (crashes > 0) reasons.Add($"{crashes} crash(es)");
        if (targetErrors > 0) reasons.Add($"{targetErrors} error(s) attributed to '{modId}'");
        if (IsBackgroundOnlyFailure(bgErrors, targetErrors, crashes, milestoneReady, modLoaded, modDisabled))
            reasons.Add($"{bgErrors} background error(s) with failOnBackgroundErrors=true");
        if (logReport is null) reasons.Add("no log files were produced");
        return reasons;
    }

    private static bool IsBackgroundOnlyFailure(int bgErrors, int targetErrors, int crashes, bool milestoneReady, bool modLoaded, bool modDisabled) =>
        bgErrors > 0 && targetErrors == 0 && crashes == 0 && milestoneReady && modLoaded && !modDisabled;

    private static string FormatProcessOutputTail(bool milestoneReady, SmokeProcessResult procResult)
    {
        var processTail = !string.IsNullOrWhiteSpace(procResult.StdErr)
            ? procResult.StdErr.Trim()
            : (!milestoneReady && !string.IsNullOrWhiteSpace(procResult.StdOut) ? procResult.StdOut.Trim() : null);
        if (string.IsNullOrWhiteSpace(processTail)) return "";
        var snippet = processTail.Length > 400 ? processTail[^400..] : processTail;
        return $" Process output: {snippet.Replace("\r", "").Replace("\n", " | ")}";
    }

    internal static void CleanupRunArtifacts(string mode, string runDir, string dataPath, string clientWorldName, bool keepLogs, bool keepWorld = false)
    {
        if (mode == "client")
        {
            // Keep sandbox/client-data/clientsettings.json intact; delete throwaway world save & unpack cache.
            if (!keepWorld)
            {
                TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs"));
                TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs-wal"));
                TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs-shm"));
                TryDeleteDirectory(Path.Combine(dataPath, "BackupSaves"));
            }
            TryDeleteDirectory(Path.Combine(dataPath, "Cache", "unpack"));
        }

        if (!keepLogs)
        {
            TryDeleteDirectory(runDir);
            return;
        }

        // Retain only compact logs/; delete heavy world data, staged mods, and build output.
        if (mode == "server")
        {
            TryDeleteDirectory(Path.Combine(runDir, "data"));
        }
        else if (mode == "multiplayer")
        {
            TryDeleteDirectory(Path.Combine(runDir, "server-data"));
        }
        TryDeleteDirectory(Path.Combine(runDir, "staged-mods"));
        TryDeleteDirectory(Path.Combine(runDir, "staged-extra-mods"));
        TryDeleteDirectory(Path.Combine(runDir, "build-out"));
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var full = ResolveRealPath(Path.GetFullPath(path.Trim()));
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static string ResolveRealPath(string fullPath)
    {
        var remaining = new Stack<string>();
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current) && !File.Exists(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
            {
                break;
            }
            remaining.Push(Path.GetFileName(current));
            current = parent;
        }

        current = ResolveDirectoryLinkTargetSafe(current);
        while (remaining.Count > 0)
            current = Path.Combine(current, remaining.Pop());
        return Path.GetFullPath(current);
    }

    private static string ResolveDirectoryLinkTargetSafe(string current)
    {
        if (!Directory.Exists(current)) return current;
        try
        {
            var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName ?? current;
        }
        catch { return current; }
    }

    private static bool IsSubPathOrEqual(string candidate, string parent)
    {
        var comparison = (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return candidate.StartsWith(parent, comparison);
    }

    private static void StageUnpackedExtraMod(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        CopyIfExists(Path.Combine(sourceDir, "modinfo.json"), Path.Combine(destDir, "modinfo.json"));
        CopyIfExists(Path.Combine(sourceDir, "modicon.png"), Path.Combine(destDir, "modicon.png"));

        var assetsDir = Path.Combine(sourceDir, "assets");
        if (Directory.Exists(assetsDir)) CopyDirectoryRecursive(assetsDir, Path.Combine(destDir, "assets"));

        var nativeDir = Path.Combine(sourceDir, "native");
        if (Directory.Exists(nativeDir)) CopyDirectoryRecursive(nativeDir, Path.Combine(destDir, "native"));

        var rootDlls = Directory.EnumerateFiles(sourceDir, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(d => !IsGameProvidedDll(Path.GetFileName(d)))
            .ToList();
        if (rootDlls.Count > 0)
        {
            foreach (var dll in rootDlls)
            {
                File.Copy(dll, Path.Combine(destDir, Path.GetFileName(dll)), overwrite: true);
            }
        }
        else if (Directory.Exists(Path.Combine(sourceDir, "src")))
        {
            CopyDirectoryRecursive(Path.Combine(sourceDir, "src"), Path.Combine(destDir, "src"));
        }
    }

    private static bool PathsOverlap(string a, string b) =>
        IsSubPathOrEqual(a, b) || IsSubPathOrEqual(b, a);

    private static void CopyIfExists(string src, string dst)
    {
        if (File.Exists(src))
        {
            File.Copy(src, dst, overwrite: true);
        }
    }

    internal static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(subDir);
            if (IgnoredDirNames.Contains(name))
            {
                continue;
            }
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, name));
        }
    }

    private static void TryDeleteFile(string path) => FileSystemHelpers.TryDeleteFile(path);

    private static void TryDeleteDirectory(string path) => FileSystemHelpers.TryDeleteDirectory(path);
}
