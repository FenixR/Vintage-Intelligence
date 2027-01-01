using System.Diagnostics;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Smoke;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.DebugBridge;

public sealed class DebugBridgeSessionService
{
    private readonly InstallRegistryService _registry;
    private readonly LogAnalyzerService _logAnalyzer;
    private readonly StorageHygieneService _hygiene;
    private readonly IDebugBridgeHttpClient _httpClient;
    private readonly IDebugProcessLauncher _launcher;
    private readonly ToolkitPaths _paths;
    private readonly ClientProfileQueue _clientQueue;

    public DebugBridgeSessionService(
        InstallRegistryService registry,
        LogAnalyzerService logAnalyzer,
        StorageHygieneService hygiene,
        IDebugBridgeHttpClient httpClient,
        IDebugProcessLauncher launcher,
        ToolkitPaths paths)
    {
        _registry = registry;
        _logAnalyzer = logAnalyzer;
        _hygiene = hygiene;
        _httpClient = httpClient;
        _launcher = launcher;
        _paths = paths;
        _clientQueue = new ClientProfileQueue(paths.SandboxClientLocksDirectory);
    }

    private sealed record StartContext(
        string Mode,
        VsInstallProfile Profile,
        string? ModId,
        string? ModSide,
        string? FullModPath,
        bool IsZip,
        string SessionId,
        string RunDir,
        string ServerDataPath,
        string ClientDataPath,
        string ServerLogPath,
        string ClientLogPath,
        string DataPath,
        string LogPath,
        string WorldName,
        bool KeepWorld);

    public async Task<DebugSessionActionResult> StartSessionAsync(
        DebugSessionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        var (ctx, errResult) = ValidateAndPrepareStart(request);
        if (errResult is not null || ctx is null)
        {
            return errResult!;
        }

        var bridgeDir = EnsureBridgeModBuilt(ctx.Profile, out var bridgeError);
        if (bridgeError is not null || bridgeDir is null)
        {
            return new DebugSessionActionResult(false, "start", null, bridgeError ?? "Failed to build debug bridge mod.");
        }

        var stageErr = PrepareSessionDirectoriesAndStage(ctx, request);
        if (stageErr is not null)
        {
            return new DebugSessionActionResult(false, "start", null, stageErr);
        }

        var modSearchDirs = SandboxSmokeRunnerService.BuildModSearchPaths(
            ctx.Profile,
            request.IncludeInstalledModpack,
            request.ExtraModPaths,
            Path.Combine(ctx.RunDir, "staged-extra-mods"),
            Path.Combine(ctx.RunDir, "staged-mods"));
        modSearchDirs.Add(bridgeDir);

        return await LaunchAndRegisterSessionAsync(ctx, request, modSearchDirs, cancellationToken).ConfigureAwait(false);
    }

    private (StartContext? Context, DebugSessionActionResult? Error) ValidateAndPrepareStart(DebugSessionStartRequest request)
    {
        var mode = (request.Mode ?? "server").Trim().ToLowerInvariant();
        if (mode is not ("server" or "client" or "multiplayer"))
        {
            return (null, new DebugSessionActionResult(false, "start", null, $"Unsupported mode '{request.Mode}'. Use 'server', 'client', or 'multiplayer'."));
        }

        VsInstallProfile profile;
        try { profile = _registry.ResolveInstall(request.Version); }
        catch (Exception ex) { return (null, new DebugSessionActionResult(false, "start", null, ex.Message)); }

        var (modId, modSide, fullModPath, isZip, modErr) = ResolveStartMod(request.ModPath, mode);
        if (modErr is not null)
        {
            return (null, new DebugSessionActionResult(false, "start", null, modErr));
        }

        var sessionId = $"dbg_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        var (worldName, keepWorld, serverDataPath) = ResolveWorldTarget(request.WorldName, sessionId, mode, Path.Combine(_paths.SandboxRunsDirectory, sessionId));
        var runDir = Path.Combine(_paths.SandboxRunsDirectory, sessionId);
        var clientDataPath = _paths.SandboxClientDataDirectory;
        var serverLogPath = Path.Combine(runDir, mode == "multiplayer" ? "server-logs" : "logs");
        var clientLogPath = Path.Combine(runDir, "client-logs");
        var dataPath = mode == "client" ? clientDataPath : serverDataPath;
        var logPath = mode == "client" ? clientLogPath : serverLogPath;

        var pathErr = ValidateSessionSandboxPaths(mode, dataPath, logPath, clientDataPath, clientLogPath, profile);
        if (pathErr is not null)
        {
            return (null, new DebugSessionActionResult(false, "start", null, pathErr));
        }

        return (new StartContext(mode, profile, modId, modSide, fullModPath, isZip, sessionId, runDir, serverDataPath, clientDataPath, serverLogPath, clientLogPath, dataPath, logPath, worldName, keepWorld), null);
    }

    private (string WorldName, bool KeepWorld, string ServerDataPath) ResolveWorldTarget(string? rawWorldName, string sessionId, string mode, string runDir)
    {
        var keepWorld = !string.IsNullOrWhiteSpace(rawWorldName);
        var worldName = keepWorld
            ? ToolkitPaths.SanitizeVersionId(rawWorldName!)
            : $"vsmoddbg_{sessionId}";
        var serverDataPath = keepWorld
            ? Path.Combine(_paths.SandboxWorldsDirectory, worldName)
            : Path.Combine(runDir, mode == "multiplayer" ? "server-data" : "data");
        return (worldName, keepWorld, serverDataPath);
    }

    private static (string? ModId, string? ModSide, string? FullPath, bool IsZip, string? Error) ResolveStartMod(string? rawModPath, string mode)
    {
        if (string.IsNullOrWhiteSpace(rawModPath))
        {
            return (null, null, null, false, null);
        }

        var fullModPath = Path.GetFullPath(rawModPath);
        var isZip = File.Exists(fullModPath) && fullModPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!isZip && !Directory.Exists(fullModPath))
        {
            return (null, null, null, false, $"Mod path '{fullModPath}' does not exist.");
        }

        var identity = SandboxSmokeRunnerService.ReadModIdentity(fullModPath, isZip);
        if (identity.Error is not null)
        {
            return (null, null, null, false, identity.Error);
        }

        if (mode == "server" && string.Equals(identity.Side, "Client", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, null, false, $"BR-08: Mod '{identity.ModId}' declares side 'Client' and cannot start in headless 'server' mode. Use mode='client' or mode='multiplayer'.");
        }

