using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;

namespace VSModToolkit.Core.Smoke;

public sealed class SandboxSmokeRunnerService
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

    private readonly InstallRegistryService _registry;
    private readonly LogAnalyzerService _logAnalyzer;
    private readonly ISmokeProcessRunner _processRunner;

    public SandboxSmokeRunnerService(
        InstallRegistryService registry,
        LogAnalyzerService logAnalyzer,
        ISmokeProcessRunner processRunner)
    {
        _registry = registry;
        _logAnalyzer = logAnalyzer;
        _processRunner = processRunner;
    }

    public SmokeTestReport RunSmokeTest(SmokeRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModPath))
        {
            throw new InvalidOperationException("modPath must not be empty.");
        }

        var fullModPath = Path.GetFullPath(request.ModPath.Trim());
        var isZip = File.Exists(fullModPath) && fullModPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var isDir = Directory.Exists(fullModPath);
        if (!isZip && !isDir)
        {
            throw new InvalidOperationException($"Mod path '{fullModPath}' does not exist as a directory or .zip archive.");
        }

        var mode = (request.Mode ?? "server").Trim().ToLowerInvariant();
        if (mode is not ("server" or "client" or "multiplayer"))
        {
            throw new InvalidOperationException($"Invalid smoke mode '{request.Mode}'. Expected 'server', 'client', or 'multiplayer'.");
        }

        var commands = request.ServerCommands?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToList() ?? [];
        if (commands.Count > 0 && mode == "client")
        {
            throw new InvalidOperationException(
                "serverCommands is only supported in 'server' and 'multiplayer' modes because Vintagestory.exe has no ServerConsole stdin. Use mode=\"server\"/\"multiplayer\" or vs_debug_session.");
        }
        var commandWaitSec = Math.Clamp(request.CommandWaitSeconds, 0, 30);

        var profile = _registry.ResolveInstall(request.Version);
        var (modId, modSide, modInfoError) = ReadModIdentity(fullModPath, isZip);

        if (modInfoError is not null)
        {
            return new SmokeTestReport(
                IsSuccess: false,
                Outcome: SmokeOutcome.CrashedOrFailed,
                Mode: mode,
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: "",
                SandboxLogPath: "",
                LogsRetained: false,
                DurationSeconds: 0,
                ExitCode: null,
                SummaryMessage: $"Cannot smoke-test mod '{fullModPath}': {modInfoError}",
                LogReport: null);
        }

        // BR-08: Refuse silent pass for Client-only mods in headless server mode.
        if (mode == "server" && string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase))
        {
            return new SmokeTestReport(
                IsSuccess: false,
                Outcome: SmokeOutcome.RefusedSideMismatch,
                Mode: mode,
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: "",
                SandboxLogPath: "",
                LogsRetained: false,
                DurationSeconds: 0,
                ExitCode: null,
                SummaryMessage:
                    $"BR-08 refusal: Mod '{modId ?? Path.GetFileName(fullModPath)}' declares \"side\": \"Client\". " +
                    "VintagestoryServer.exe disables client-only mods without loading them. Re-run vs_run_smoke_test with mode=\"client\".",
                LogReport: null);
        }

        var exePath = ResolveExecutablePath(profile.GamePath, mode);
        var runId = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var runDir = Path.Combine(_registry.Paths.SandboxRunsDirectory, runId);
        var dataPath = mode == "client"
            ? _registry.Paths.SandboxClientDataDirectory
            : Path.Combine(runDir, "data");
        var logPath = Path.Combine(runDir, "logs");

        // BR-07: Hard-reject any data/log path overlapping live production or game folders.
        ValidateIsolatedSandboxPaths(dataPath, logPath, profile);

        // Pre-check session file existence only (never read/print/copy clientsettings.json).
        if (mode is "client" or "multiplayer" && !HasClientSessionFile(_registry.Paths.SandboxClientDataDirectory))
        {
            var clientDataDir = _registry.Paths.SandboxClientDataDirectory;
            return new SmokeTestReport(
                IsSuccess: false,
                Outcome: SmokeOutcome.ClientAuthRequired,
                Mode: mode,
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: clientDataDir,
                SandboxLogPath: "",
                LogsRetained: false,
                DurationSeconds: 0,
                ExitCode: null,
                SummaryMessage: BuildClientAuthRequiredMessage(clientDataDir, mode),
                LogReport: null);
        }

        var sw = Stopwatch.StartNew();
        var clientWorldName = $"vsmodsmoke_{runId}";
        var stagedModsDir = Path.Combine(runDir, "staged-mods");
        var stagedExtraModsDir = Path.Combine(runDir, "staged-extra-mods");
        var buildOutDir = Path.Combine(runDir, "build-out");

        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(logPath);

        try
        {
            // 1. Stage target mod cleanly (avoiding ModContainer bin/obj/.cs+.dll traps)
            var buildError = StageTargetMod(fullModPath, isZip, modId, profile.GamePath, request.BuildCode, stagedModsDir, buildOutDir);
            if (buildError is not null)
            {
                sw.Stop();
                return new SmokeTestReport(
                    IsSuccess: false,
                    Outcome: SmokeOutcome.BuildFailed,
                    Mode: mode,
                    TargetVersion: profile.VersionId,
                    ModId: modId,
                    ModSide: modSide,
                    SandboxDataPath: dataPath,
                    SandboxLogPath: logPath,
                    LogsRetained: false,
                    DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                    ExitCode: null,
                    SummaryMessage: buildError,
                    LogReport: null);
            }

            // 2. Collect --addModPath search directories (zero-copy for modpack dirs, staged for individual mods)
            var modSearchDirs = BuildModSearchPaths(profile, request.IncludeInstalledModpack, request.ExtraModPaths, stagedExtraModsDir, stagedModsDir);

            if (mode == "multiplayer")
            {
                return RunMultiplayerSmoke(
                    request,
                    profile,
                    modId,
                    modSide,
                    runDir,
                    modSearchDirs,
                    commands,
                    commandWaitSec,
                    sw);
            }

            // 3. Build process arguments (single --addModPath flag followed by all dirs per CommandLine.Parser)
            var args = BuildProcessArguments(mode, dataPath, logPath, clientWorldName, modSearchDirs);
            var primaryLogFile = mode == "client" ? "client-main.log" : "server-main.log";
            var timeoutSec = Math.Clamp(request.TimeoutSeconds, 15, 600);

            bool readyObserved = false;
            bool authRequiredObserved = false;
            bool commandsDispatched = false;
            DateTime? commandsDispatchedUtc = null;
            var executedCommands = new List<string>();
            var commandOutputSb = new StringBuilder();

            var spec = new SmokeProcessSpec(
                FileName: exePath,
                WorkingDirectory: profile.GamePath,
                Arguments: args,
                LogDirectory: logPath,
                PrimaryLogFileName: primaryLogFile,
                TimeoutSeconds: timeoutSec,
                IsHeadlessServer: mode == "server",
                GracefulStopOnTimeout: request.KeepOpen);

            var procResult = _processRunner.Run(spec, ctx =>
            {
                var combined = (ctx.LatestOutputLine ?? "") + "\n" + ctx.LogFileSnapshot;
                if (mode == "server")
                {
                    if (ContainsServerReady(combined))
                    {
                        readyObserved = true;
                    }

                    if (readyObserved)
                    {
                        if (commands.Count > 0 && !commandsDispatched)
                        {
                            foreach (var cmd in commands)
                            {
                                ctx.SendStdinLine?.Invoke(cmd);
                                executedCommands.Add(cmd);
                            }
                            commandsDispatched = true;
                            commandsDispatchedUtc = DateTime.UtcNow;
                        }
                        else if (commandsDispatched)
                        {
                            AppendBoundedCommandOutput(commandOutputSb, combined);
                        }

                        if (ShouldDwellForCommands(commandsDispatched, commandWaitSec, commandsDispatchedUtc, DateTime.UtcNow))
                        {
                            return SmokeSignal.Continue;
                        }

                        return request.KeepOpen ? SmokeSignal.Continue : SmokeSignal.SendServerStop;
                    }
                }
                else
                {
                    if (ContainsClientAuthRequired(combined))
                    {
                        authRequiredObserved = true;
                        return SmokeSignal.TerminateClientWindow;
                    }

                    if (combined.Contains("Received level finalize", StringComparison.OrdinalIgnoreCase))
                    {
                        readyObserved = true;
                        return request.KeepOpen ? SmokeSignal.Continue : SmokeSignal.TerminateClientWindow;
                    }
                }

                return SmokeSignal.Continue;
            });

            sw.Stop();

            // 4. Analyze all generated logs before cleanup
            LogAnalysisReport? logReport = null;
            if (Directory.Exists(logPath) && Directory.EnumerateFiles(logPath, "*.log", SearchOption.TopDirectoryOnly).Any())
            {
                logReport = _logAnalyzer.AnalyzeLogs(logPath, targetModId: modId, includeWarnings: true);
            }

            if (authRequiredObserved || logReport?.Milestones.ClientLoginRequired == true)
            {
                return new SmokeTestReport(
                    IsSuccess: false,
                    Outcome: SmokeOutcome.ClientAuthRequired,
                    Mode: mode,
                    TargetVersion: profile.VersionId,
                    ModId: modId,
                    ModSide: modSide,
                    SandboxDataPath: dataPath,
                    SandboxLogPath: logPath,
                    LogsRetained: request.KeepLogs,
                    DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                    ExitCode: procResult.ExitCode,
                    SummaryMessage: BuildClientAuthRequiredMessage(dataPath, mode),
                    LogReport: logReport);
            }

            bool milestoneReady = readyObserved ||
                (mode == "server" && logReport?.Milestones.ServerRunning == true) ||
                (mode == "client" && logReport?.Milestones.ClientLevelFinalized == true);

            if (procResult.TimedOut && !milestoneReady)
            {
                return new SmokeTestReport(
                    IsSuccess: false,
                    Outcome: SmokeOutcome.TimedOut,
                    Mode: mode,
                    TargetVersion: profile.VersionId,
                    ModId: modId,
                    ModSide: modSide,
                    SandboxDataPath: dataPath,
                    SandboxLogPath: logPath,
                    LogsRetained: request.KeepLogs,
                    DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                    ExitCode: procResult.ExitCode,
                    SummaryMessage: $"Vintage Story {mode} smoke test timed out after {timeoutSec}s before reaching startup readiness.",
                    LogReport: logReport);
            }

            bool modLoaded = !string.IsNullOrWhiteSpace(modId) &&
                (logReport?.LoadedModIds.Any(m => m.Equals(modId, StringComparison.OrdinalIgnoreCase)) ?? false);
            bool modDisabled = !string.IsNullOrWhiteSpace(modId) &&
                (logReport?.DisabledMods.Any(d =>
                    d.ModId.Equals(modId, StringComparison.OrdinalIgnoreCase) &&
                    IsUnexpectedSideDisable(mode, modSide, d.Side)) ?? false);
            int crashes = logReport?.CrashCount ?? 0;
            int targetErrors = logReport?.TargetModErrorCount ?? 0;
            int bgErrors = logReport?.BackgroundErrorCount ?? 0;

            bool isSuccess = milestoneReady
                && modLoaded
                && !modDisabled
                && crashes == 0
                && targetErrors == 0
                && (!request.FailOnBackgroundErrors || bgErrors == 0);

            var outcome = isSuccess ? SmokeOutcome.Completed : SmokeOutcome.CrashedOrFailed;
            var summary = BuildSummaryMessage(isSuccess, mode, modId, milestoneReady, modLoaded, modDisabled, crashes, targetErrors, bgErrors, logReport, procResult);
            if (request.KeepOpen && milestoneReady)
            {
                summary += procResult.TimedOut
                    ? $" (keepOpen bounded timeout reached at {timeoutSec}s)"
                    : " (keepOpen ended after manual close)";
            }

            var excerpt = commandOutputSb.Length > 0 ? commandOutputSb.ToString().Trim() : null;

            return new SmokeTestReport(
                IsSuccess: isSuccess,
                Outcome: outcome,
                Mode: mode,
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: dataPath,
                SandboxLogPath: logPath,
                LogsRetained: request.KeepLogs,
                DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                ExitCode: procResult.ExitCode,
                SummaryMessage: summary,
                LogReport: logReport,
                ExecutedCommands: executedCommands.Count > 0 ? executedCommands : null,
                CommandOutputExcerpt: excerpt);
        }
        finally
        {
            CleanupRunArtifacts(mode, runDir, dataPath, clientWorldName, request.KeepLogs);
            new StorageHygieneService(_registry.Paths).PruneIfNeeded(
                protectedPaths: request.KeepLogs ? [runDir] : null);
        }
    }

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
        var serverExe = ResolveExecutablePath(profile.GamePath, "server");
        var clientExe = ResolveExecutablePath(profile.GamePath, "client");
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
        var serverArgs = BuildServerArguments(serverDataPath, serverLogPath, port, modSearchDirs);
        var clientArgs = BuildMultiplayerClientArguments(clientDataPath, clientLogPath, port, modSearchDirs);
        var timeoutSec = Math.Clamp(request.TimeoutSeconds, 15, 600);

        bool serverReadyObserved = false;
        bool clientStarted = false;
        bool clientFinalized = false;
        bool serverPlayerJoined = false;
        bool authRequiredObserved = false;
        bool commandsDispatched = false;
        DateTime? commandsDispatchedUtc = null;
        long serverLogOffset = 0;
        var executedCommands = new List<string>();
        var commandOutputSb = new StringBuilder();
        SmokeProcessResult? clientProcResult = null;

        var serverSpec = new SmokeProcessSpec(
            FileName: serverExe,
            WorkingDirectory: profile.GamePath,
            Arguments: serverArgs,
            LogDirectory: serverLogPath,
            PrimaryLogFileName: "server-main.log",
            TimeoutSeconds: timeoutSec,
            IsHeadlessServer: true,
            GracefulStopOnTimeout: request.KeepOpen);

        var serverMainLogFile = Path.Combine(serverLogPath, "server-main.log");

        var serverProcResult = _processRunner.Run(serverSpec, serverCtx =>
        {
            var combined = (serverCtx.LatestOutputLine ?? "") + "\n" + serverCtx.LogFileSnapshot;
            if (ContainsServerReady(combined) && !clientStarted)
            {
                serverReadyObserved = true;
                clientStarted = true;
                var serverSendStdin = serverCtx.SendStdinLine;
                var remainingSec = Math.Clamp(timeoutSec - (int)sw.Elapsed.TotalSeconds, 15, timeoutSec);
                var clientSpec = new SmokeProcessSpec(
                    FileName: clientExe,
                    WorkingDirectory: profile.GamePath,
                    Arguments: clientArgs,
                    LogDirectory: clientLogPath,
                    PrimaryLogFileName: "client-main.log",
                    TimeoutSeconds: remainingSec,
                    IsHeadlessServer: false,
                    GracefulStopOnTimeout: request.KeepOpen);

                clientProcResult = _processRunner.Run(clientSpec, clientCtx =>
                {
                    var clientCombined = (clientCtx.LatestOutputLine ?? "") + "\n" + clientCtx.LogFileSnapshot;
                    if (ContainsClientAuthRequired(clientCombined))
                    {
                        authRequiredObserved = true;
                        return SmokeSignal.TerminateClientWindow;
                    }

                    if (clientCombined.Contains("Received level finalize", StringComparison.OrdinalIgnoreCase))
                    {
                        clientFinalized = true;
                    }

                    if (!serverPlayerJoined && FileHasPlayerJoin(serverMainLogFile))
                    {
                        serverPlayerJoined = true;
                    }

                    if (clientFinalized && serverPlayerJoined)
                    {
                        if (commands.Count > 0 && !commandsDispatched)
                        {
                            serverLogOffset = GetFileLengthSafe(serverMainLogFile);
                            foreach (var cmd in commands)
                            {
                                serverSendStdin?.Invoke(cmd);
                                executedCommands.Add(cmd);
                            }
                            commandsDispatched = true;
                            commandsDispatchedUtc = DateTime.UtcNow;
                        }
                        else if (commandsDispatched)
                        {
                            AppendBoundedCommandOutput(commandOutputSb, SystemSmokeProcessRunner.ReadIncrementalLogChunkSafe(serverMainLogFile, ref serverLogOffset));
                        }

                        if (ShouldDwellForCommands(commandsDispatched, commandWaitSec, commandsDispatchedUtc, DateTime.UtcNow))
                        {
                            return SmokeSignal.Continue;
                        }

                        return request.KeepOpen ? SmokeSignal.Continue : SmokeSignal.TerminateClientWindow;
                    }

                    return SmokeSignal.Continue;
                });

                if (commandsDispatched)
                {
                    AppendBoundedCommandOutput(commandOutputSb, SystemSmokeProcessRunner.ReadIncrementalLogChunkSafe(serverMainLogFile, ref serverLogOffset));
                }

                return SmokeSignal.SendServerStop;
            }

            return SmokeSignal.Continue;
        });

        sw.Stop();

        var serverLogReport = AnalyzeLogsIfPresent(serverLogPath, modId);
        var clientLogReport = AnalyzeLogsIfPresent(clientLogPath, modId);

        if (authRequiredObserved || clientLogReport?.Milestones.ClientLoginRequired == true)
        {
            return new SmokeTestReport(
                IsSuccess: false,
                Outcome: SmokeOutcome.ClientAuthRequired,
                Mode: "multiplayer",
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: clientDataPath,
                SandboxLogPath: runDir,
                LogsRetained: request.KeepLogs,
                DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                ExitCode: clientProcResult?.ExitCode ?? serverProcResult.ExitCode,
                SummaryMessage: BuildClientAuthRequiredMessage(clientDataPath, "multiplayer"),
                LogReport: serverLogReport,
                ClientLogReport: clientLogReport);
        }

        var serverReady = serverReadyObserved || serverLogReport?.Milestones.ServerRunning == true;
        if (!serverReady)
        {
            var outcome = serverProcResult.TimedOut ? SmokeOutcome.TimedOut : SmokeOutcome.CrashedOrFailed;
            var msg = BuildSummaryMessage(
                isSuccess: false,
                mode: "multiplayer (server)",
                modId: modId,
                milestoneReady: false,
                modLoaded: IsModLoaded(serverLogReport, modId),
                modDisabled: IsModUnexpectedlyDisabled(serverLogReport, "multiplayer", modId, modSide),
                crashes: serverLogReport?.CrashCount ?? 0,
                targetErrors: serverLogReport?.TargetModErrorCount ?? 0,
                bgErrors: serverLogReport?.BackgroundErrorCount ?? 0,
                logReport: serverLogReport,
                procResult: serverProcResult);
            return new SmokeTestReport(false, outcome, "multiplayer", profile.VersionId, modId, modSide, serverDataPath, runDir, request.KeepLogs, Math.Round(sw.Elapsed.TotalSeconds, 2), serverProcResult.ExitCode, msg, serverLogReport, clientLogReport);
        }

        var clientReady = clientFinalized || clientLogReport?.Milestones.ClientLevelFinalized == true;
        var joinObserved = serverPlayerJoined || FileHasPlayerJoin(serverMainLogFile);
        var milestoneReady = serverReady && clientReady && joinObserved;

        if (clientProcResult?.TimedOut == true && !milestoneReady)
        {
            return new SmokeTestReport(
                IsSuccess: false,
                Outcome: SmokeOutcome.TimedOut,
                Mode: "multiplayer",
                TargetVersion: profile.VersionId,
                ModId: modId,
                ModSide: modSide,
                SandboxDataPath: serverDataPath,
                SandboxLogPath: runDir,
                LogsRetained: request.KeepLogs,
                DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                ExitCode: clientProcResult.ExitCode,
                SummaryMessage: $"Vintage Story multiplayer smoke test timed out after {timeoutSec}s (clientFinalized={clientReady}, serverJoined={joinObserved}).",
                LogReport: serverLogReport,
                ClientLogReport: clientLogReport);
        }

        var serverModLoaded = string.Equals(modSide, "Client", StringComparison.OrdinalIgnoreCase) || IsModLoaded(serverLogReport, modId);
        var clientModLoaded = string.Equals(modSide, "Server", StringComparison.OrdinalIgnoreCase) || IsModLoaded(clientLogReport, modId);
        var modLoaded = serverModLoaded && clientModLoaded;
        var modDisabled = IsModUnexpectedlyDisabled(serverLogReport, "multiplayer", modId, modSide)
            || IsModUnexpectedlyDisabled(clientLogReport, "multiplayer", modId, modSide);
        var crashes = (serverLogReport?.CrashCount ?? 0) + (clientLogReport?.CrashCount ?? 0);
        var targetErrors = (serverLogReport?.TargetModErrorCount ?? 0) + (clientLogReport?.TargetModErrorCount ?? 0);
        var bgErrors = (serverLogReport?.BackgroundErrorCount ?? 0) + (clientLogReport?.BackgroundErrorCount ?? 0);

        var isSuccess = milestoneReady
            && modLoaded
            && !modDisabled
            && crashes == 0
            && targetErrors == 0
            && (!request.FailOnBackgroundErrors || bgErrors == 0);

        var summary = BuildSummaryMessage(
            isSuccess,
            "multiplayer",
            modId,
            milestoneReady,
            modLoaded,
            modDisabled,
            crashes,
            targetErrors,
            bgErrors,
            serverLogReport ?? clientLogReport,
            clientProcResult ?? serverProcResult);
        if (request.KeepOpen && milestoneReady)
        {
            var timedOut = clientProcResult?.TimedOut == true || serverProcResult.TimedOut;
            summary += timedOut
                ? $" (keepOpen bounded timeout reached at {timeoutSec}s)"
                : " (keepOpen ended after manual close)";
        }

        var excerpt = commandOutputSb.Length > 0 ? commandOutputSb.ToString().Trim() : null;

        return new SmokeTestReport(
            IsSuccess: isSuccess,
            Outcome: isSuccess ? SmokeOutcome.Completed : SmokeOutcome.CrashedOrFailed,
            Mode: "multiplayer",
            TargetVersion: profile.VersionId,
            ModId: modId,
            ModSide: modSide,
            SandboxDataPath: serverDataPath,
            SandboxLogPath: runDir,
            LogsRetained: request.KeepLogs,
            DurationSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
            ExitCode: clientProcResult?.ExitCode ?? serverProcResult.ExitCode,
            SummaryMessage: summary,
            LogReport: serverLogReport,
            ClientLogReport: clientLogReport,
            ExecutedCommands: executedCommands.Count > 0 ? executedCommands : null,
            CommandOutputExcerpt: excerpt);
    }

    private LogAnalysisReport? AnalyzeLogsIfPresent(string logDir, string? modId) =>
        Directory.Exists(logDir) && Directory.EnumerateFiles(logDir, "*.log", SearchOption.TopDirectoryOnly).Any()
            ? _logAnalyzer.AnalyzeLogs(logDir, targetModId: modId, includeWarnings: true)
            : null;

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

        var forbidden = new List<(string Label, string Path)>
        {
            ("GamePath", profile.GamePath),
            ("GamePath/Data", Path.Combine(profile.GamePath, "Data"))
        };

        if (!string.IsNullOrWhiteSpace(profile.DefaultDataPath))
        {
            forbidden.Add(("DefaultDataPath", profile.DefaultDataPath));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            forbidden.Add(("%APPDATA%/VintagestoryData", Path.Combine(appData, "VintagestoryData")));
        }

        foreach (var mp in profile.ModPaths)
        {
            if (!string.IsNullOrWhiteSpace(mp))
            {
                forbidden.Add(("Registered ModPath", mp));
            }
        }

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

        var rawFolderName = string.IsNullOrWhiteSpace(modId) ? Path.GetFileName(fullModPath) : modId;
        var folderName = ToolkitPaths.SanitizeVersionId(rawFolderName);
        var destDir = Path.Combine(stagedModsDir, folderName);
        Directory.CreateDirectory(destDir);

        CopyIfExists(Path.Combine(fullModPath, "modinfo.json"), Path.Combine(destDir, "modinfo.json"));
        CopyIfExists(Path.Combine(fullModPath, "modicon.png"), Path.Combine(destDir, "modicon.png"));

        var assetsDir = Path.Combine(fullModPath, "assets");
        if (Directory.Exists(assetsDir))
        {
            CopyDirectoryRecursive(assetsDir, Path.Combine(destDir, "assets"));
        }

        var nativeDir = Path.Combine(fullModPath, "native");
        if (Directory.Exists(nativeDir))
        {
            CopyDirectoryRecursive(nativeDir, Path.Combine(destDir, "native"));
        }

        var csprojs = Directory.EnumerateFiles(fullModPath, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        if (csprojs.Count == 0 && Directory.Exists(Path.Combine(fullModPath, "src")))
        {
            csprojs = Directory.EnumerateFiles(Path.Combine(fullModPath, "src"), "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        }

        if (buildCode && csprojs.Count > 0)
        {
            Directory.CreateDirectory(buildOutDir);
            foreach (var csproj in csprojs)
            {
                var err = BuildCsprojToDirectory(csproj, gamePath, buildOutDir);
                if (err is not null)
                {
                    return err;
                }
            }

            foreach (var dll in Directory.EnumerateFiles(buildOutDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(dll);
                if (IsGameProvidedDll(name)) continue;
                File.Copy(dll, Path.Combine(destDir, name), overwrite: true);
                var pdb = Path.ChangeExtension(dll, ".pdb");
                if (File.Exists(pdb))
                {
                    File.Copy(pdb, Path.Combine(destDir, Path.GetFileName(pdb)), overwrite: true);
                }
            }

            var builtNative = Path.Combine(buildOutDir, "native");
            if (Directory.Exists(builtNative))
            {
                CopyDirectoryRecursive(builtNative, Path.Combine(destDir, "native"));
            }

            return null;
        }

        var rootDlls = Directory.EnumerateFiles(fullModPath, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(d => !IsGameProvidedDll(Path.GetFileName(d)))
            .ToList();

        if (rootDlls.Count > 0)
        {
            foreach (var dll in rootDlls)
            {
                File.Copy(dll, Path.Combine(destDir, Path.GetFileName(dll)), overwrite: true);
                var pdb = Path.ChangeExtension(dll, ".pdb");
                if (File.Exists(pdb))
                {
                    File.Copy(pdb, Path.Combine(destDir, Path.GetFileName(pdb)), overwrite: true);
                }
            }

            return null;
        }

        var srcDir = Path.Combine(fullModPath, "src");
        if (Directory.Exists(srcDir))
        {
            CopyDirectoryRecursive(srcDir, Path.Combine(destDir, "src"));
        }

        return null;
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
            {
                var full = Path.GetFullPath(raw.Trim());
                if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(stagedExtraModsDir);
                    File.Copy(full, Path.Combine(stagedExtraModsDir, Path.GetFileName(full)), overwrite: true);
                    usedStagedExtra = true;
                }
                else if (Directory.Exists(full))
                {
                    // If the directory is itself an unpacked mod (contains modinfo.json), stage it under a unique subfolder.
                    // Otherwise treat it as a zero-copy modpack directory containing multiple mods.
                    if (File.Exists(Path.Combine(full, "modinfo.json")))
                    {
                        Directory.CreateDirectory(stagedExtraModsDir);
                        var uniqueName = $"{extraIdx++}_{ToolkitPaths.SanitizeVersionId(Path.GetFileName(full))}";
                        var dest = Path.Combine(stagedExtraModsDir, uniqueName);
                        StageUnpackedExtraMod(full, dest);
                        usedStagedExtra = true;
                    }
                    else
                    {
                        AddDir(full);
                    }
                }
                else
                {
                    throw new InvalidOperationException($"Extra mod path '{full}' does not exist.");
                }
            }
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

    private static bool ContainsServerReady(string text) =>
        text.Contains("Dedicated Server now running", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Singleplayer Server now running", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Threaded Server now running", StringComparison.OrdinalIgnoreCase);

    internal static bool ContainsClientAuthRequired(string text) =>
        text.Contains("Cached session key is invalid, require login", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Server validation response: Bad", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsServerPlayerJoin(string text) =>
        text.Contains("joins.", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("joined the game", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("now playing", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnexpectedSideDisable(string mode, string? declaredModSide, string disabledOnSide)
    {
        if ((mode is "client" or "multiplayer") &&
            string.Equals(declaredModSide, "Client", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(disabledOnSide, "Server", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (mode == "multiplayer" &&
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

        var reasons = new List<string>();
        if (!milestoneReady) reasons.Add($"{mode} did not reach startup readiness");
        if (modDisabled) reasons.Add($"mod '{modId}' was disabled as side-incompatible");
        else if (!modLoaded) reasons.Add($"mod '{modId}' did not appear in loaded mods list");
        if (crashes > 0) reasons.Add($"{crashes} crash(es)");
        if (targetErrors > 0) reasons.Add($"{targetErrors} error(s) attributed to '{modId}'");
        if (bgErrors > 0 && targetErrors == 0 && crashes == 0 && milestoneReady && modLoaded && !modDisabled)
        {
            reasons.Add($"{bgErrors} background error(s) with failOnBackgroundErrors=true");
        }
        if (logReport is null)
        {
            reasons.Add("no log files were produced");
        }

        var processTail = !string.IsNullOrWhiteSpace(procResult.StdErr)
            ? procResult.StdErr.Trim()
            : (!milestoneReady && !string.IsNullOrWhiteSpace(procResult.StdOut) ? procResult.StdOut.Trim() : null);

        var detail = $"Vintage Story {mode} smoke test failed: {string.Join("; ", reasons)}.";
        if (!string.IsNullOrWhiteSpace(processTail))
        {
            var snippet = processTail.Length > 400 ? processTail[^400..] : processTail;
            detail += $" Process output: {snippet.Replace("\r", "").Replace("\n", " | ")}";
        }

        return detail;
    }

    internal static void CleanupRunArtifacts(string mode, string runDir, string dataPath, string clientWorldName, bool keepLogs)
    {
        if (mode == "client")
        {
            // Keep sandbox/client-data/clientsettings.json intact; delete throwaway world save & unpack cache.
            TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs"));
            TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs-wal"));
            TryDeleteFile(Path.Combine(dataPath, "Saves", clientWorldName + ".vcdbs-shm"));
            TryDeleteDirectory(Path.Combine(dataPath, "Cache", "unpack"));
            TryDeleteDirectory(Path.Combine(dataPath, "BackupSaves"));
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

        if (Directory.Exists(current))
        {
            try
            {
                var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                {
                    current = target.FullName;
                }
            }
            catch { }
        }

        while (remaining.Count > 0)
        {
            current = Path.Combine(current, remaining.Pop());
        }

        return Path.GetFullPath(current);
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

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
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

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
