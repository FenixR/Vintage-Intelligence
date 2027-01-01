using System.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.DebugBridge;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Smoke;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class DebugBridgeTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ToolkitPaths _paths;
    private readonly InstallRegistryService _registry;
    private readonly LogAnalyzerService _logAnalyzer;
    private readonly StorageHygieneService _hygiene;
    private readonly string _fakeGameDir;

    public DebugBridgeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"vsmod_dbg_test_{Guid.NewGuid():N}");
        _paths = new ToolkitPaths(Path.Combine(_tempRoot, "home"));
        _registry = new InstallRegistryService(_paths);
        _logAnalyzer = new LogAnalyzerService();
        _hygiene = new StorageHygieneService(_paths);

        _fakeGameDir = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(Path.Combine(_fakeGameDir, "Lib"));
        File.WriteAllText(Path.Combine(_fakeGameDir, "VintagestoryAPI.dll"), "fake");
        File.WriteAllText(Path.Combine(_fakeGameDir, "VintagestoryServer.exe"), "fake");
        File.WriteAllText(Path.Combine(_fakeGameDir, "Vintagestory.exe"), "fake");
        File.WriteAllText(Path.Combine(_fakeGameDir, "Lib", "Newtonsoft.Json.dll"), "fake");

        _registry.RegisterInstall(_fakeGameDir, alias: "test123", setAsDefault: true);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private sealed class FakeBridgeHttpClient : IDebugBridgeHttpClient
    {
        public List<(int Port, string Method, string Path, JObject? Body)> Calls { get; } = [];
        public Func<int, string, string, JObject?, DebugBridgeResponse>? Handler { get; set; }

        public Task<DebugBridgeResponse> SendAsync(
            int port,
            string token,
            string method,
            string path,
            JObject? body,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((port, method, path, body));
            var resp = Handler?.Invoke(port, method, path, body)
                ?? new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null);
            return Task.FromResult(resp);
        }
    }

    private sealed class FakeProcessLauncher : IDebugProcessLauncher
    {
        private int _nextPid = 1000;
        public HashSet<int> AlivePids { get; } = [];
        public List<(int Pid, bool IsClient)> Stopped { get; } = [];
        public List<ProcessStartInfo> Started { get; } = [];

        public int StartDetached(ProcessStartInfo psi)
        {
            Started.Add(psi);
            var pid = _nextPid++;
            AlivePids.Add(pid);
            return pid;
        }

        public bool IsProcessAlive(int pid) => AlivePids.Contains(pid);

        public bool TryCloseAndKill(int pid, bool isClientWindow, int gracefulWaitMs)
        {
            Stopped.Add((pid, isClientWindow));
            AlivePids.Remove(pid);
            return true;
        }
    }

    private string PreSeedBridgeCache(VsInstallProfile profile)
    {
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var cacheKey = $"{ToolkitPaths.SanitizeVersionId(profile.VersionId)}_{ToolkitPaths.SanitizeVersionId(tfm)}_{DebugBridgeModTemplate.ComputeTemplateHash()}";
        var modOutDir = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, cacheKey, "mods", DebugBridgeModTemplate.ModId);
        Directory.CreateDirectory(modOutDir);
        File.WriteAllText(Path.Combine(modOutDir, $"{DebugBridgeModTemplate.AssemblyName}.dll"), "dll");
        File.WriteAllText(Path.Combine(modOutDir, "modinfo.json"), DebugBridgeModTemplate.BuildModInfoJson());
        return modOutDir;
    }

    [Fact]
    public void DebugBridgeModTemplate_GeneratesValidModInfoAndTfmCsproj()
    {
        var profileNet8 = new VsInstallProfile("v121", _fakeGameDir, "net8.0", "1.21.6", Alias: "v121");
        var profileNet10 = new VsInstallProfile("pre123", _fakeGameDir, "net10.0", "1.23.0", Alias: "pre123");

        var csproj8 = DebugBridgeModTemplate.BuildCsproj(profileNet8);
        var csproj10 = DebugBridgeModTemplate.BuildCsproj(profileNet10);
        Assert.Contains("<TargetFramework>net8.0</TargetFramework>", csproj8);
        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", csproj10);
        Assert.Contains("Newtonsoft.Json", csproj10);
        Assert.Contains("<Private>false</Private>", csproj10);

        var modInfo = JObject.Parse(DebugBridgeModTemplate.BuildModInfoJson());
        Assert.Equal("vsmodtoolkitbridge", modInfo.Value<string>("modid"));
        Assert.Equal("Universal", modInfo.Value<string>("side"));

        var h1 = DebugBridgeModTemplate.ComputeTemplateHash();
        var h2 = DebugBridgeModTemplate.ComputeTemplateHash();
        Assert.Equal(12, h1.Length);
        Assert.Equal(h1, h2);
    }

    [Fact]
    public async Task StartSession_EnforcesBR08_AndClientSessionPreCheck()
    {
        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var clientModDir = Path.Combine(_tempRoot, "clientmod");
        Directory.CreateDirectory(clientModDir);
        File.WriteAllText(Path.Combine(clientModDir, "modinfo.json"), """{"type":"code","modid":"clmod","name":"Client Mod","version":"1.0.0","side":"Client"}""");

        var br08 = await service.StartSessionAsync(new DebugSessionStartRequest(ModPath: clientModDir, Mode: "server"));
        Assert.False(br08.IsSuccess);
        Assert.Contains("BR-08", br08.Summary);
        Assert.Empty(launcher.Started);

        var noAuth = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "client"));
        Assert.False(noAuth.IsSuccess);
        Assert.Contains("no cached Vintage Story login session", noAuth.Summary);
        Assert.Empty(launcher.Started);

        var badMode = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "bogus"));
        Assert.False(badMode.IsSuccess);
        Assert.Contains("Unsupported mode", badMode.Summary);
    }

    [Fact]
    public async Task StartSession_PersistsDescriptor_AndDispatchesAllActionsAcrossInstances()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var s1 = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await s1.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", TimeoutSeconds: 20));
        Assert.True(started.IsSuccess, started.Summary);
        Assert.NotNull(started.SessionId);
        Assert.Single(launcher.Started);

        // Fresh service instance simulates separate `vsmod` CLI invocation sharing persisted descriptor.
        var s2 = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        Assert.True((await s2.GetStatusAsync(started.SessionId!)).IsSuccess);
        Assert.True((await s2.ExecuteCommandAsync(started.SessionId!, "/time set day")).IsSuccess);
        Assert.True((await s2.InspectAsync(started.SessionId!, "world")).IsSuccess);
        Assert.True((await s2.ProbeTooltipAsync(started.SessionId!, new JObject { ["itemCode"] = "game:torch" })).IsSuccess);
        Assert.True((await s2.InteractAsync(started.SessionId!, "spawn_item", new JObject { ["itemCode"] = "game:torch" })).IsSuccess);
        Assert.True((await s2.WaitTicksAsync(started.SessionId!, 5)).IsSuccess);
        Assert.True(s2.GetLogs(started.SessionId!).IsSuccess);

        var stopped = await s2.StopSessionAsync(started.SessionId!);
        Assert.True(stopped.IsSuccess);
        Assert.Contains(http.Calls, c => c.Path == "/shutdown");
        Assert.Empty(launcher.AlivePids);
        Assert.False(File.Exists(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{started.SessionId}.json")));
    }

    [Fact]
    public void MultiplayerSession_RoutesDefaultAndExplicitSideToCorrectPort()
    {
        var desc = new DebugSessionDescriptor(
            "dbg_mp", 10, 11, "multiplayer", "test123", null, null,
            ServerPort: 50001, ClientPort: 50002, Token: "tok",
            RunDir: _tempRoot, DataPath: _tempRoot, LogPath: _tempRoot,
            ClientLogPath: _tempRoot, ClientWorldName: null,
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), false);

        Assert.Equal(50002, DebugBridgeSessionService.ResolveTargetPort(desc, "probe_tooltip", "auto", out var s1, out _));
        Assert.Equal("client", s1);
        Assert.Equal(50002, DebugBridgeSessionService.ResolveTargetPort(desc, "inspect:player", "auto", out _, out _));
        Assert.Equal(50002, DebugBridgeSessionService.ResolveTargetPort(desc, "interact:held_interact", "auto", out _, out _));
        Assert.Equal(50001, DebugBridgeSessionService.ResolveTargetPort(desc, "inspect:world", "auto", out var s2, out _));
        Assert.Equal("server", s2);
        Assert.Equal(50001, DebugBridgeSessionService.ResolveTargetPort(desc, "probe_tooltip", "server", out _, out _));
        Assert.Equal(50002, DebugBridgeSessionService.ResolveTargetPort(desc, "exec", "client", out _, out _));
        Assert.Null(DebugBridgeSessionService.ResolveTargetPort(desc, "exec", "invalid", out _, out var sideErr));
        Assert.Contains("Invalid side", sideErr);
    }

    [Fact]
    public async Task ProbeTooltip_SurfacesManagedExceptionFromBridge_WithoutCrashingSession()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, path, _) => path == "/probe_tooltip"
                ? new DebugBridgeResponse(false, "server", null, "Object reference not set", "NullReferenceException", "at Foo.Bar()")
                : new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null)
        };
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server"));
        Assert.True(started.IsSuccess);

        var probe = await service.ProbeTooltipAsync(started.SessionId!, new JObject { ["itemCode"] = "mod:broken" });
        Assert.False(probe.IsSuccess);
        Assert.Contains("NullReferenceException", probe.Summary);
        Assert.NotNull(probe.Data);
        Assert.Contains("at Foo.Bar()", probe.Data!.Value<string>("stackTrace"));

        Assert.True((await service.GetStatusAsync(started.SessionId!)).IsSuccess);
        await service.StopSessionAsync(started.SessionId!);
    }

    [Fact]
    public async Task StaleSession_DetectedDeadPid_CleansUpGracefully()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server"));
        Assert.True(started.IsSuccess);

        launcher.AlivePids.Clear();
        var status = await service.GetStatusAsync(started.SessionId!);
        Assert.False(status.IsSuccess);
        Assert.Contains("no longer running", status.Summary);
        Assert.False(File.Exists(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{started.SessionId}.json")));
    }

    [Fact]
    public async Task DebugBridgeTools_ValidatesActionAndInvalidPayloadJson()
    {
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, new FakeBridgeHttpClient(), new FakeProcessLauncher(), _paths);
        var tools = new DebugBridgeTools(service);

        Assert.StartsWith("ERROR:", await tools.DebugSession("invalid_action"));
        Assert.StartsWith("ERROR:", await tools.DebugSession("inspect", sessionId: "dbg_x", payloadJson: "{bad json"));
        Assert.StartsWith("ERROR:", await tools.DebugSession("exec", sessionId: "dbg_x"));
        Assert.StartsWith("ERROR:", await tools.DebugSession("interact", sessionId: "dbg_x"));
    }

    [Fact]
    public void StorageHygiene_ProtectsActiveDebugSession_AndPrunesOldBridgeCache()
    {
        var activeRunDir = Path.Combine(_paths.SandboxRunsDirectory, "dbg_active");
        Directory.CreateDirectory(activeRunDir);
        File.WriteAllBytes(Path.Combine(activeRunDir, "big.bin"), new byte[1024]);

        Directory.CreateDirectory(_paths.SandboxDebugSessionsDirectory);
        var descriptorPath = Path.Combine(_paths.SandboxDebugSessionsDirectory, "dbg_active.json");
        var currentPid = Environment.ProcessId;
        File.WriteAllText(descriptorPath, JsonConvert.SerializeObject(new
        {
            sessionId = "dbg_active",
            pid = currentPid,
            runDir = activeRunDir
        }));

        var oldCacheDir = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, "old_net8.0_abc123");
        Directory.CreateDirectory(oldCacheDir);
        File.WriteAllBytes(Path.Combine(oldCacheDir, "bridge.dll"), new byte[2048]);
        Directory.SetLastWriteTimeUtc(oldCacheDir, DateTime.UtcNow.AddDays(-10));

        var result = _hygiene.PruneIfNeeded(maxBytesOverride: 512);
        Assert.True(Directory.Exists(activeRunDir));
        Assert.True(File.Exists(descriptorPath));
        Assert.False(Directory.Exists(oldCacheDir));
        Assert.Contains(oldCacheDir, result.DeletedPaths);
    }

    [Fact]
    public void LoopbackHttpClient_ParseResponse_HandlesValidEmptyAndNonJson()
    {
        var ok = LoopbackDebugBridgeHttpClient.ParseResponse("""{"ok":true,"side":"server","data":{"ready":true}}""", 200);
        Assert.True(ok.Ok);
        Assert.Equal("server", ok.Side);

        var emptyOk = LoopbackDebugBridgeHttpClient.ParseResponse("", 200);
        Assert.True(emptyOk.Ok);

        var emptyErr = LoopbackDebugBridgeHttpClient.ParseResponse("", 500);
        Assert.False(emptyErr.Ok);
        Assert.Contains("500", emptyErr.Error);

        var nonJson = LoopbackDebugBridgeHttpClient.ParseResponse("plain text", 502);
        Assert.False(nonJson.Ok);
        Assert.Equal("JsonException", nonJson.ExceptionType);
    }

    [Fact]
    public async Task DebugBridgeTools_ExecutesAllActionBranches_AndFormatsOutput()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var tools = new DebugBridgeTools(service);

        var startOut = await tools.DebugSession("start", version: "test123", mode: "server", extraModPathsCsv: "", timeoutSeconds: 20);
        Assert.Contains("# Debug Session (start): OK", startOut);
        var sessionId = Directory.GetFiles(_paths.SandboxDebugSessionsDirectory, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Single();

        Assert.Contains("# Debug Session (status): OK", await tools.DebugSession("status", sessionId: sessionId));
        Assert.Contains("# Debug Session (exec): OK", await tools.DebugSession("exec", sessionId: sessionId, command: "/time set day", payloadJson: """{"waitMs":5}"""));
        Assert.Contains("# Debug Session (exec): OK", await tools.DebugSession("exec", sessionId: sessionId, command: "/stats"));
        Assert.Contains("# Debug Session (inspect): OK", await tools.DebugSession("inspect", sessionId: sessionId, target: "world"));
        Assert.Contains("# Debug Session (probe_tooltip): OK", await tools.DebugSession("probe_tooltip", sessionId: sessionId, payloadJson: """{"itemCode":"game:pickaxe-copper"}"""));
        Assert.Contains("# Debug Session (interact): OK", await tools.DebugSession("interact", sessionId: sessionId, target: "spawn_item", payloadJson: """{"itemCode":"game:pickaxe-copper"}"""));
        Assert.Contains("# Debug Session (wait_ticks): OK", await tools.DebugSession("wait_ticks", sessionId: sessionId, payloadJson: """{"ticks":3}"""));
        Assert.Contains("# Debug Session (logs): OK", await tools.DebugSession("logs", sessionId: sessionId));

        var stopOut = await tools.DebugSession("stop", sessionId: sessionId);
        Assert.Contains("# Debug Session (stop): OK", stopOut);
        Assert.Contains(http.Calls, c => c.Path == "/exec" && c.Body?.Value<int>("waitMs") == 5);
        Assert.Contains(http.Calls, c => c.Path == "/exec" && c.Body?.Value<int>("waitMs") == 0);
        Assert.Contains(http.Calls, c => c.Path == "/wait_ticks" && c.Body?.Value<int>("ticks") == 3);
    }

    [Fact]
    public void SystemDebugProcessLauncher_QuotesArgs_AndChecksPidLiveness()
    {
        var psi = new ProcessStartInfo("C:\\Program Files\\VS\\VintagestoryServer.exe");
        psi.ArgumentList.Add("--dataPath");
        psi.ArgumentList.Add("C:\\My Path\\data\\");
        psi.ArgumentList.Add("a\"b");
        var cmd = SystemDebugProcessLauncher.BuildCommandLine(psi);
        Assert.Contains("\"C:\\Program Files\\VS\\VintagestoryServer.exe\"", cmd);
        Assert.Contains("\"C:\\My Path\\data\\\\\"", cmd);
        Assert.Contains("\"a\\\"b\"", cmd);

        Assert.False(SystemDebugProcessLauncher.IsProcessAliveById(0));
        Assert.False(SystemDebugProcessLauncher.IsProcessAliveById(-5));
        Assert.True(SystemDebugProcessLauncher.IsProcessAliveById(Environment.ProcessId));

        var launcher = new SystemDebugProcessLauncher();
        Assert.True(launcher.TryCloseAndKill(0, false, 0));
        Assert.True(launcher.TryCloseAndKill(999_999_999, false, 0));
    }

    [Fact]
    public void StorageHygiene_IgnoresDeadCorruptAndProtectsCompanionPid()
    {
        var deadRunDir = Path.Combine(_paths.SandboxRunsDirectory, "dbg_dead");
        Directory.CreateDirectory(deadRunDir);
        File.WriteAllBytes(Path.Combine(deadRunDir, "old.bin"), new byte[1024]);
        Directory.SetLastWriteTimeUtc(deadRunDir, DateTime.UtcNow.AddDays(-5));

        var companionRunDir = Path.Combine(_paths.SandboxRunsDirectory, "dbg_comp");
        Directory.CreateDirectory(companionRunDir);
        File.WriteAllBytes(Path.Combine(companionRunDir, "keep.bin"), new byte[1024]);

        Directory.CreateDirectory(_paths.SandboxDebugSessionsDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, "dbg_dead.json"),
            JsonConvert.SerializeObject(new { sessionId = "dbg_dead", pid = 999_999_998, companionPid = 0, runDir = deadRunDir }));
        File.WriteAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, "dbg_comp.json"),
            JsonConvert.SerializeObject(new { sessionId = "dbg_comp", pid = 0, companionPid = Environment.ProcessId, runDir = companionRunDir }));
        File.WriteAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, "dbg_bad.json"), "{not json");

        _hygiene.PruneIfNeeded(maxBytesOverride: 512);
        Assert.False(Directory.Exists(deadRunDir));
        Assert.True(Directory.Exists(companionRunDir));
    }

    [Fact]
    public async Task StartSession_MultiplayerAndFailureRollback_WorkCleanly()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        // Create fake client session marker inside isolated test temp dir only.
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var mp = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20));
        Assert.True(mp.IsSuccess, mp.Summary);
        Assert.Equal(2, launcher.Started.Count);
        Assert.True((await service.GetStatusAsync(mp.SessionId!, "client")).IsSuccess);
        Assert.True((await service.StopSessionAsync(mp.SessionId!)).IsSuccess);
        Assert.Equal(2, launcher.Stopped.Count);

        // Missing version / missing modPath / stop non-existent session
        Assert.False((await service.StartSessionAsync(new DebugSessionStartRequest(Version: "does_not_exist"))).IsSuccess);
        Assert.False((await service.StartSessionAsync(new DebugSessionStartRequest(ModPath: Path.Combine(_tempRoot, "missing")))).IsSuccess);
        Assert.False((await service.StopSessionAsync("dbg_missing")).IsSuccess);
        Assert.False(service.GetLogs("").IsSuccess);

        // Startup rollback when process dies immediately
        var failingLauncher = new FakeProcessLauncher();
        var failHttp = new FakeBridgeHttpClient
        {
            Handler = (_, _, path, _) =>
            {
                if (path == "/health") failingLauncher.AlivePids.Clear();
                return new DebugBridgeResponse(false, "server", null, "down", null, null);
            }
        };
        var failService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, failHttp, failingLauncher, _paths);
        var failedStart = await failService.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(failedStart.IsSuccess);
        Assert.Contains("exited before debug bridge became ready", failedStart.Summary);
        Assert.Single(failingLauncher.Stopped);
    }

    [Fact]
    public async Task CaptureScreenshot_RefusesHeadlessServerSession()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 20));
        Assert.True(started.IsSuccess);
        http.Calls.Clear();

        var shot = await service.CaptureScreenshotAsync(started.SessionId!);
        Assert.False(shot.IsSuccess);
        Assert.Contains("client bridge", shot.Summary);
        Assert.Empty(http.Calls);

        await service.StopSessionAsync(started.SessionId!);
    }

    [Fact]
    public void CaptureScreenshot_RejectsProtectedPathsAndNonPngExtension()
    {
        var profile = _registry.ResolveInstall("test123");

        Assert.Throws<InvalidOperationException>(() =>
            DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(_tempRoot, "shot.jpg"), profile));
        Assert.Throws<InvalidOperationException>(() =>
            DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(_fakeGameDir, "shot.png"), profile));
        Assert.Throws<InvalidOperationException>(() =>
            DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(_fakeGameDir, "Data", "shot.png"), profile));

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            Assert.Throws<InvalidOperationException>(() =>
                DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(appData, "shot.png"), profile));
            Assert.Throws<InvalidOperationException>(() =>
                DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(appData, "VintagestoryData", "shot.png"), profile));
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            Assert.Throws<InvalidOperationException>(() =>
                DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(localAppData, "shot.png"), profile));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Throws<InvalidOperationException>(() =>
                DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(userProfile, "shot.png"), profile));
        }

        var driveRoot = Path.GetPathRoot(Path.GetFullPath(_tempRoot));
        if (!string.IsNullOrWhiteSpace(driveRoot))
        {
            Assert.Throws<InvalidOperationException>(() =>
                DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", Path.Combine(driveRoot, "shot.png"), profile));
        }

        var validCustom = Path.Combine(_tempRoot, "custom", "shot.png");
        Assert.Equal(Path.GetFullPath(validCustom), DebugBridgeSessionService.ResolveAndValidateScreenshotPath("dbg_1", validCustom, profile));
    }

    [Fact]
    public async Task CaptureScreenshot_DefaultsToTempScreenshots_AndRoutesToClientPort()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, path, body) => path == "/screenshot"
                ? new DebugBridgeResponse(true, "client", new JObject
                {
                    ["path"] = body?.Value<string>("outputPath"),
                    ["width"] = 1280,
                    ["height"] = 720,
                    ["bytes"] = 4096
                }, null, null, null)
                : new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null)
        };
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var tools = new DebugBridgeTools(service);

        var mp = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20));
        Assert.True(mp.IsSuccess, mp.Summary);

        var desc = JsonConvert.DeserializeObject<DebugSessionDescriptor>(
            File.ReadAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{mp.SessionId}.json")))!;
        http.Calls.Clear();

        var toolOut = await tools.DebugSession("screenshot", sessionId: mp.SessionId);
        Assert.Contains("# Debug Session (screenshot): OK", toolOut);
        Assert.Contains("1280", toolOut);

        var call = Assert.Single(http.Calls, c => c.Path == "/screenshot");
        Assert.Equal(desc.ClientPort, call.Port);
        var sentPath = call.Body?.Value<string>("outputPath") ?? "";
        Assert.Contains(Path.Combine("temp", "vs-screenshots"), sentPath);
        Assert.EndsWith(".png", sentPath, StringComparison.OrdinalIgnoreCase);

        await service.StopSessionAsync(mp.SessionId!);
    }

    [Fact]
    public async Task DebugBridgeModTemplate_AndSessionEdgeCases_KillBehaviorSurvivors()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        // Non-.zip existing file must be rejected (kills && -> || on isZip check).
        var txtFile = Path.Combine(_tempRoot, "notamod.txt");
        File.WriteAllText(txtFile, "hi");
        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var txtRes = await service.StartSessionAsync(new DebugSessionStartRequest(ModPath: txtFile, Mode: "server"));
        Assert.False(txtRes.IsSuccess);
        Assert.Contains("does not exist", txtRes.Summary);

        // Client mod allowed in client mode (kills BR-08 && -> ||).
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");
        var clientModDir = Path.Combine(_tempRoot, "clmod2");
        Directory.CreateDirectory(clientModDir);
        File.WriteAllText(Path.Combine(clientModDir, "modinfo.json"), """{"type":"code","modid":"clmod2","name":"Client Mod 2","version":"1.0.0","side":"Client"}""");
        var clStart = await service.StartSessionAsync(new DebugSessionStartRequest(ModPath: clientModDir, Mode: "client", Version: "test123", TimeoutSeconds: 20));
        Assert.True(clStart.IsSuccess, clStart.Summary);
        var clDesc = JsonConvert.DeserializeObject<DebugSessionDescriptor>(
            File.ReadAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{clStart.SessionId}.json")))!;
        Assert.Null(clDesc.ClientLogPath);
        Assert.NotNull(clDesc.ClientWorldName);
        Assert.False(Directory.Exists(Path.Combine(clDesc.RunDir, "client-logs") + "_unused"));
        await service.StopSessionAsync(clStart.SessionId!);
        Assert.Contains(launcher.Stopped, s => s.Pid == clDesc.Pid && s.IsClient);

        // Server session descriptor assertions + WaitTicks clamp (0 -> 1) + dead-PID stop skips /shutdown.
        http.Calls.Clear();
        launcher.Stopped.Clear();
        var srvStart = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 20));
        Assert.True(srvStart.IsSuccess, srvStart.Summary);
        var srvDesc = JsonConvert.DeserializeObject<DebugSessionDescriptor>(
            File.ReadAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{srvStart.SessionId}.json")))!;
        Assert.Null(srvDesc.ClientLogPath);
        Assert.Null(srvDesc.ClientWorldName);
        Assert.EndsWith(Path.DirectorySeparatorChar + "data", srvDesc.DataPath);
        Assert.EndsWith(Path.DirectorySeparatorChar + "logs", srvDesc.LogPath);
        Assert.False(Directory.Exists(Path.Combine(srvDesc.RunDir, "client-logs")));

        await service.WaitTicksAsync(srvStart.SessionId!, 0);
        Assert.Contains(http.Calls, c => c.Path == "/wait_ticks" && c.Body?.Value<int>("ticks") == 1);

        http.Calls.Clear();
        launcher.AlivePids.Clear();
        var stoppedDead = await service.StopSessionAsync(srvStart.SessionId!);
        Assert.True(stoppedDead.IsSuccess);
        Assert.DoesNotContain(http.Calls, c => c.Path == "/shutdown");
        Assert.Contains(launcher.Stopped, s => s.Pid == srvDesc.Pid && !s.IsClient);

        // Multiplayer descriptor assertions + CaptureScreenshot refuses client mode with missing ClientPort.
        var mpStart = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20));
        Assert.True(mpStart.IsSuccess, mpStart.Summary);
        var mpDesc = JsonConvert.DeserializeObject<DebugSessionDescriptor>(
            File.ReadAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{mpStart.SessionId}.json")))!;
        Assert.NotNull(mpDesc.ClientLogPath);
        Assert.Null(mpDesc.ClientWorldName);
        Assert.EndsWith("server-data", mpDesc.DataPath);
        Assert.EndsWith("server-logs", mpDesc.LogPath);
        Assert.True(Directory.Exists(mpDesc.ClientLogPath!));

        var noClientPortDesc = mpDesc with { Mode = "client", ClientPort = null };
        File.WriteAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{mpStart.SessionId}.json"), JsonConvert.SerializeObject(noClientPortDesc));
        var noPortShot = await service.CaptureScreenshotAsync(mpStart.SessionId!);
        Assert.False(noPortShot.IsSuccess);
        Assert.Contains("client bridge", noPortShot.Summary);
        await service.StopSessionAsync(mpStart.SessionId!);

        // Client auth-expired detection during WaitForBridgeReadyAsync.
        var authLauncher = new FakeProcessLauncher();
        var authHttp = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) =>
            {
                foreach (var runDir in Directory.EnumerateDirectories(_paths.SandboxRunsDirectory))
                {
                    var clLog = Path.Combine(runDir, "client-logs");
                    Directory.CreateDirectory(clLog);
                    File.WriteAllText(Path.Combine(clLog, "client-main.log"), "Server validation response: Bad\n");
                }
                return new DebugBridgeResponse(false, "client", null, "waiting", null, null);
            }
        };
        var authService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, authHttp, authLauncher, _paths);
        var authFail = await authService.StartSessionAsync(new DebugSessionStartRequest(Mode: "client", Version: "test123", TimeoutSeconds: 15));
        Assert.False(authFail.IsSuccess);
        Assert.Contains("expired or requires sign-in", authFail.Summary);
        Assert.Contains(authLauncher.Stopped, s => s.IsClient);

        // StartDetached throwing immediately must NOT try to kill PID 0/1.
        var throwLauncher = new ThrowingLauncher();
        var throwService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, throwLauncher, _paths);
        var throwRes = await throwService.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(throwRes.IsSuccess);
        Assert.Empty(throwLauncher.Stopped);
    }

    private sealed class ThrowingLauncher : IDebugProcessLauncher
    {
        public List<int> Stopped { get; } = [];
        public int StartDetached(ProcessStartInfo psi) => throw new InvalidOperationException("spawn boom");
        public bool IsProcessAlive(int pid) => false;
        public bool TryCloseAndKill(int pid, bool isClientWindow, int gracefulWaitMs)
        {
            Stopped.Add(pid);
            return true;
        }
    }

    [Fact]
    public async Task StartAndStop_KillRemainingFourBehavioralSurvivors()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        // Line 449: multiplayer stop must close companion PID with isClientWindow: true.
        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var mp = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20));
        Assert.True(mp.IsSuccess, mp.Summary);
        var mpDesc = JsonConvert.DeserializeObject<DebugSessionDescriptor>(
            File.ReadAllText(Path.Combine(_paths.SandboxDebugSessionsDirectory, $"{mp.SessionId}.json")))!;
        launcher.Stopped.Clear();
        await service.StopSessionAsync(mp.SessionId!);
        Assert.Contains(launcher.Stopped, s => s.Pid == mpDesc.CompanionPid!.Value && s.IsClient);

        // Line 257: multiplayer rollback populates ClientLogReport when client-logs contains a log file.
        var mpFailLauncher = new FakeProcessLauncher();
        var mpFailHttp = new FakeBridgeHttpClient
        {
            Handler = (_, _, path, _) =>
            {
                if (path == "/health" && mpFailLauncher.Started.Count == 2)
                {
                    foreach (var runDir in Directory.EnumerateDirectories(_paths.SandboxRunsDirectory))
                    {
                        var clLog = Path.Combine(runDir, "client-logs");
                        Directory.CreateDirectory(clLog);
                        File.WriteAllText(Path.Combine(clLog, "client-main.log"), "24.12.2026 00:00:00 [Notification] Client started\n");
                    }
                    mpFailLauncher.AlivePids.Remove(mpFailLauncher.Started.Count - 1 + 1000);
                    return new DebugBridgeResponse(false, "client", null, "exiting", null, null);
                }
                return new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null);
            }
        };
        var mpFailService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, mpFailHttp, mpFailLauncher, _paths);
        var mpFailRes = await mpFailService.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 15, KeepLogs: false));
        Assert.False(mpFailRes.IsSuccess);
        Assert.NotNull(mpFailRes.ClientLogReport);

        // Line 583: WaitForBridgeReadyAsync must require BOTH resp.Ok AND ready == true.
        var notReadyLauncher = new FakeProcessLauncher();
        int healthCalls = 0;
        var notReadyHttp = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) =>
            {
                healthCalls++;
                if (healthCalls == 1)
                {
                    return new DebugBridgeResponse(false, "server", new JObject { ["ready"] = true }, "err", null, null);
                }
                notReadyLauncher.AlivePids.Clear();
                return new DebugBridgeResponse(true, "server", new JObject { ["ready"] = false }, null, null, null);
            }
        };
        var notReadyService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, notReadyHttp, notReadyLauncher, _paths);
        var notReadyRes = await notReadyService.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(notReadyRes.IsSuccess);
        Assert.Contains("exited before debug bridge became ready", notReadyRes.Summary);

        // Line 624: bridge cache hit must require BOTH dllPath AND modInfoPath.
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var cacheKey = $"{ToolkitPaths.SanitizeVersionId(profile.VersionId)}_{ToolkitPaths.SanitizeVersionId(tfm)}_{DebugBridgeModTemplate.ComputeTemplateHash()}";
        var modOutDir = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, cacheKey, "mods", DebugBridgeModTemplate.ModId);
        File.Delete(Path.Combine(modOutDir, "modinfo.json"));
        var cacheMissLauncher = new FakeProcessLauncher();
        var cacheMissService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, cacheMissLauncher, _paths);
        var cacheMissRes = await cacheMissService.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(cacheMissRes.IsSuccess);
        Assert.Empty(cacheMissLauncher.Started);
    }

    [Fact]
    public void DebugBridgeModTemplate_ContainsCrossVersionGrabScreenshotFallback()
    {
        var source = DebugBridgeModTemplate.BuildSourceCode();
        Assert.Contains("case \"/screenshot\":", source);
        Assert.Contains("EnumRenderStage.Done", source);
        Assert.Contains("EnumRenderStage.AfterFinalComposition", source);
        Assert.Contains("hideGui", source);
        Assert.Contains("GetMethod(\"GrabScreenshot\"", source);
        Assert.Contains("Vintagestory.Client.NoObf.ScreenManager", source);
        Assert.Contains("UnregisterRenderer", source);
        Assert.Contains("bitmap.Save(_outputPath)", source);
    }

    [Fact]
    public void ScreenshotCropHelpers_ParseClampAndBuildCenterCropArgs()
    {
        var none = DebugBridgeSessionService.ParseRequestedOutputSize(null);
        Assert.Null(none.Width);
        Assert.Null(none.Height);

        var square = DebugBridgeSessionService.ParseRequestedOutputSize(new JObject { ["outputWidth"] = 480 });
        Assert.Equal((480, 480), square);

        var clamped = DebugBridgeSessionService.ParseRequestedOutputSize(new JObject { ["outputWidth"] = 10, ["outputHeight"] = 9999 });
        Assert.Equal((64, 2160), clamped);

        var args = DebugBridgeSessionService.BuildScreenshotCropArguments("in.png", "out.png", 480, 480);
        Assert.Contains("scale=480:480:force_original_aspect_ratio=increase,crop=480:480", args);
        Assert.Contains("\"in.png\"", args);
        Assert.Contains("\"out.png\"", args);
    }

    [Fact]
    public async Task CaptureScreenshot_MissingFfmpegFailsFastWhenOutputSizeRequested()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "client", Version: "test123", TimeoutSeconds: 20));
        Assert.True(started.IsSuccess, started.Summary);

        var oldFfmpeg = Environment.GetEnvironmentVariable("VSMOD_FFMPEG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", Path.Combine(_tempRoot, "missing-ffmpeg.exe"));
            var res = await service.CaptureScreenshotAsync(
                started.SessionId!,
                Path.Combine(_tempRoot, "out.png"),
                new JObject { ["hideGui"] = true, ["outputWidth"] = 480, ["outputHeight"] = 480 });
            Assert.False(res.IsSuccess);
            Assert.Contains("ffmpeg", res.Summary);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", oldFfmpeg);
            await service.StopSessionAsync(started.SessionId!);
        }
    }

    [Fact]
    public async Task CropScreenshotWithFfmpegAsync_CoversSuccessAndFailurePaths()
    {
        var target = Path.Combine(_tempRoot, "shot.png");
        await File.WriteAllBytesAsync(target, [1, 2, 3, 4]);
        var baseOk = new DebugSessionActionResult(true, "screenshot", "dbg_1", "ok", new JObject { ["hideGui"] = true });

        var failErr = await DebugBridgeSessionService.CropScreenshotWithFfmpegAsync(
            "dbg_1", baseOk, target, "ffmpeg", 480, 480,
            (_, _, _) => Task.FromResult<string?>("boom"), CancellationToken.None);
        Assert.False(failErr.IsSuccess);
        Assert.Contains("boom", failErr.Summary);

        var failNoFile = await DebugBridgeSessionService.CropScreenshotWithFfmpegAsync(
            "dbg_1", baseOk, target, "ffmpeg", 480, 480,
            (_, _, _) => Task.FromResult<string?>(null), CancellationToken.None);
        Assert.False(failNoFile.IsSuccess);
        Assert.Contains("no output file produced", failNoFile.Summary);

        var ok = await DebugBridgeSessionService.CropScreenshotWithFfmpegAsync(
            "dbg_1", baseOk, target, "ffmpeg", 480, 480,
            async (_, args, _) =>
            {
                var parts = args.Split('"');
                var outPath = parts[parts.Length - 2];
                await File.WriteAllBytesAsync(outPath, [9, 8, 7, 6, 5, 4]);
                return null;
            },
            CancellationToken.None);
        Assert.True(ok.IsSuccess, ok.Summary);
        Assert.Equal(480, ok.Data?.Value<int>("width"));
        Assert.Equal(480, ok.Data?.Value<int>("height"));
        Assert.True(ok.Data?.Value<bool>("cropped"));
        Assert.Equal(6, new FileInfo(target).Length);
    }

    [Theory]
    [InlineData("interact:list_guis")]
    [InlineData("interact:close_guis")]
    [InlineData("interact:read_gui")]
    [InlineData("interact:click_button")]
    [InlineData("interact:confirm_character")]
    [InlineData("interact:open_gui")]
    [InlineData("interact:trigger_hotkey")]
    [InlineData("interact:set_active_slot")]
    [InlineData("interact:look_at")]
    public void MultiplayerSession_RoutesClientGuiInteractKindsToClientPort(string actionHint)
    {
        var desc = new DebugSessionDescriptor(
            "dbg_mp", 10, 11, "multiplayer", "test123", null, null,
            ServerPort: 50001, ClientPort: 50002, Token: "tok",
            RunDir: _tempRoot, DataPath: _tempRoot, LogPath: _tempRoot,
            ClientLogPath: _tempRoot, ClientWorldName: null,
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), false);

        var port = DebugBridgeSessionService.ResolveTargetPort(desc, actionHint, "auto", out var resolvedSide, out var error);
        Assert.Equal(50002, port);
        Assert.Equal("client", resolvedSide);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("interact:break_block")]
    [InlineData("interact:insert_slot")]
    [InlineData("interact:interact_block")]
    [InlineData("interact:teleport")]
    [InlineData("interact:set_block_entity_attr")]
    [InlineData("inspect:recipes")]
    public void MultiplayerSession_RoutesServerTestPrimitivesToServerPort(string actionHint)
    {
        var desc = new DebugSessionDescriptor(
            "dbg_mp", 10, 11, "multiplayer", "test123", null, null,
            ServerPort: 50001, ClientPort: 50002, Token: "tok",
            RunDir: _tempRoot, DataPath: _tempRoot, LogPath: _tempRoot,
            ClientLogPath: _tempRoot, ClientWorldName: null,
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), false);

        var port = DebugBridgeSessionService.ResolveTargetPort(desc, actionHint, "auto", out var resolvedSide, out var error);
        Assert.Equal(50001, port);
        Assert.Equal("server", resolvedSide);
        Assert.Null(error);
    }

    [Fact]
    public void WindowsClientSilencer_ShouldRestoreForeground_AndGuards()
    {
        Assert.Equal((false, false), WindowsClientSilencer.SuppressWindowAndAudio(0, IntPtr.Zero));
        Assert.Equal((false, false), WindowsClientSilencer.SuppressWindowAndAudio(-1, IntPtr.Zero));

        var hwnd = new IntPtr(0x123456);
        var other = new IntPtr(0x654321);
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(hwnd, other, other));
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(hwnd, hwnd, IntPtr.Zero));
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(hwnd, hwnd, hwnd));
        // Fake non-window handle fails IsWindow check.
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(hwnd, hwnd, other));
    }

    [Fact]
    public void DebugBridgeModTemplate_ContainsClientGuiInteractHandlers()
    {
        var source = DebugBridgeModTemplate.BuildSourceCode();
        Assert.Contains("case \"list_guis\":", source);
        Assert.Contains("case \"close_guis\":", source);
        Assert.Contains("case \"read_gui\":", source);
        Assert.Contains("case \"click_button\":", source);
        Assert.Contains("case \"confirm_character\":", source);
        Assert.Contains("case \"open_gui\":", source);
        Assert.Contains("case \"trigger_hotkey\":", source);
        Assert.Contains("case \"break_block\":", source);
        Assert.Contains("case \"insert_slot\":", source);
        Assert.Contains("case \"set_active_slot\":", source);
        Assert.Contains("case \"interact_block\":", source);
        Assert.Contains("case \"teleport\":", source);
        Assert.Contains("case \"look_at\":", source);
        Assert.Contains("case \"set_block_entity_attr\":", source);
        Assert.Contains("persistedKeys", source);
        Assert.Contains("droppedKeys", source);
        Assert.Contains("CollectKeyPersistence", source);
        Assert.Contains("TreeValueMatches", source);
        Assert.Contains("SetNumericAttribute", source);
        Assert.Contains("existing is IntAttribute", source);
        Assert.Contains("existing is FloatAttribute", source);
        Assert.Contains("Math.PI - Math.Atan2", source);
        Assert.Contains("DisplayText", source);
        Assert.Contains("CollectTexts(interactive)", source);
        Assert.Contains("\"codes\" => InspectCodes(body)", source);
        Assert.Contains("FindSimilarCodes", source);
        Assert.Contains("Did you mean:", source);
        Assert.Contains("\"recipes\" => InspectRecipes(body)", source);
        Assert.Contains("tintColorHex", source);
        Assert.Contains("GetBlockTintHexOnClient", source);
        Assert.Contains("GuiDialogCreateCharacter", source);
        Assert.Contains("OpenDetailPageFor", source);
        Assert.Contains("item-game:", source);
        Assert.Contains("block-game:", source);
        Assert.Contains("MuteClientAudio", source);
        Assert.Contains("RestoreClientAudio", source);
        Assert.Contains("RequireClientApi", source);
        // Task 2: payloadJson validation and safe aliases
        Assert.Contains("Missing 'itemCode' or 'blockCode' in payloadJson", source);
        Assert.Contains("body.Value<string>(\"code\")", source);
        Assert.Contains("body.Value<string>(\"dialog\")", source);
        Assert.Contains("{\\\"x\\\":0,\\\"y\\\":0,\\\"z\\\":0,\\\"attributes\\\":{\\\"key\\\":1}}", source);
        // Task 4: server InjectConsole NullReferenceException guard
        Assert.Contains("catch (NullReferenceException)", source);
        Assert.Contains("console commands have no calling player", source);
        // Task 5: verify both read_gui and click_button enumerate multi-composer dialogs
        Assert.Equal(2, source.Split("foreach (var comp in EnumerateComposers(gui))").Length - 1);
    }

    [Fact]
    public async Task DebugBridgeTools_ProbeTooltipWithoutPayload_FailsFastWithExample()
    {
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, new FakeBridgeHttpClient(), new FakeProcessLauncher(), _paths);
        var tools = new DebugBridgeTools(service);
        var res = await tools.DebugSession("probe_tooltip", sessionId: "dbg_missing");
        Assert.Contains("ERROR:", res);
        Assert.Contains("probe_tooltip requires payloadJson", res);
        Assert.Contains("game:seeds-flax", res);
    }

    [Fact]
    public async Task StartSession_EarlyExit_AppendsFirstLogErrorInline()
    {
        var profile = _registry.ResolveInstall("test123");
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var cacheKey = $"{ToolkitPaths.SanitizeVersionId(profile.VersionId)}_{ToolkitPaths.SanitizeVersionId(tfm)}_{DebugBridgeModTemplate.ComputeTemplateHash()}";
        var modOutDir = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, cacheKey, "mods", DebugBridgeModTemplate.ModId);
        Directory.CreateDirectory(modOutDir);
        File.WriteAllText(Path.Combine(modOutDir, $"{DebugBridgeModTemplate.ModId}.dll"), "dll");
        File.WriteAllText(Path.Combine(modOutDir, "modinfo.json"), "{}");

        var launcher = new FakeProcessLauncher();
        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) =>
            {
                foreach (var runDir in Directory.EnumerateDirectories(_paths.SandboxRunsDirectory))
                {
                    var logDir = Path.Combine(runDir, "logs");
                    Directory.CreateDirectory(logDir);
                    File.WriteAllText(Path.Combine(logDir, "server-crash.log"),
                        "Game Version: 1.23.0-pre.3\nSystem.InvalidOperationException: Boom on startup\n");
                }
                launcher.AlivePids.Clear();
                return new DebugBridgeResponse(false, "server", null, "exiting", null, null);
            }
        };
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var res = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(res.IsSuccess);
        Assert.Contains("exited before debug bridge became ready. First error:", res.Summary);
        Assert.Contains("Boom on startup", res.Summary);

        // Non-fatal Error fallback with exact 240-char message (not truncated) and >240 truncation
        var errLauncher = new FakeProcessLauncher();
        var exact240 = new string('e', 240);
        var errHttp = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) =>
            {
                foreach (var runDir in Directory.EnumerateDirectories(_paths.SandboxRunsDirectory))
                {
                    var logDir = Path.Combine(runDir, "logs");
                    Directory.CreateDirectory(logDir);
                    File.WriteAllText(Path.Combine(logDir, "server-main.log"),
                        $"15.12.2026 00:20:00 [Error] {exact240}\n");
                }
                errLauncher.AlivePids.Clear();
                return new DebugBridgeResponse(false, "server", null, "exiting", null, null);
            }
        };
        var errService = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, errHttp, errLauncher, _paths);
        var errRes = await errService.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 15));
        Assert.False(errRes.IsSuccess);
        Assert.Contains("First error: [server-main.log:1]", errRes.Summary);
        Assert.DoesNotContain("...", errRes.Summary);
    }

    [Fact]
    public void FormatFirstLogError_WidensTo600Chars_AndAppendsFirstStackFrame()
    {
        var padded = new string('x', 620);
        var msgWithFrame = $"NullReferenceException: ShaderRegistry boom {padded}\n   at Vintagestory.Client.ShaderRegistry.Init() in ShaderRegistry.cs:line 42";
        var finding = new LogFinding(
            LogFindingSeverity.Fatal, "Exception", null, false, "client-crash.log", 7, "22:57:26", msgWithFrame);
        var report = new LogAnalysisReport(
            _tempRoot, ["client-crash.log"], "1.23.0-pre.3", null, [], [], null,
            new SmokeMilestones(false, false, false, false, false),
            [finding], 1, 0, 0, 0, 1, 0, 1);

        var formatted = DebugBridgeSessionService.FormatFirstLogError(report);
        Assert.NotNull(formatted);
        Assert.Contains("[client-crash.log:7]", formatted);
        Assert.Contains("ShaderRegistry boom", formatted);
        Assert.Contains("at Vintagestory.Client.ShaderRegistry.Init()", formatted);
        Assert.Contains("...", formatted);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("client")]
    public void ClientSession_RejectsSetBlock_WithPersistenceHint(string side)
    {
        var desc = new DebugSessionDescriptor(
            "dbg_cli", 11, 11, "client", "test123", null, null,
            ServerPort: null, ClientPort: 50002, Token: "tok",
            RunDir: _tempRoot, DataPath: _tempRoot, LogPath: _tempRoot,
            ClientLogPath: _tempRoot, ClientWorldName: null,
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), false);

        var port = DebugBridgeSessionService.ResolveTargetPort(desc, "interact:set_block", side, out var resolvedSide, out var error);
        Assert.Null(port);
        Assert.Equal("client", resolvedSide);
        Assert.NotNull(error);
        Assert.Contains("set_block", error);
        Assert.Contains("multiplayer", error);
        Assert.Contains("/setblock", error);

        // Other client actions remain allowed in mode='client', and set_block remains allowed in mode='multiplayer'.
        Assert.Equal(50002, DebugBridgeSessionService.ResolveTargetPort(desc, "interact:held_interact", side, out _, out var otherErr));
        Assert.Null(otherErr);
        var mpDesc = desc with { Mode = "multiplayer", ServerPort = 50001 };
        Assert.Equal(50001, DebugBridgeSessionService.ResolveTargetPort(mpDesc, "interact:set_block", "auto", out _, out var mpErr));
        Assert.Null(mpErr);
    }

    [Theory]
    [InlineData("interact:set_active_slot", "set_active_slot")]
    [InlineData("interact:held_interact", "held_interact")]
    [InlineData("interact:click_button", "click_button")]
    public void MultiplayerSession_ExplicitServerRejectsClientOnlyInteract(string actionHint, string expectedKind)
    {
        var desc = new DebugSessionDescriptor(
            "dbg_mp", 10, 11, "multiplayer", "test123", null, null,
            ServerPort: 50001, ClientPort: 50002, Token: "tok",
            RunDir: _tempRoot, DataPath: _tempRoot, LogPath: _tempRoot,
            ClientLogPath: _tempRoot, ClientWorldName: null,
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), false);

        var port = DebugBridgeSessionService.ResolveTargetPort(desc, actionHint, "server", out var resolvedSide, out var error);
        Assert.Null(port);
        Assert.Equal("server", resolvedSide);
        Assert.NotNull(error);
        Assert.Contains(expectedKind, error);
        Assert.Contains("side='auto'", error);
        Assert.Contains("side='client'", error);
    }

    [Fact]
    public async Task MultiplayerSession_AutoOpsConnectedClient_ByDefault_AndRespectsOptOut()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, path, body) =>
            {
                if (path == "/inspect" && body?.Value<string>("target") == "player")
                    return new DebugBridgeResponse(true, "client", new JObject { ["playerName"] = "SandboxTester" }, null, null, null);
                if (path == "/exec")
                    return new DebugBridgeResponse(true, "server", new JObject { ["executed"] = body?.Value<string>("command") }, null, null, null);
                return new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null);
            }
        };
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var mp = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20));
        Assert.True(mp.IsSuccess, mp.Summary);
        Assert.Contains("Auto-opped 'SandboxTester'", mp.Summary);
        Assert.Contains(http.Calls, c => c.Path == "/exec" && c.Body?.Value<string>("command") == "/op SandboxTester");
        await service.StopSessionAsync(mp.SessionId!);

        http.Calls.Clear();
        var mpNoOp = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "multiplayer", Version: "test123", TimeoutSeconds: 20, AutoOpClient: false));
        Assert.True(mpNoOp.IsSuccess, mpNoOp.Summary);
        Assert.DoesNotContain(http.Calls, c => c.Path == "/exec");
        await service.StopSessionAsync(mpNoOp.SessionId!);
    }

    [Fact]
    public void DebugBridgeModTemplate_WaitTicksScaling_NreHint_AndHeldInteractHold()
    {
        Assert.Equal(15_000, DebugBridgeModTemplate.ComputeWaitTicksTimeoutMs(10));
        Assert.Equal(30_000, DebugBridgeModTemplate.ComputeWaitTicksTimeoutMs(200));
        Assert.Equal(45_000, DebugBridgeModTemplate.ComputeWaitTicksTimeoutMs(50, requestedTimeoutMs: 45_000));
        Assert.Equal(120_000, DebugBridgeModTemplate.ComputeWaitTicksTimeoutMs(200, requestedTimeoutMs: 999_999));

        var source = DebugBridgeModTemplate.BuildSourceCode();
        Assert.Contains("/gamemode or /entity spawn", source);
        Assert.Contains("ticksElapsed={elapsed}/{targetTicks}", source);
        Assert.Contains("HandleHeldInteractAsync", source);
        Assert.Contains("OnHeldInteractStep", source);
        Assert.Contains("holdDurationMs", source);
        Assert.Contains("SendHeldInteractPacket", source);
        Assert.Contains("HandInteractStartHeldItemUse = 0", source);
        Assert.Contains("HandInteractCancelHeldItemUse = 1", source);
        Assert.Contains("HandInteractStopHeldItemUse = 2", source);
        Assert.Contains("serverSynced = sentStart", source);
        Assert.Contains("InWorldMouseButton", source);
        Assert.Contains("MouseWorldInteractAnyway", source);
        Assert.Contains("controls.UsingBeginMS", source);
        Assert.Contains("gameDriven = true", source);
        Assert.Contains("LeaveAndSaveSinglePlayerWorld", source);
        Assert.Contains("DestroyGameSession", source);
    }

    [Fact]
    public async Task DebugSession_ServerWithWorldName_PersistsWorldDirAcrossStopAndRestart()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) => new DebugBridgeResponse(true, "server", new JObject { ["ready"] = true }, null, null, null)
        };
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var s1 = await service.StartSessionAsync(new DebugSessionStartRequest(
            Mode: "server", Version: "test123", TimeoutSeconds: 20, WorldName: "irrigation repro/1"));
        Assert.True(s1.IsSuccess, s1.Summary);
        Assert.Contains("world 'irrigation_repro_1', persistent", s1.Summary);
        Assert.True(s1.Data?.Value<bool>("keepWorld"));
        Assert.Equal("irrigation_repro_1", s1.Data?.Value<string>("worldName"));

        var worldDir = Path.Combine(_paths.SandboxWorldsDirectory, "irrigation_repro_1");
        Assert.True(Directory.Exists(worldDir));
        var sentinel = Path.Combine(worldDir, "Saves", "default.vcdbs");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        File.WriteAllText(sentinel, "saved-state");

        var stop1 = await service.StopSessionAsync(s1.SessionId!);
        Assert.True(stop1.IsSuccess, stop1.Summary);
        Assert.True(File.Exists(sentinel));
        Assert.False(Directory.Exists(Path.Combine(_paths.SandboxRunsDirectory, s1.SessionId!)));

        var s2 = await service.StartSessionAsync(new DebugSessionStartRequest(
            Mode: "server", Version: "test123", TimeoutSeconds: 20, WorldName: "irrigation repro/1"));
        Assert.True(s2.IsSuccess, s2.Summary);
        Assert.True(File.Exists(sentinel));
        await service.StopSessionAsync(s2.SessionId!);
        Assert.True(File.Exists(sentinel));
    }

    [Fact]
    public async Task DebugSession_ClientWithWorldName_KeepsSaveAndRespectsCleanupFlag()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient
        {
            Handler = (_, _, _, _) => new DebugBridgeResponse(true, "client", new JObject { ["ready"] = true }, null, null, null)
        };
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await service.StartSessionAsync(new DebugSessionStartRequest(
            Mode: "client", Version: "test123", TimeoutSeconds: 20, WorldName: "client-persist"));
        Assert.True(started.IsSuccess, started.Summary);
        Assert.True(started.Data?.Value<bool>("keepWorld"));
        Assert.Equal("client-persist", started.Data?.Value<string>("worldName"));

        var savesDir = Path.Combine(_paths.SandboxClientDataDirectory, "Saves");
        var unpackDir = Path.Combine(_paths.SandboxClientDataDirectory, "Cache", "unpack");
        Directory.CreateDirectory(savesDir);
        Directory.CreateDirectory(unpackDir);
        var saveFile = Path.Combine(savesDir, "client-persist.vcdbs");
        File.WriteAllText(saveFile, "client-world");

        var stopped = await service.StopSessionAsync(started.SessionId!);
        Assert.True(stopped.IsSuccess, stopped.Summary);
        Assert.Contains(http.Calls, c => c.Path == "/shutdown");
        Assert.True(File.Exists(saveFile));
        Assert.False(Directory.Exists(unpackDir));

        SandboxSmokeRunnerService.CleanupRunArtifacts(
            "client", Path.Combine(_paths.SandboxRunsDirectory, "ephemeral"), _paths.SandboxClientDataDirectory, "client-persist", keepLogs: false, keepWorld: false);
        Assert.False(File.Exists(saveFile));
    }

    [Fact]
    public void DebugBridgeModTemplate_AndToolDescription_ExposeGameplayExpansionHandlers()
    {
        var source = DebugBridgeModTemplate.BuildSourceCode();
        Assert.Contains("ResolveBlockEntityInventory", source);
        Assert.Contains("IBlockEntityContainer", source);
        Assert.Contains("InspectContainer", source);
        Assert.Contains("\"container\" => InspectContainer", source);
        Assert.Contains("HandleCraftGrid", source);
        Assert.Contains("case \"craft_grid\":", source);
        Assert.Contains("HandleMoveSlot", source);
        Assert.Contains("case \"move_slot\":", source);
        Assert.Contains("HandleInteractEntity", source);
        Assert.Contains("case \"interact_entity\":", source);
        Assert.Contains("HandleAttackEntity", source);
        Assert.Contains("case \"attack_entity\":", source);
        Assert.Contains("FindMatchingRecipe", source);
        Assert.Contains("ActivateSlot", source);
        Assert.Contains("ReceiveDamage", source);

        var method = typeof(DebugBridgeTools).GetMethod(nameof(DebugBridgeTools.DebugSession))!;
        var targetParam = method.GetParameters().First(p => p.Name == "target");
        var desc = targetParam.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>()
            .Single().Description;
        foreach (var expected in new[] { "container", "craft_grid", "move_slot", "interact_entity", "attack_entity" })
        {
            Assert.Contains(expected, desc);
        }
    }

    [Theory]
    [InlineData("server", "interact:craft_grid", "server")]
    [InlineData("server", "interact:move_slot", "server")]
    [InlineData("server", "interact:interact_entity", "server")]
    [InlineData("server", "interact:attack_entity", "server")]
    [InlineData("server", "inspect:container", "server")]
    [InlineData("client", "interact:craft_grid", "client")]
    [InlineData("multiplayer", "interact:craft_grid", "server")]
    [InlineData("multiplayer", "interact:move_slot", "server")]
    [InlineData("multiplayer", "interact:interact_entity", "server")]
    [InlineData("multiplayer", "interact:attack_entity", "server")]
    [InlineData("multiplayer", "inspect:container", "server")]
    public void ResolveTargetPort_RoutesNewGameplayActionsToAuthoritativeSide(string mode, string actionHint, string expectedSide)
    {
        var desc = new DebugSessionDescriptor(
            SessionId: "s1",
            Pid: 1,
            CompanionPid: mode == "multiplayer" ? 2 : null,
            Mode: mode,
            TargetVersion: "1.23.0",
            ModId: null,
            ModSide: null,
            ServerPort: mode == "client" ? null : 5001,
            ClientPort: mode == "server" ? null : (mode == "multiplayer" ? 5002 : 5001),
            Token: "tok",
            RunDir: _tempRoot,
            DataPath: _tempRoot,
            LogPath: _tempRoot,
            ClientLogPath: null,
            ClientWorldName: null,
            CreatedUtc: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5),
            KeepLogs: false);

        var port = DebugBridgeSessionService.ResolveTargetPort(desc, actionHint, "auto", out var resolvedSide, out var error);
        Assert.Null(error);
        Assert.Equal(expectedSide, resolvedSide);
        Assert.Equal(5001, port);
    }

    [Fact]
    public void RecordVideo_ValidatesExtensionsProtectedPathsAndFfmpegArgs()
    {
        var profile = _registry.ResolveInstall("test123");
        Assert.Throws<InvalidOperationException>(() =>
            DebugBridgeSessionService.ResolveAndValidateVideoPath("dbg_1", Path.Combine(_tempRoot, "clip.avi"), profile));
        Assert.Throws<InvalidOperationException>(() =>
            DebugBridgeSessionService.ResolveAndValidateVideoPath("dbg_1", Path.Combine(_fakeGameDir, "clip.mp4"), profile));

        var mp4Path = Path.Combine(_tempRoot, "clip.mp4");
        var webmPath = Path.Combine(_tempRoot, "clip.webm");
        Assert.Equal(Path.GetFullPath(mp4Path), DebugBridgeSessionService.ResolveAndValidateVideoPath("dbg_1", mp4Path, profile));
        Assert.Equal(Path.GetFullPath(webmPath), DebugBridgeSessionService.ResolveAndValidateVideoPath("dbg_1", webmPath, profile));
        Assert.EndsWith(".mp4", DebugBridgeSessionService.ResolveAndValidateVideoPath("dbg_1", null, profile));

        var mp4Args = DebugBridgeSessionService.BuildFfmpegArguments(_tempRoot, 5.5, mp4Path);
        Assert.Contains("libx264", mp4Args);
        Assert.Contains("-framerate 5.5", mp4Args);
        Assert.Contains("min(1280\\,iw)", mp4Args);
        var webmArgs = DebugBridgeSessionService.BuildFfmpegArguments(_tempRoot, 5, webmPath, 960);
        Assert.Contains("libvpx-vp9", webmArgs);
        Assert.Contains("-framerate 5", webmArgs);
        Assert.Contains("min(960\\,iw)", webmArgs);
    }

    [Fact]
    public void ResolveFfmpegPath_UsesExplicitExistingOverridePathSearchAndReturnsNullWhenMissing()
    {
        var fakeExe = Path.Combine(_tempRoot, "fake-ffmpeg.exe");
        File.WriteAllText(fakeExe, "");
        Assert.Equal(Path.GetFullPath(fakeExe), DebugBridgeSessionService.ResolveFfmpegPath(fakeExe));
        Assert.Null(DebugBridgeSessionService.ResolveFfmpegPath(Path.Combine(_tempRoot, "does-not-exist-ffmpeg.exe")));

        var binDir = Path.Combine(_tempRoot, "ffmpeg-bin");
        Directory.CreateDirectory(binDir);
        var pathExe = Path.Combine(binDir, OperatingSystem.IsWindows() ? "ffmpeg.cmd" : "ffmpeg");
        File.WriteAllText(pathExe, "");
        Assert.Equal(pathExe, DebugBridgeSessionService.ResolveFfmpegPath(null, binDir));
        Assert.Null(DebugBridgeSessionService.ResolveFfmpegPath(null, Path.Combine(_tempRoot, "empty-dir")));
    }

    [Fact]
    public async Task RecordVideo_CoversMissingFfmpegZeroFramesEncodingFailureAndSuccess()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);
        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "client", Version: "test123", TimeoutSeconds: 20));
        Assert.True(started.IsSuccess);

        var prevOverride = Environment.GetEnvironmentVariable("VSMOD_FFMPEG_PATH");
        try
        {
            var outMp4 = Path.Combine(_tempRoot, "encoded.mp4");

            // 1. Missing ffmpeg fails fast before calling /record.
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", Path.Combine(_tempRoot, "missing-ffmpeg.exe"));
            http.Calls.Clear();
            var missingRes = await service.RecordVideoAsync(started.SessionId!, outMp4);
            Assert.False(missingRes.IsSuccess);
            Assert.Contains("ffmpeg", missingRes.Summary);
            Assert.Empty(http.Calls);

            // 2. Fake ffmpeg succeeding encodes output and cleans up framesDir.
            var okScript = Path.Combine(_tempRoot, OperatingSystem.IsWindows() ? "ok-ffmpeg.cmd" : "ok-ffmpeg.sh");
            File.WriteAllText(okScript, OperatingSystem.IsWindows()
                ? "@echo off\r\necho encoded> \"" + outMp4 + "\"\r\nexit /b 0\r\n"
                : "#!/bin/sh\necho encoded > '" + outMp4 + "'\n");
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", okScript);

            http.Handler = (port, method, path, body) =>
                path == "/record"
                    ? new DebugBridgeResponse(true, "client", new JObject { ["frameCount"] = 2, ["actualFps"] = 5, ["framesDir"] = "x" }, null, null, null)
                    : new DebugBridgeResponse(true, "client", new JObject { ["ready"] = true }, null, null, null);
            var okRes = await service.RecordVideoAsync(started.SessionId!, outMp4);
            Assert.True(okRes.IsSuccess);
            Assert.True(File.Exists(outMp4));
            Assert.Null(okRes.Data?["framesDir"]);

            // 3. Zero frames fails cleanly.
            http.Handler = (port, method, path, body) =>
                path == "/record"
                    ? new DebugBridgeResponse(true, "client", new JObject { ["frameCount"] = 0, ["actualFps"] = 0 }, null, null, null)
                    : new DebugBridgeResponse(true, "client", new JObject { ["ready"] = true }, null, null, null);
            var zeroRes = await service.RecordVideoAsync(started.SessionId!, Path.Combine(_tempRoot, "zero.mp4"));
            Assert.False(zeroRes.IsSuccess);
            Assert.Contains("No frames", zeroRes.Summary);

            // 4. Failing ffmpeg cleans up partial output file.
            var failOut = Path.Combine(_tempRoot, "fail.mp4");
            var failScript = Path.Combine(_tempRoot, OperatingSystem.IsWindows() ? "fail-ffmpeg.cmd" : "fail-ffmpeg.sh");
            File.WriteAllText(failScript, OperatingSystem.IsWindows()
                ? "@echo off\r\necho boom 1>&2\r\necho partial> \"" + failOut + "\"\r\nexit /b 2\r\n"
                : "#!/bin/sh\necho boom >&2\necho partial > '" + failOut + "'\nexit 2\n");
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", failScript);
            http.Handler = (port, method, path, body) =>
                path == "/record"
                    ? new DebugBridgeResponse(true, "client", new JObject { ["frameCount"] = 2, ["actualFps"] = 5 }, null, null, null)
                    : new DebugBridgeResponse(true, "client", new JObject { ["ready"] = true }, null, null, null);
            var failRes = await service.RecordVideoAsync(started.SessionId!, failOut);
            Assert.False(failRes.IsSuccess);
            Assert.Contains("exit code 2", failRes.Summary);
            Assert.False(File.Exists(failOut));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSMOD_FFMPEG_PATH", prevOverride);
            await service.StopSessionAsync(started.SessionId!);
        }
    }

    [Fact]
    public void DebugBridgeModTemplate_AndToolDescription_ExposeVideoRecordSupport()
    {
        var template = DebugBridgeModTemplate.BuildSourceCode();
        Assert.Contains("case \"/record\":", template);
        Assert.Contains("HandleRecordAsync", template);
        Assert.Contains("MultiFrameCaptureRenderer", template);
        Assert.Contains("GrabScreenshotCrossVersion", template);
        Assert.Contains("SetCameraModeOnClient", template);
        Assert.Contains("targetCameraDistance", template);
        Assert.Contains("Tppcameradistance", template);
        Assert.Contains("mouseYaw", template);
        Assert.Contains("CameraOffset", template);
        Assert.Contains("SetWindowSizeOnClient", template);
        Assert.Contains("SetWindowSize", template);
        Assert.Contains("ResolveScreenManagerPlatform", template);

        var method = typeof(DebugBridgeTools).GetMethod(nameof(DebugBridgeTools.DebugSession));
        Assert.NotNull(method);
        var actionParam = method!.GetParameters().Single(p => p.Name == "action");
        var desc = actionParam.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;
        Assert.Contains("record", desc);
    }

    [Fact]
    public async Task RecordVideo_RefusesHeadlessServerSession()
    {
        var profile = _registry.ResolveInstall("test123");
        PreSeedBridgeCache(profile);

        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");

        var http = new FakeBridgeHttpClient();
        var launcher = new FakeProcessLauncher();
        var service = new DebugBridgeSessionService(_registry, _logAnalyzer, _hygiene, http, launcher, _paths);

        var started = await service.StartSessionAsync(new DebugSessionStartRequest(Mode: "server", Version: "test123", TimeoutSeconds: 20));
        Assert.True(started.IsSuccess);
        http.Calls.Clear();
        try
        {
            var rec = await service.RecordVideoAsync(started.SessionId!);
            Assert.False(rec.IsSuccess);
            Assert.Contains("client bridge", rec.Summary);
            Assert.Empty(http.Calls);
        }
        finally
        {
            await service.StopSessionAsync(started.SessionId!);
        }
    }
}