        return (identity.ModId, identity.Side, fullModPath, isZip, null);
    }

    private string? ValidateSessionSandboxPaths(
        string mode,
        string dataPath,
        string logPath,
        string clientDataPath,
        string clientLogPath,
        VsInstallProfile profile)
    {
        var smokeValidator = new SandboxSmokeRunnerService(_registry, _logAnalyzer, new SystemSmokeProcessRunner());
        try
        {
            smokeValidator.ValidateIsolatedSandboxPaths(dataPath, logPath, profile);
            if (mode == "multiplayer")
            {
                smokeValidator.ValidateIsolatedSandboxPaths(clientDataPath, clientLogPath, profile);
            }
        }
        catch (Exception ex)
        {
            return ex.Message;
        }

        return mode is "client" or "multiplayer" && !SandboxSmokeRunnerService.HasClientSessionFile(clientDataPath)
            ? SandboxSmokeRunnerService.BuildClientAuthRequiredMessage(clientDataPath, mode)
            : null;
    }

    private static string? PrepareSessionDirectoriesAndStage(StartContext ctx, DebugSessionStartRequest request)
    {
        Directory.CreateDirectory(ctx.RunDir);
        Directory.CreateDirectory(ctx.LogPath);
        if (ctx.Mode == "multiplayer")
        {
            Directory.CreateDirectory(ctx.ClientLogPath);
        }
        if (ctx.KeepWorld && ctx.Mode != "client")
        {
            Directory.CreateDirectory(ctx.ServerDataPath);
        }

        if (ctx.FullModPath is null) return null;

        var stageErr = SandboxSmokeRunnerService.StageTargetMod(
            ctx.FullModPath,
            ctx.IsZip,
            ctx.ModId,
            ctx.Profile.GamePath,
            request.BuildCode,
            Path.Combine(ctx.RunDir, "staged-mods"),
            Path.Combine(ctx.RunDir, "build-out"));
        if (stageErr is not null)
        {
            SandboxSmokeRunnerService.CleanupRunArtifacts(ctx.Mode, ctx.RunDir, ctx.DataPath, ctx.WorldName, request.KeepLogs, ctx.KeepWorld);
        }
        return stageErr;
    }

    private async Task<DebugSessionActionResult> LaunchAndRegisterSessionAsync(
        StartContext ctx,
        DebugSessionStartRequest request,
        List<string> modSearchDirs,
        CancellationToken cancellationToken)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var maxLifetimeSec = Math.Clamp(request.MaxLifetimeSeconds, 30, 1800);
        var timeoutSec = Math.Clamp(request.TimeoutSeconds, 15, 600);
        var clientWorldName = ctx.WorldName;
        int? serverPort = ctx.Mode is "server" or "multiplayer" ? SandboxSmokeRunnerService.AllocateEphemeralLoopbackPort() : null;
        int? clientPort = ctx.Mode is "client" or "multiplayer" ? SandboxSmokeRunnerService.AllocateEphemeralLoopbackPort() : null;

        var pids = new LaunchedPids();
        ClientQueueLease? clientLease = null;
        try
        {
            if (ctx.Mode is "client" or "multiplayer")
            {
                clientLease = await _clientQueue.AcquireAsync(
                    "debug-session",
                    ctx.Mode,
                    ctx.SessionId,
                    ctx.ModId,
                    TimeSpan.FromSeconds(maxLifetimeSec + 60),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await LaunchSessionProcessesAsync(
                ctx, modSearchDirs, token, maxLifetimeSec, timeoutSec, clientWorldName, serverPort, clientPort, pids, cancellationToken)
                .ConfigureAwait(false);

            var autoOpNote = await TryAutoOpIfEnabledAsync(ctx, request, serverPort, clientPort, token, cancellationToken).ConfigureAwait(false);

            var createdUtc = DateTime.UtcNow;
            var descriptor = new DebugSessionDescriptor(
                ctx.SessionId, pids.MainPid, pids.CompanionPid, ctx.Mode, ctx.Profile.VersionId, ctx.ModId, ctx.ModSide,
                serverPort, clientPort, token, ctx.RunDir, ctx.DataPath, ctx.LogPath,
                ctx.Mode == "multiplayer" ? ctx.ClientLogPath : null,
                ctx.Mode == "client" ? clientWorldName : null,
                createdUtc, createdUtc.AddSeconds(maxLifetimeSec), request.KeepLogs, ctx.KeepWorld);

            SaveDescriptor(descriptor);
            clientLease?.TransferOwnership(pids.MainPid, pids.CompanionPid, descriptor.ExpiresAtUtc);
            var safeSummary = $"Started {ctx.Mode} debug session '{ctx.SessionId}' on {ctx.Profile.VersionId}" +
                              (ctx.ModId is not null ? $" (mod '{ctx.ModId}')" : "") +
                              (ctx.KeepWorld ? $" (world '{ctx.WorldName}', persistent)" : "") +
                              $". Expires {descriptor.ExpiresAtUtc:HH:mm:ss} UTC.{autoOpNote}{clientLease?.FormatWaitNote() ?? ""}";
            return new DebugSessionActionResult(true, "start", ctx.SessionId, safeSummary, SanitizeDescriptorForOutput(descriptor));
        }
        catch (Exception ex)
        {
            clientLease?.Dispose();
            return HandleStartFailure(ctx, request.KeepLogs, clientWorldName, pids.MainPid, pids.CompanionPid, ex);
        }
    }

    private sealed class LaunchedPids
    {
        public int MainPid;
        public int? CompanionPid;
    }

    private async Task LaunchSessionProcessesAsync(
        StartContext ctx,
        List<string> modSearchDirs,
        string token,
        int maxLifetimeSec,
        int timeoutSec,
        string clientWorldName,
        int? serverPort,
        int? clientPort,
        LaunchedPids pids,
        CancellationToken cancellationToken)
    {
        if (ctx.Mode == "server")
        {
            pids.MainPid = LaunchBridgeSide("server", ctx.Profile.GamePath, ctx.ServerDataPath, ctx.ServerLogPath, clientWorldName,
                SandboxSmokeRunnerService.AllocateEphemeralLoopbackPort(), modSearchDirs, serverPort, null, token, maxLifetimeSec);
            await EnsureBridgeReadyAsync(serverPort!.Value, token, pids.MainPid, ctx.ServerLogPath, false, timeoutSec, "Server", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (ctx.Mode == "client")
        {
            pids.MainPid = LaunchBridgeSide("client", ctx.Profile.GamePath, ctx.ClientDataPath, ctx.ClientLogPath, clientWorldName,
                null, modSearchDirs, null, clientPort, token, maxLifetimeSec);
            await EnsureBridgeReadyAsync(clientPort!.Value, token, pids.MainPid, ctx.ClientLogPath, true, timeoutSec, "Client", cancellationToken).ConfigureAwait(false);
            return;
        }

        var mpGamePort = SandboxSmokeRunnerService.AllocateEphemeralLoopbackPort();
        pids.MainPid = LaunchBridgeSide("server", ctx.Profile.GamePath, ctx.ServerDataPath, ctx.ServerLogPath, clientWorldName,
            mpGamePort, modSearchDirs, serverPort, null, token, maxLifetimeSec);
        await EnsureBridgeReadyAsync(serverPort!.Value, token, pids.MainPid, ctx.ServerLogPath, false, timeoutSec, "Server", cancellationToken).ConfigureAwait(false);

        pids.CompanionPid = LaunchBridgeSide("multiplayer-client", ctx.Profile.GamePath, ctx.ClientDataPath, ctx.ClientLogPath, clientWorldName,
            mpGamePort, modSearchDirs, null, clientPort, token, maxLifetimeSec);
        await EnsureBridgeReadyAsync(clientPort!.Value, token, pids.CompanionPid.Value, ctx.ClientLogPath, true, timeoutSec, "Client", cancellationToken).ConfigureAwait(false);
    }

    private int LaunchBridgeSide(
        string launchKind,
        string gamePath,
        string dataPath,
        string logPath,
        string clientWorldName,
        int? gamePort,
        List<string> modSearchDirs,
        int? serverBridgePort,
        int? clientBridgePort,
        string token,
        int maxLifetimeSec)
    {
        var isServer = launchKind == "server";
        var exe = SandboxSmokeRunnerService.ResolveExecutablePath(gamePath, isServer ? "server" : "client");
        var args = launchKind switch
        {
            "server" => SandboxSmokeRunnerService.BuildServerArguments(dataPath, logPath, gamePort!.Value, modSearchDirs),
            "multiplayer-client" => SandboxSmokeRunnerService.BuildMultiplayerClientArguments(dataPath, logPath, gamePort!.Value, modSearchDirs),
            _ => SandboxSmokeRunnerService.BuildProcessArguments("client", dataPath, logPath, clientWorldName, modSearchDirs)
        };
        return _launcher.StartDetached(CreateProcessInfo(exe, gamePath, args, isServer ? "server" : "client", serverBridgePort, clientBridgePort, token, maxLifetimeSec));
    }

    private async Task EnsureBridgeReadyAsync(
        int port,
        string token,
        int pid,
        string logDir,
        bool checkClientAuth,
        int timeoutSec,
        string label,
        CancellationToken cancellationToken)
    {
        if (!await WaitForBridgeReadyAsync(port, token, pid, logDir, checkClientAuth, timeoutSec, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"{label} debug bridge failed to become ready within timeout.");
        }
    }

    private DebugSessionActionResult HandleStartFailure(
        StartContext ctx,
        bool keepLogs,
        string clientWorldName,
        int mainPid,
        int? companionPid,
        Exception ex)
    {
        if (companionPid.HasValue)
        {
            _launcher.TryCloseAndKill(companionPid.Value, isClientWindow: true, gracefulWaitMs: 2_000);
        }
        if (mainPid > 0)
        {
            _launcher.TryCloseAndKill(mainPid, isClientWindow: ctx.Mode == "client", gracefulWaitMs: 2_000);
        }

        var logReport = AnalyzeLogsSafe(ctx.LogPath, ctx.ModId);
        var clientReport = ctx.Mode == "multiplayer" ? AnalyzeLogsSafe(ctx.ClientLogPath, ctx.ModId) : null;
        SandboxSmokeRunnerService.CleanupRunArtifacts(ctx.Mode, ctx.RunDir, ctx.DataPath, clientWorldName, keepLogs, ctx.KeepWorld);
        return new DebugSessionActionResult(false, "start", ctx.SessionId, $"Debug session failed to start: {ex.Message}", null, logReport, clientReport);
    }

    public async Task<DebugSessionActionResult> GetStatusAsync(string sessionId, string side = "auto", CancellationToken cancellationToken = default)
    {
        var (desc, err) = LoadLiveDescriptor(sessionId);
        if (desc is null)
        {
            return new DebugSessionActionResult(false, "status", sessionId, err!);
        }

        var port = ResolveTargetPort(desc, "status", side, out var resolvedSide, out var portErr);
        if (port is null)
        {
            return new DebugSessionActionResult(false, "status", sessionId, portErr!);
        }

        var resp = await _httpClient.SendAsync(port.Value, desc.Token, "GET", "/health", null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        return ToActionResult("status", sessionId, resolvedSide, resp);
    }

    public Task<DebugSessionActionResult> ExecuteCommandAsync(string sessionId, string command, string side = "auto", int waitMs = 0, CancellationToken cancellationToken = default) =>
        DispatchBridgePostAsync(sessionId, "exec", "/exec", side, new JObject { ["command"] = command, ["waitMs"] = waitMs }, cancellationToken);

    public Task<DebugSessionActionResult> InspectAsync(string sessionId, string target, JObject? payload = null, string side = "auto", CancellationToken cancellationToken = default) =>
        DispatchTargetPostAsync(sessionId, "inspect", "/inspect", "target", target, payload, side, cancellationToken);

    public async Task<DebugSessionActionResult> AuditCloneParityAsync(
        string modDomain,
        string? sessionId = null,
        string? modPath = null,
        string? version = null,
        string? extraModPathsCsv = null,
        string? cloneMapPath = null,
        string? autoPattern = null,
        string? outputDir = null,
        int timeoutSeconds = 180,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modDomain))
            return new DebugSessionActionResult(false, "audit_clone_parity", sessionId ?? "", "'modDomain' is required.");

        var effectivePattern = string.IsNullOrWhiteSpace(autoPattern)
            ? CloneParityPairMatcher.DefaultAutoPattern
            : autoPattern.Trim();
        if (!CloneParityPairMatcher.IsValidAutoPattern(effectivePattern, out var rxError))
            return new DebugSessionActionResult(false, "audit_clone_parity", sessionId ?? "", $"Invalid autoPattern regex: {rxError}");

        IReadOnlyList<CloneMapEntry> cloneMap;
        try
        {
            cloneMap = CloneParityPairMatcher.LoadCloneMap(cloneMapPath);
        }
        catch (Exception ex)
        {
            return new DebugSessionActionResult(false, "audit_clone_parity", sessionId ?? "", ex.Message);
        }

        var startedTemp = false;
        var activeSid = sessionId?.Trim() ?? "";
        try
        {
            if (string.IsNullOrEmpty(activeSid))
            {
                var extraMods = string.IsNullOrWhiteSpace(extraModPathsCsv)
                    ? null
                    : extraModPathsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var startRes = await StartSessionAsync(
                    new DebugSessionStartRequest(modPath, version, "client", false, extraMods, true, false, Math.Clamp(timeoutSeconds, 30, 600), 600, false, null),
                    cancellationToken).ConfigureAwait(false);
                if (!startRes.IsSuccess || string.IsNullOrWhiteSpace(startRes.SessionId))
                    return new DebugSessionActionResult(false, "audit_clone_parity", "", $"Failed to start temporary client session: {startRes.Summary}");
                activeSid = startRes.SessionId;
                startedTemp = true;
            }

            var body = new JObject
            {
                ["modDomain"] = modDomain.Trim(),
                ["autoPattern"] = effectivePattern,
                ["timeoutMs"] = 60_000
            };
            if (cloneMap.Count > 0)
            {
                body["cloneMap"] = JArray.FromObject(cloneMap);
            }

            var auditRes = await DispatchBridgePostAsync(
                activeSid, "audit_clone_parity", "/audit_clone_parity", "client", body, cancellationToken,
                actionHint: "audit_clone_parity", httpTimeout: TimeSpan.FromSeconds(75)).ConfigureAwait(false);
            if (!auditRes.IsSuccess || auditRes.Data is not JObject dataObj)
                return auditRes;

            var report = CloneParityPairMatcher.ParseBridgeReport(modDomain.Trim(), dataObj);
            var reportPath = CloneParityReportFormatter.ResolveReportPath(outputDir, report.ModDomain, report.VsVersion, DateTime.UtcNow);
            await File.WriteAllTextAsync(reportPath, CloneParityReportFormatter.FormatMarkdown(report), new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

            var payload = new JObject
            {
                ["reportPath"] = reportPath,
                ["vsVersion"] = report.VsVersion,
                ["pairsAudited"] = report.PairsAudited,
                ["countsBySeverity"] = JObject.FromObject(report.CountsBySeverity),
                ["countsByCategory"] = JObject.FromObject(report.CountsByCategory),
                ["issueCount"] = report.Issues.Count
            };

            return new DebugSessionActionResult(
                true,
                "audit_clone_parity",
                activeSid,
                $"Audited {report.PairsAudited} clone pair(s) on {report.VsVersion}: {report.CountsBySeverity["ERROR"]} error(s), {report.CountsBySeverity["WARN"]} warning(s), {report.CountsBySeverity["INFO"]} info. Report: {reportPath}",
                payload);
        }
        finally
        {
            if (startedTemp && !string.IsNullOrEmpty(activeSid))
            {
                try { await StopSessionAsync(activeSid, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
    }

    public Task<DebugSessionActionResult> ProbeTooltipAsync(string sessionId, JObject? payload = null, string side = "auto", CancellationToken cancellationToken = default) =>
        DispatchBridgePostAsync(sessionId, "probe_tooltip", "/probe_tooltip", side, payload ?? new JObject(), cancellationToken);

    public Task<DebugSessionActionResult> InteractAsync(string sessionId, string kind, JObject? payload = null, string side = "auto", CancellationToken cancellationToken = default) =>
        DispatchTargetPostAsync(sessionId, "interact", "/interact", "kind", kind, payload, side, cancellationToken);

    private Task<DebugSessionActionResult> DispatchTargetPostAsync(
        string sessionId,
        string action,
        string route,
        string fieldName,
        string target,
        JObject? payload,
        string side,
        CancellationToken cancellationToken)
    {
        var body = payload is null ? new JObject() : (JObject)payload.DeepClone();
        body[fieldName] = target;
        var actionHint = $"{action}:{target.Trim().ToLowerInvariant()}";
        return DispatchBridgePostAsync(sessionId, action, route, side, body, cancellationToken, actionHint);
    }

    private async Task<string> TryAutoOpIfEnabledAsync(
        StartContext ctx,
        DebugSessionStartRequest request,
        int? serverPort,
        int? clientPort,
        string token,
        CancellationToken cancellationToken)
    {
        if (ctx.Mode != "multiplayer" || !request.AutoOpClient || !serverPort.HasValue || !clientPort.HasValue)
        {
            return "";
        }

        try
        {
            var playerName = await QueryClientPlayerNameAsync(clientPort.Value, token, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(playerName))
            {
                return " Auto-op skipped (client playerName unavailable).";
            }

            var opResp = await _httpClient.SendAsync(
                serverPort.Value, token, "POST", "/exec",
                new JObject { ["command"] = $"/op {playerName}", ["waitMs"] = 100 },
                TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return opResp.Ok
                ? $" Auto-opped '{playerName}'."
                : $" Auto-op failed for '{playerName}': {opResp.Error}";
        }
        catch (Exception ex)
        {
            return $" Auto-op skipped ({ex.Message}).";
        }
    }

    private async Task<string?> QueryClientPlayerNameAsync(int clientPort, string token, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var inspect = await _httpClient.SendAsync(
                clientPort, token, "POST", "/inspect",
                new JObject { ["target"] = "player" },
                TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            var playerName = inspect.Ok ? inspect.Data?.Value<string>("playerName") : null;
            if (!string.IsNullOrWhiteSpace(playerName)) return playerName;
            if (attempt < 4) await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    public Task<DebugSessionActionResult> WaitTicksAsync(string sessionId, int ticks = 10, string side = "auto", CancellationToken cancellationToken = default, int? timeoutMs = null)
    {
        var clampedTicks = Math.Clamp(ticks, 1, 200);
        var effectiveTimeoutMs = DebugBridgeModTemplate.ComputeWaitTicksTimeoutMs(clampedTicks, timeoutMs);
        var body = new JObject
        {
            ["ticks"] = clampedTicks,
            ["timeoutMs"] = effectiveTimeoutMs
        };
        return DispatchBridgePostAsync(
            sessionId, "wait_ticks", "/wait_ticks", side, body, cancellationToken,
            httpTimeout: TimeSpan.FromMilliseconds(effectiveTimeoutMs + 5_000));
    }

    public async Task<DebugSessionActionResult> CaptureScreenshotAsync(
        string sessionId,
        string? outputPath = null,
        JObject? options = null,
        CancellationToken cancellationToken = default)
    {
        var (desc, err) = LoadLiveDescriptor(sessionId);
        if (desc is null)
        {
            return new DebugSessionActionResult(false, "screenshot", sessionId, err!);
        }

        if (string.Equals(desc.Mode, "server", StringComparison.OrdinalIgnoreCase) || !desc.ClientPort.HasValue)
        {
            return new DebugSessionActionResult(
                false,
                "screenshot",
                sessionId,
                "screenshot requires a client bridge (mode='client' or 'multiplayer').");
        }

        VsInstallProfile? profile = null;
        try
        {
            profile = _registry.ResolveInstall(desc.TargetVersion);
        }
        catch
        {
            // Fall back to OS-level protected-path checks when install profile is no longer registered.
        }

        string targetPath;
        try
        {
            targetPath = ResolveAndValidateScreenshotPath(sessionId, outputPath, profile);
        }
        catch (Exception ex)
        {
            return new DebugSessionActionResult(false, "screenshot", sessionId, ex.Message);
        }

        if (!TryPrepareScreenshotCrop(sessionId, options, out var cropWidth, out var cropHeight, out var ffmpegPath, out var cropError))
            return cropError!;

        var body = options is null ? new JObject() : (JObject)options.DeepClone();
        body["outputPath"] = targetPath;

        var resp = await _httpClient.SendAsync(desc.ClientPort.Value, desc.Token, "POST", "/screenshot", body, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        var result = ToActionResult("screenshot", sessionId, "client", resp);
        if (!result.IsSuccess || ffmpegPath is null)
            return result;

        return await CropScreenshotWithFfmpegAsync(sessionId, result, targetPath, ffmpegPath, cropWidth!.Value, cropHeight!.Value, RunFfmpegAsync, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryPrepareScreenshotCrop(
        string sessionId,
        JObject? options,
        out int? width,
        out int? height,
        out string? ffmpegPath,
        out DebugSessionActionResult? failure)
    {
        (width, height) = ParseRequestedOutputSize(options);
        ffmpegPath = null;
        failure = null;
        if (!width.HasValue)
            return true;

        ffmpegPath = ResolveFfmpegPath();
        if (ffmpegPath is not null)
            return true;

        failure = new DebugSessionActionResult(
            false,
            "screenshot",
            sessionId,
            "outputWidth/outputHeight cropping requires ffmpeg on PATH (or VSMOD_FFMPEG_PATH). Install it with 'winget install --id Gyan.FFmpeg -e' or rerun scripts/setup.ps1 -InstallFfmpeg.");
        return false;
    }

    internal static (int? Width, int? Height) ParseRequestedOutputSize(JObject? options)
    {
        var reqW = options?.Value<int?>("outputWidth");
        var reqH = options?.Value<int?>("outputHeight");
        if (!reqW.HasValue && !reqH.HasValue)
            return (null, null);

        var w = Math.Clamp(reqW ?? reqH!.Value, 64, 2160);
        var h = Math.Clamp(reqH ?? reqW!.Value, 64, 2160);
        return (w, h);
    }

    internal static string BuildScreenshotCropArguments(string inputPath, string outputPath, int width, int height)
    {
        var filter = $"scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height}";
        return $"-y -i \"{inputPath}\" -vf \"{filter}\" -frames:v 1 \"{outputPath}\"";
    }

    internal static async Task<DebugSessionActionResult> CropScreenshotWithFfmpegAsync(
        string sessionId,
        DebugSessionActionResult captureResult,
        string targetPath,
        string ffmpegPath,
        int width,
        int height,
        Func<string, string, CancellationToken, Task<string?>> runner,
        CancellationToken cancellationToken)
    {
        var tempPath = $"{targetPath}.tmp_{Guid.NewGuid():N}.png";
        try
        {
            var err = await runner(ffmpegPath, BuildScreenshotCropArguments(targetPath, tempPath, width, height), cancellationToken).ConfigureAwait(false);
            if (err is not null || !File.Exists(tempPath))
                return new DebugSessionActionResult(false, "screenshot", sessionId, $"ffmpeg crop/scale failed: {err ?? "no output file produced"}");

            File.Move(tempPath, targetPath, overwrite: true);
            var bytes = new FileInfo(targetPath).Length;
            var data = captureResult.Data is JObject obj ? (JObject)obj.DeepClone() : new JObject();
            data["path"] = targetPath;
            data["width"] = width;
            data["height"] = height;
            data["bytes"] = bytes;
            data["cropped"] = true;
            return new DebugSessionActionResult(true, "screenshot", sessionId, $"Captured and center-cropped screenshot to '{targetPath}' ({width}x{height}, {bytes} bytes).", data);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public async Task<DebugSessionActionResult> RecordVideoAsync(
        string sessionId,
        string? outputPath = null,
        JObject? options = null,
        CancellationToken cancellationToken = default)
    {
        var (desc, err) = LoadLiveDescriptor(sessionId);
        if (desc is null)
            return new DebugSessionActionResult(false, "record", sessionId, err!);

        if (!TryValidateVideoRequest(desc, sessionId, outputPath, out var ffmpegPath, out var targetPath, out var failResult))
            return failResult!;

        double durationSeconds = Math.Clamp(options?.Value<double?>("durationSeconds") ?? 10.0, 0.5, 60.0);
        bool keepFrames = options?.Value<bool?>("keepFrames") ?? false;
        int maxWidth = Math.Clamp(options?.Value<int?>("width") ?? 1280, 160, 3840);
        var framesDir = CreateTempFramesDirectory(targetPath);

        try
        {
            var body = options is null ? new JObject() : (JObject)options.DeepClone();
            body["framesDir"] = framesDir;
            body["durationSeconds"] = durationSeconds;
            var resp = await _httpClient.SendAsync(desc.ClientPort!.Value, desc.Token, "POST", "/record", body, TimeSpan.FromSeconds(durationSeconds + 30.0), cancellationToken).ConfigureAwait(false);
            var captureResult = ToActionResult("record", sessionId, "client", resp);
            return captureResult.IsSuccess && captureResult.Data is JObject captureData
                ? await EncodeCapturedFramesAsync(sessionId, captureData, framesDir, targetPath, ffmpegPath, maxWidth, keepFrames, cancellationToken).ConfigureAwait(false)
                : captureResult;
        }
        finally
        {
            TryDeleteDirectory(framesDir, keepFrames);
        }
    }

    private bool TryValidateVideoRequest(
        DebugSessionDescriptor desc,
        string sessionId,
        string? outputPath,
        out string ffmpegPath,
        out string targetPath,
        out DebugSessionActionResult? failure)
    {
        ffmpegPath = "";
        targetPath = "";
        if (string.Equals(desc.Mode, "server", StringComparison.OrdinalIgnoreCase) || !desc.ClientPort.HasValue)
        {
            failure = new DebugSessionActionResult(false, "record", sessionId, "record requires a client bridge (mode='client' or 'multiplayer').");
            return false;
        }

        var resolvedFfmpeg = ResolveFfmpegPath();
        if (resolvedFfmpeg is null)
        {
            failure = new DebugSessionActionResult(false, "record", sessionId, "ffmpeg was not found on PATH (or VSMOD_FFMPEG_PATH). Install it with 'winget install --id Gyan.FFmpeg -e' or rerun scripts/setup.ps1 -InstallFfmpeg.");
            return false;
        }

        VsInstallProfile? profile = null;
        try { profile = _registry.ResolveInstall(desc.TargetVersion); }
        catch { /* Fall back to OS-level protected-path checks. */ }

        try
        {
            targetPath = ResolveAndValidateVideoPath(sessionId, outputPath, profile);
            ffmpegPath = resolvedFfmpeg;
            failure = null;
            return true;
        }
        catch (Exception ex)
        {
            failure = new DebugSessionActionResult(false, "record", sessionId, ex.Message);
            return false;
        }
    }

    private static string CreateTempFramesDirectory(string targetPath)
    {
        var targetDir = Path.GetDirectoryName(targetPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(targetDir);
        var framesDir = Path.Combine(targetDir, $".vsmod_frames_{Guid.NewGuid():N}");
        Directory.CreateDirectory(framesDir);
        return framesDir;
    }

    private static void TryDeleteDirectory(string path, bool keep)
    {
        if (keep || !Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static async Task<DebugSessionActionResult> EncodeCapturedFramesAsync(
        string sessionId,
        JObject captureData,
        string framesDir,
        string targetPath,
        string ffmpegPath,
        int maxWidth,
        bool keepFrames,
        CancellationToken cancellationToken)
    {
        int frameCount = captureData.Value<int?>("frameCount") ?? 0;
        if (frameCount <= 0)
            return new DebugSessionActionResult(false, "record", sessionId, "No frames were captured during recording.");

        double actualFps = Math.Max(0.5, captureData.Value<double?>("actualFps") ?? 5.0);
        var encodeError = await RunFfmpegAsync(ffmpegPath, BuildFfmpegArguments(framesDir, actualFps, targetPath, maxWidth), cancellationToken).ConfigureAwait(false);
        if (encodeError is not null)
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            return new DebugSessionActionResult(false, "record", sessionId, $"ffmpeg encoding failed: {encodeError}");
        }

        var bytes = new FileInfo(targetPath).Length;
        var data = (JObject)captureData.DeepClone();
        data["path"] = targetPath;
        data["bytes"] = bytes;
        data["ffmpegPath"] = ffmpegPath;
        if (!keepFrames) data.Remove("framesDir");
        return new DebugSessionActionResult(true, "record", sessionId, $"Recorded {frameCount} frames to '{targetPath}' ({bytes} bytes).", data);
    }

    internal static string? ResolveFfmpegPath(string? overridePath = null, string? pathEnvOverride = null)
    {
        var candidate = overridePath ?? Environment.GetEnvironmentVariable("VSMOD_FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(candidate))
            return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;

        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var exeNames = OperatingSystem.IsWindows() ? new[] { "ffmpeg.exe", "ffmpeg.cmd", "ffmpeg" } : new[] { "ffmpeg" };
        return FindExecutableOnPath(pathEnv, exeNames);
    }

    private static string? FindExecutableOnPath(string pathEnv, string[] exeNames)
    {
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var found = exeNames.Select(exe => Path.Combine(dir, exe)).FirstOrDefault(File.Exists);
            if (found is not null) return found;
        }
        return null;
    }

    internal static string BuildFfmpegArguments(string framesDir, double fps, string outputPath, int maxWidth = 1280)
    {
        var inputPattern = Path.Combine(framesDir, "frame_%05d.png");
        var fpsStr = fps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        var scaleFilter = $"scale=trunc(min({maxWidth}\\,iw)/2)*2:trunc(ow/a/2)*2";
        return outputPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            ? $"-y -framerate {fpsStr} -i \"{inputPattern}\" -vf \"{scaleFilter}\" -c:v libvpx-vp9 -pix_fmt yuv420p \"{outputPath}\""
            : $"-y -framerate {fpsStr} -i \"{inputPattern}\" -vf \"{scaleFilter}\" -c:v libx264 -pix_fmt yuv420p -movflags +faststart \"{outputPath}\"";
    }

    private static async Task<string?> RunFfmpegAsync(string ffmpegPath, string arguments, CancellationToken cancellationToken)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        if (!proc.Start())
            return "Failed to start ffmpeg process.";

        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        return proc.ExitCode == 0 ? null : $"exit code {proc.ExitCode}: {stderr.Trim()}";
    }

    internal static string ResolveAndValidateScreenshotPath(string sessionId, string? outputPath, VsInstallProfile? profile) =>
        ResolveAndValidateMediaPath(sessionId, outputPath, profile, "vs-screenshots", "Screenshot", ".png");

    internal static string ResolveAndValidateVideoPath(string sessionId, string? outputPath, VsInstallProfile? profile) =>
        ResolveAndValidateMediaPath(sessionId, outputPath, profile, "vs-videos", "Video", ".mp4", ".webm");

    private static string ResolveAndValidateMediaPath(
        string sessionId,
        string? outputPath,
        VsInstallProfile? profile,
        string defaultFolder,
        string label,
        params string[] allowedExtensions)
    {
        var defaultExt = allowedExtensions[0];
        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(
                Directory.GetCurrentDirectory(),
                "temp",
                defaultFolder,
                $"{ToolkitPaths.SanitizeVersionId(sessionId)}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{defaultExt}")
            : Path.GetFullPath(outputPath.Trim());

        if (!allowedExtensions.Any(ext => target.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
        {
            var extList = string.Join(" or ", allowedExtensions.Select(e => $"'{e}'"));
            throw new InvalidOperationException($"{label} outputPath '{target}' must end with {extList}.");
        }

        var targetDir = Path.GetDirectoryName(target) ?? target;
        var normDir = NormalizeDir(targetDir);
        ValidateScreenshotTargetNotProtected(target, normDir, profile);
        return target;
    }

    private static void ValidateScreenshotTargetNotProtected(string target, string normDir, VsInstallProfile? profile)
    {
        var driveRoot = Path.GetPathRoot(normDir);
        if (string.Equals(normDir, driveRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to write screenshot directly to drive root '{target}'.");

        var exactForbiddenParents = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        foreach (var f in exactForbiddenParents)
        {
            if (!string.IsNullOrWhiteSpace(f) && string.Equals(normDir, NormalizeDir(f), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to write screenshot directly into protected directory '{f}'.");
        }

        ValidateScreenshotNotInVsRoots(target, normDir, profile);
    }

    private static void ValidateScreenshotNotInVsRoots(string target, string normDir, VsInstallProfile? profile)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var forbiddenRoots = new[]
        {
            profile?.GamePath,
            string.IsNullOrEmpty(profile?.GamePath) ? null : Path.Combine(profile.GamePath, "Data"),
            profile?.DefaultDataPath,
            string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "VintagestoryData")
        };
        foreach (var root in forbiddenRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) && normDir.StartsWith(NormalizeDir(root), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to write screenshot '{target}' inside protected Vintage Story directory '{root}'.");
        }
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    public DebugSessionActionResult GetLogs(string sessionId)
    {
        var (desc, err) = LoadLiveDescriptor(sessionId);
        if (desc is null)
        {
            return new DebugSessionActionResult(false, "logs", sessionId, err!);
        }

        var logReport = AnalyzeLogsSafe(desc.LogPath, desc.ModId);
        var clientReport = desc.ClientLogPath is not null ? AnalyzeLogsSafe(desc.ClientLogPath, desc.ModId) : null;
        return new DebugSessionActionResult(true, "logs", sessionId, $"Collected live logs for session '{sessionId}'.", null, logReport, clientReport);
    }

    public async Task<DebugSessionActionResult> StopSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var desc = LoadDescriptorRaw(sessionId);
        if (desc is null)
        {
            return new DebugSessionActionResult(false, "stop", sessionId, $"Debug session '{sessionId}' not found.");
        }

        await TrySendGracefulShutdownAsync(desc, cancellationToken).ConfigureAwait(false);
        TerminateSessionProcesses(desc);

        var logReport = AnalyzeLogsSafe(desc.LogPath, desc.ModId);
        var clientReport = desc.ClientLogPath is not null ? AnalyzeLogsSafe(desc.ClientLogPath, desc.ModId) : null;

        SandboxSmokeRunnerService.CleanupRunArtifacts(desc.Mode, desc.RunDir, desc.DataPath, desc.ClientWorldName ?? "", desc.KeepLogs, desc.KeepWorld);
        DeleteDescriptor(sessionId);
        _clientQueue.ReleaseBySessionId(sessionId);
        _hygiene.PruneIfNeeded();

        return new DebugSessionActionResult(true, "stop", sessionId, $"Stopped debug session '{sessionId}' and cleaned up artifacts.", null, logReport, clientReport);
    }

    private async Task TrySendGracefulShutdownAsync(DebugSessionDescriptor desc, CancellationToken cancellationToken)
    {
        var shutdownPort = desc.ServerPort ?? desc.ClientPort;
        if (!shutdownPort.HasValue || !_launcher.IsProcessAlive(desc.Pid)) return;
        try
        {
            await _httpClient.SendAsync(shutdownPort.Value, desc.Token, "POST", "/shutdown", new JObject(), TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Fall through to process termination.
        }
    }

    private void TerminateSessionProcesses(DebugSessionDescriptor desc)
    {
        if (desc.CompanionPid.HasValue)
            _launcher.TryCloseAndKill(desc.CompanionPid.Value, isClientWindow: true, gracefulWaitMs: 5_000);
        if (desc.Pid > 0)
            _launcher.TryCloseAndKill(desc.Pid, isClientWindow: desc.Mode == "client", gracefulWaitMs: desc.KeepWorld ? 15_000 : 5_000);
    }

    private static readonly HashSet<string> ClientPreferredActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "probe_tooltip", "inspect:player", "inspect:inventory",
        "interact:held_interact", "interact:set_active_slot", "interact:look_at",
        "interact:list_guis", "interact:close_guis", "interact:read_gui",
        "interact:click_button", "interact:confirm_character", "interact:open_gui",
        "interact:trigger_hotkey",
        "interact:set_camera_mode",
        "interact:set_window_size",
        "audit_clone_parity"
    };

    internal static int? ResolveTargetPort(DebugSessionDescriptor desc, string actionHint, string side, out string resolvedSide, out string? error)
    {
        if (string.Equals(desc.Mode, "client", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(actionHint, "interact:set_block", StringComparison.OrdinalIgnoreCase))
        {
            resolvedSide = "client";
            error = "Interaction 'set_block' only mutates the client cache in mode='client' and will not persist. Use mode='multiplayer' or 'server', or run exec '/setblock'.";
            return null;
        }

        var reqSide = (side ?? "auto").Trim().ToLowerInvariant();
        if (reqSide is "server" or "client")
        {
            return ResolveExplicitSide(desc, actionHint, reqSide, out resolvedSide, out error);
        }

        if (reqSide != "auto")
        {
            resolvedSide = "";
            error = $"Invalid side '{side}'. Use 'auto', 'server', or 'client'.";
            return null;
        }

        return ResolveAutoSide(desc, actionHint, out resolvedSide, out error);
    }

    private static int? ResolveExplicitSide(DebugSessionDescriptor desc, string actionHint, string reqSide, out string resolvedSide, out string? error)
    {
        resolvedSide = reqSide;
        if (reqSide == "server" &&
            actionHint.StartsWith("interact:", StringComparison.OrdinalIgnoreCase) &&
            ClientPreferredActions.Contains(actionHint))
        {
            var kind = actionHint["interact:".Length..];
            error = $"Interaction '{kind}' is client-only and cannot run on side='server'. Use side='auto' or side='client'.";
            return null;
        }

        var port = reqSide == "server" ? desc.ServerPort : desc.ClientPort;
        error = port.HasValue ? null : $"Session '{desc.SessionId}' has no {reqSide} bridge.";
        return port;
    }

    private static int? ResolveAutoSide(DebugSessionDescriptor desc, string actionHint, out string resolvedSide, out string? error)
    {
        error = null;
        if (desc.ClientPort.HasValue != desc.ServerPort.HasValue)
        {
            resolvedSide = desc.ClientPort.HasValue ? "client" : "server";
            return desc.ClientPort ?? desc.ServerPort;
        }

        bool preferClient = ClientPreferredActions.Contains(actionHint);
        resolvedSide = preferClient ? "client" : "server";
        return preferClient ? desc.ClientPort : desc.ServerPort;
    }

    private async Task<DebugSessionActionResult> DispatchBridgePostAsync(
        string sessionId,
        string action,
        string route,
        string side,
        JObject body,
        CancellationToken cancellationToken,
        string? actionHint = null,
        TimeSpan? httpTimeout = null)
    {
        var (desc, err) = LoadLiveDescriptor(sessionId);
        if (desc is null)
        {
            return new DebugSessionActionResult(false, action, sessionId, err!);
        }

        var port = ResolveTargetPort(desc, actionHint ?? action, side, out var resolvedSide, out var portErr);
        if (port is null)
        {
            return new DebugSessionActionResult(false, action, sessionId, portErr!);
        }

        var resp = await _httpClient.SendAsync(port.Value, desc.Token, "POST", route, body, httpTimeout ?? TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return ToActionResult(action, sessionId, resolvedSide, resp);
    }

    private static DebugSessionActionResult ToActionResult(string action, string sessionId, string side, DebugBridgeResponse resp)
    {
        if (resp.Ok)
        {
            return new DebugSessionActionResult(true, action, sessionId, $"{action} succeeded on {resp.Side ?? side}.", resp.Data);
        }

        var detail = string.IsNullOrWhiteSpace(resp.ExceptionType)
            ? resp.Error ?? "Unknown bridge error."
            : $"{resp.ExceptionType}: {resp.Error}";
        JObject? errData = null;
        if (!string.IsNullOrWhiteSpace(resp.StackTrace))
        {
            errData = new JObject
            {
                ["exceptionType"] = resp.ExceptionType,
                ["error"] = resp.Error,
                ["stackTrace"] = resp.StackTrace
            };
        }
        return new DebugSessionActionResult(false, action, sessionId, detail, errData);
    }

    private async Task<bool> WaitForBridgeReadyAsync(
        int port,
        string token,
        int pid,
        string logDir,
        bool checkClientAuth,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var previousForeground = checkClientAuth ? WindowsClientSilencer.CaptureForegroundWindow() : IntPtr.Zero;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (!_launcher.IsProcessAlive(pid))
            {
                throw new InvalidOperationException(FormatEarlyExitMessage(pid, logDir));
            }

            if (checkClientAuth)
                SuppressAndCheckClientAuth(pid, previousForeground, logDir);

            var resp = await _httpClient.SendAsync(port, token, "GET", "/health", null, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (resp.Ok && resp.Data?.Value<bool>("ready") == true)
            {
                if (checkClientAuth)
                {
                    WindowsClientSilencer.SuppressWindowAndAudio(pid, previousForeground);
                }
                return true;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private static void SuppressAndCheckClientAuth(int pid, IntPtr previousForeground, string logDir)
    {
        WindowsClientSilencer.SuppressWindowAndAudio(pid, previousForeground);
        if (LogDirContainsClientAuthRequired(logDir))
            throw new InvalidOperationException("Client sandbox session expired or requires sign-in.");
    }

    private string FormatEarlyExitMessage(int pid, string logDir)
    {
        var baseMsg = $"Vintage Story process (PID {pid}) exited before debug bridge became ready.";
        var detail = ExtractFirstLogError(logDir);
        return detail is null ? baseMsg : $"{baseMsg} First error: {detail}";
    }

    private string? ExtractFirstLogError(string logDir)
    {
        try
        {
            return FormatFirstLogError(_logAnalyzer.AnalyzeLogsIfPresent(logDir, null));
        }
        catch
        {
            return null;
        }
    }

    internal static string? FormatFirstLogError(LogAnalysisReport? report)
    {
        var first = report?.Findings.FirstOrDefault(f => f.Severity == Logging.LogFindingSeverity.Fatal)
                    ?? report?.Findings.FirstOrDefault(f => f.Severity == Logging.LogFindingSeverity.Error);
        if (first is null) return null;

        var msg = first.Message.Length > 600 ? first.Message[..597] + "..." : first.Message;
        var frame = ExtractFirstStackFrame(first.Message);
        if (frame is not null && !msg.Contains(frame, StringComparison.Ordinal))
        {
            msg = $"{msg} | {frame}";
        }
        return $"[{first.LogFile}:{first.Line}] {msg}";
    }

    private static string? ExtractFirstStackFrame(string message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var idx = message.IndexOf(" at ", StringComparison.Ordinal);
        if (idx < 0)
        {
            idx = message.IndexOf("\nat ", StringComparison.Ordinal);
            if (idx >= 0) idx++;
        }
        if (idx < 0) return null;

        var tail = message[(idx + (message[idx] == ' ' ? 1 : 0))..];
        var end = tail.IndexOfAny(['\r', '\n']);
        var line = (end >= 0 ? tail[..end] : tail).Trim();
        return line.Length > 200 ? line[..197] + "..." : line;
    }

    private static bool LogDirContainsClientAuthRequired(string logDir)
    {
        var mainLog = Path.Combine(logDir, "client-main.log");
        if (!File.Exists(mainLog))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(mainLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            return SandboxSmokeRunnerService.ContainsClientAuthRequired(sr.ReadToEnd());
        }
        catch
        {
            return false;
        }
    }

    private string? EnsureBridgeModBuilt(VsInstallProfile profile, out string? error)
    {
        error = null;
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var cacheKey = $"{ToolkitPaths.SanitizeVersionId(profile.VersionId)}_{ToolkitPaths.SanitizeVersionId(tfm)}_{DebugBridgeModTemplate.ComputeTemplateHash()}";
        var cacheRoot = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, cacheKey);
        var modOutDir = Path.Combine(cacheRoot, "mods", DebugBridgeModTemplate.ModId);
        var dllPath = Path.Combine(modOutDir, $"{DebugBridgeModTemplate.AssemblyName}.dll");
        var modInfoPath = Path.Combine(modOutDir, "modinfo.json");

        if (File.Exists(dllPath) && File.Exists(modInfoPath))
        {
            return Path.Combine(cacheRoot, "mods");
        }

        using var buildLock = CrossProcessFileLock.Acquire(cacheRoot + ".lock");
        if (File.Exists(dllPath) && File.Exists(modInfoPath))
        {
            return Path.Combine(cacheRoot, "mods");
        }

        var srcDir = Path.Combine(cacheRoot, "src");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(modOutDir);

        var csprojPath = Path.Combine(srcDir, $"{DebugBridgeModTemplate.AssemblyName}.csproj");
        File.WriteAllText(csprojPath, DebugBridgeModTemplate.BuildCsproj(profile));
        File.WriteAllText(Path.Combine(srcDir, "DebugBridgeModSystem.cs"), DebugBridgeModTemplate.BuildSourceCode());
        File.WriteAllText(modInfoPath, DebugBridgeModTemplate.BuildModInfoJson());

        var buildErr = SandboxSmokeRunnerService.BuildCsprojToDirectory(csprojPath, profile.GamePath, modOutDir);
        if (buildErr is not null)
        {
            error = buildErr;
            return null;
        }

        return Path.Combine(cacheRoot, "mods");
    }

    private static ProcessStartInfo CreateProcessInfo(
        string exe,
        string gamePath,
        List<string> args,
        string side,
        int? serverPort,
        int? clientPort,
        string token,
        int maxLifetimeSec)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = gamePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["VSMOD_BRIDGE_SIDE"] = side;
        psi.Environment["VSMOD_BRIDGE_TOKEN"] = token;
        psi.Environment["VSMOD_BRIDGE_MAX_LIFETIME_SEC"] = maxLifetimeSec.ToString();
        if (serverPort.HasValue)
        {
            psi.Environment["VSMOD_BRIDGE_PORT"] = serverPort.Value.ToString();
            psi.Environment["VSMOD_BRIDGE_SERVER_PORT"] = serverPort.Value.ToString();
        }
        if (clientPort.HasValue)
        {
            psi.Environment["VSMOD_BRIDGE_PORT"] = clientPort.Value.ToString();
            psi.Environment["VSMOD_BRIDGE_CLIENT_PORT"] = clientPort.Value.ToString();
        }

        return psi;
    }

    private (DebugSessionDescriptor? Descriptor, string? Error) LoadLiveDescriptor(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return (null, "Missing required 'sessionId'.");
        }

        var desc = LoadDescriptorRaw(sessionId);
        if (desc is null)
        {
            return (null, $"Debug session '{sessionId}' not found.");
        }

        bool mainAlive = _launcher.IsProcessAlive(desc.Pid);
        bool companionAlive = desc.CompanionPid.HasValue && _launcher.IsProcessAlive(desc.CompanionPid.Value);
        if (!mainAlive && !companionAlive)
        {
            DeleteDescriptor(sessionId);
            _clientQueue.ReleaseBySessionId(sessionId);
            SandboxSmokeRunnerService.CleanupRunArtifacts(desc.Mode, desc.RunDir, desc.DataPath, desc.ClientWorldName ?? "", desc.KeepLogs, desc.KeepWorld);
            return (null, $"Debug session '{sessionId}' is no longer running (stale descriptor cleaned up).");
        }

        return (desc, null);
    }

    private string GetDescriptorPath(string sessionId) =>
        Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{ToolkitPaths.SanitizeVersionId(sessionId)}.json");

    private void SaveDescriptor(DebugSessionDescriptor descriptor)
    {
        Directory.CreateDirectory(_paths.SandboxDebugSessionsDirectory);
        var path = GetDescriptorPath(descriptor.SessionId);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(descriptor, Formatting.Indented));
        File.Move(tmp, path, overwrite: true);
    }

    private DebugSessionDescriptor? LoadDescriptorRaw(string sessionId)
    {
        var path = GetDescriptorPath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonConvert.DeserializeObject<DebugSessionDescriptor>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private void DeleteDescriptor(string sessionId)
    {
        var path = GetDescriptorPath(sessionId);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private LogAnalysisReport? AnalyzeLogsSafe(string logDir, string? modId) =>
        _logAnalyzer.AnalyzeLogsIfPresent(logDir, modId);

    private static JObject SanitizeDescriptorForOutput(DebugSessionDescriptor d) => new()
    {
        ["sessionId"] = d.SessionId,
        ["mode"] = d.Mode,
        ["targetVersion"] = d.TargetVersion,
        ["modId"] = d.ModId,
        ["modSide"] = d.ModSide,
        ["pid"] = d.Pid,
        ["companionPid"] = d.CompanionPid,
        ["serverPort"] = d.ServerPort,
        ["clientPort"] = d.ClientPort,
        ["createdUtc"] = d.CreatedUtc.ToString("O"),
        ["expiresAtUtc"] = d.ExpiresAtUtc.ToString("O"),
        ["keepWorld"] = d.KeepWorld,
        ["worldName"] = d.KeepWorld
            ? (d.ClientWorldName ?? Path.GetFileName(d.DataPath))
            : null
    };
}
