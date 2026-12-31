using System.IO.Compression;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Smoke;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class SandboxSmokeRunnerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ToolkitPaths _paths;
    private readonly InstallRegistryService _registry;
    private readonly VsInstallProfile _fakeProfile;

    public SandboxSmokeRunnerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_smoke_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        var home = Path.Combine(_tempRoot, "home");
        _paths = new ToolkitPaths(home);
        _registry = new InstallRegistryService(_paths, _ => null);

        var fakeGame = Path.Combine(_tempRoot, "vs_game");
        Directory.CreateDirectory(fakeGame);
        Directory.CreateDirectory(Path.Combine(fakeGame, "Data", "Mods"));
        File.Copy(typeof(SandboxSmokeRunnerTests).Assembly.Location, Path.Combine(fakeGame, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(fakeGame, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        File.WriteAllText(Path.Combine(fakeGame, "VintagestoryServer.exe"), "stub");
        File.WriteAllText(Path.Combine(fakeGame, "Vintagestory.exe"), "stub");

        _fakeProfile = _registry.RegisterInstall(
            fakeGame,
            alias: "fake123",
            defaultDataPath: Path.Combine(fakeGame, "Data"),
            setAsDefault: true);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ValidateIsolatedSandboxPaths_RejectsLiveAndGamePaths_AllowsSandboxPaths()
    {
        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), new FakeProcessRunner((_, _) => new SmokeProcessResult(0, false, false, "", "")));

        var validData = Path.Combine(_paths.SandboxRunsDirectory, "run1", "data");
        var validLogs = Path.Combine(_paths.SandboxRunsDirectory, "run1", "logs");
        runner.ValidateIsolatedSandboxPaths(validData, validLogs, _fakeProfile);

        // Live install DefaultDataPath must be rejected (BR-07)
        Assert.Throws<InvalidOperationException>(() =>
            runner.ValidateIsolatedSandboxPaths(_fakeProfile.DefaultDataPath!, validLogs, _fakeProfile));

        // Subfolder of DefaultDataPath must be rejected
        Assert.Throws<InvalidOperationException>(() =>
            runner.ValidateIsolatedSandboxPaths(Path.Combine(_fakeProfile.DefaultDataPath!, "Sub"), validLogs, _fakeProfile));

        // GamePath itself must be rejected
        Assert.Throws<InvalidOperationException>(() =>
            runner.ValidateIsolatedSandboxPaths(_fakeProfile.GamePath, validLogs, _fakeProfile));

        // Live %APPDATA%\VintagestoryData must be rejected
        var liveAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VintagestoryData");
        Assert.Throws<InvalidOperationException>(() =>
            runner.ValidateIsolatedSandboxPaths(liveAppData, validLogs, _fakeProfile));

        // Path outside sandbox/ must be rejected
        var outside = Path.Combine(_tempRoot, "random_dir");
        Assert.Throws<InvalidOperationException>(() =>
            runner.ValidateIsolatedSandboxPaths(outside, validLogs, _fakeProfile));
    }

    [Fact]
    public void RunSmokeTest_RefusesClientOnlyModInServerMode_BR08()
    {
        var modDir = CreateModDir("clientonlymod", "Content", "Client");
        bool invoked = false;
        var fake = new FakeProcessRunner((_, _) =>
        {
            invoked = true;
            return new SmokeProcessResult(0, false, false, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "server"));

        Assert.False(invoked);
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.RefusedSideMismatch, report.Outcome);
        Assert.Contains("BR-08", report.SummaryMessage);
        Assert.Contains("client", report.SummaryMessage, StringComparison.OrdinalIgnoreCase);

        // Also test .zip client-only mod
        var zipPath = Path.Combine(_tempRoot, "clientonlymod.zip");
        ZipFile.CreateFromDirectory(modDir, zipPath);
        var zipReport = runner.RunSmokeTest(new SmokeRunRequest(zipPath, Mode: "server"));
        Assert.False(invoked);
        Assert.Equal(SmokeOutcome.RefusedSideMismatch, zipReport.Outcome);
    }

    [Fact]
    public void RunSmokeTest_FailsFastOnMissingOrMalformedModInfo_NeverSilentlyPasses()
    {
        bool invoked = false;
        var fake = new FakeProcessRunner((_, _) =>
        {
            invoked = true;
            return new SmokeProcessResult(0, false, true, "", "");
        });
        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);

        var emptyDir = Path.Combine(_tempRoot, "no_modinfo");
        Directory.CreateDirectory(emptyDir);
        var missingReport = runner.RunSmokeTest(new SmokeRunRequest(emptyDir, Mode: "server"));
        Assert.False(invoked);
        Assert.False(missingReport.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, missingReport.Outcome);
        Assert.Contains("modinfo.json", missingReport.SummaryMessage, StringComparison.OrdinalIgnoreCase);

        var brokenDir = Path.Combine(_tempRoot, "broken_modinfo");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "modinfo.json"), """{ "type": "Content", "side": "Client", """);
        var brokenReport = runner.RunSmokeTest(new SmokeRunRequest(brokenDir, Mode: "server"));
        Assert.False(invoked);
        Assert.False(brokenReport.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, brokenReport.Outcome);
    }

    [Fact]
    public void RunSmokeTest_ThrowsOnMissingExtraModPath_AndSurfacesStdErrWhenNoLogsProduced()
    {
        var modDir = CreateModDir("earlycrashmod", "Content", "Universal");
        var fake = new FakeProcessRunner((_, _) =>
            new SmokeProcessResult(134, false, false, "", "Fatal: missing .NET 10 host runtime"));
        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);

        Assert.Throws<InvalidOperationException>(() =>
            runner.RunSmokeTest(new SmokeRunRequest(modDir, ExtraModPaths: [Path.Combine(_tempRoot, "does_not_exist")])));

        var crashReport = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "server"));
        Assert.False(crashReport.IsSuccess);
        Assert.Contains("missing .NET 10 host runtime", crashReport.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_PassesSingleAddModPathFlag_StagesCleanly_AndCleansUpDisk()
    {
        var modDir = CreateModDir("testmod", "Code", "Universal");
        // Simulate dirty dev workspace with bin/, obj/, src/, prebuilt root dll, and forbidden game dll
        Directory.CreateDirectory(Path.Combine(modDir, "bin", "Debug"));
        Directory.CreateDirectory(Path.Combine(modDir, "obj"));
        Directory.CreateDirectory(Path.Combine(modDir, "src"));
        File.WriteAllText(Path.Combine(modDir, "bin", "Debug", "Stale.dll"), "x");
        File.WriteAllText(Path.Combine(modDir, "obj", "Temp.dll"), "x");
        File.WriteAllText(Path.Combine(modDir, "src", "MyMod.cs"), "// source");
        File.WriteAllText(Path.Combine(modDir, "TestMod.dll"), "dll");
        File.WriteAllText(Path.Combine(modDir, "VintagestoryAPI.dll"), "should_not_copy");

        var extraModpackDir = Path.Combine(_tempRoot, "extra_pack");
        Directory.CreateDirectory(extraModpackDir);
        var extraSingleMod = CreateModDir("depmod", "Content", "Universal");

        SmokeProcessSpec? capturedSpec = null;
        string[]? stagedFilesSnapshot = null;
        bool stopTriggered = false;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            capturedSpec = spec;
            var stagedModPath = Path.Combine(spec.Arguments[^1], "testmod");
            stagedFilesSnapshot = Directory.EnumerateFiles(stagedModPath, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(stagedModPath, f).Replace('\\', '/'))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var mainLog = Path.Combine(spec.LogDirectory, "server-main.log");
            File.WriteAllText(mainLog, """
                14.12.2026 00:50:00 [Notification] Game Version: 1.23.0-pre.3
                14.12.2026 00:50:02 [Notification] Mods, sorted by dependency: game, survival, depmod, testmod
                14.12.2026 00:50:05 [Notification] Tags registries are now locked.
                14.12.2026 00:50:06 [Event] Server assets loaded, parsed, registered and finalized
                14.12.2026 00:50:08 [Event] Dedicated Server now running on Port 42421 and ip 127.0.0.1!
                """);

            var sig = monitor(new SmokeMonitorContext("Dedicated Server now running on Port 42421 and ip 127.0.0.1!", File.ReadAllText(mainLog)));
            stopTriggered = sig == SmokeSignal.SendServerStop;
            return new SmokeProcessResult(0, false, stopTriggered, "Dedicated Server now running", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(
            modDir,
            Mode: "server",
            IncludeInstalledModpack: true,
            ExtraModPaths: [extraModpackDir, extraSingleMod],
            BuildCode: false,
            KeepLogs: false));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, report.Outcome);
        Assert.True(stopTriggered);
        Assert.NotNull(capturedSpec);

        // Must have exactly ONE --addModPath flag followed by multiple directory arguments
        Assert.Equal(1, capturedSpec!.Arguments.Count(a => a == "--addModPath"));
        var idx = capturedSpec.Arguments.ToList().IndexOf("--addModPath");
        var modPathArgs = capturedSpec.Arguments.Skip(idx + 1).TakeWhile(a => !a.StartsWith("--")).ToList();
        Assert.Equal(4, modPathArgs.Count); // installed ModPaths + extraModpackDir (zero-copy) + staged-extra-mods + staged-mods
        Assert.Contains(extraModpackDir, modPathArgs);

        // Staging must exclude bin/, obj/, src/, and VintagestoryAPI.dll while keeping modinfo.json & TestMod.dll
        Assert.NotNull(stagedFilesSnapshot);
        Assert.Contains("modinfo.json", stagedFilesSnapshot!);
        Assert.Contains("TestMod.dll", stagedFilesSnapshot!);
        Assert.DoesNotContain(stagedFilesSnapshot!, f => f.StartsWith("bin/") || f.StartsWith("obj/") || f.StartsWith("src/"));
        Assert.DoesNotContain("VintagestoryAPI.dll", stagedFilesSnapshot!);

        // KeepLogs=false must delete the entire run directory
        Assert.False(report.LogsRetained);
        Assert.False(Directory.Exists(report.SandboxLogPath));
        Assert.False(Directory.Exists(report.SandboxDataPath));
    }

    [Fact]
    public void RunSmokeTest_FailsWhenTargetModThrowsStartupError_EvenIfServerStarts()
    {
        var modDir = CreateModDir("buggymod", "Code", "Universal");
        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            var mainLog = Path.Combine(spec.LogDirectory, "server-main.log");
            File.WriteAllText(mainLog, """
                14.12.2026 00:51:00 [Notification] Mods, sorted by dependency: game, survival, buggymod
                14.12.2026 00:51:01 [Error] [buggymod] An exception was thrown when trying to start the mod:
                14.12.2026 00:51:01 [Error] [buggymod] System.InvalidOperationException: Broken init
                14.12.2026 00:51:05 [Event] Dedicated Server now running on Port 42422 and ip 127.0.0.1!
                """);
            var sig = monitor(new SmokeMonitorContext("Dedicated Server now running", File.ReadAllText(mainLog)));
            return new SmokeProcessResult(0, false, sig == SmokeSignal.SendServerStop, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "server", KeepLogs: true));

        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, report.Outcome);
        Assert.NotNull(report.LogReport);
        Assert.Equal(1, report.LogReport!.TargetModErrorCount);
        Assert.True(report.LogsRetained);
        Assert.True(Directory.Exists(report.SandboxLogPath));
        Assert.False(Directory.Exists(report.SandboxDataPath));
    }

    [Theory]
    [InlineData("client", "Client")]
    [InlineData("multiplayer", "Universal")]
    public void RunSmokeTest_FailsFastWithoutSpawning_WhenClientSettingsMissing(string mode, string side)
    {
        var modDir = CreateModDir($"nosess_{mode}", "Content", side);
        bool invoked = false;
        var fake = new FakeProcessRunner((_, _) =>
        {
            invoked = true;
            return new SmokeProcessResult(0, false, false, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: mode));

        Assert.False(invoked);
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.ClientAuthRequired, report.Outcome);
        Assert.Contains("--dataPath", report.SummaryMessage);
        Assert.Contains($"{mode} smoke tests", report.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_ClientMode_HandlesAuthRequired_AndLevelFinalizeWithSaveCleanup()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("clienthud", "Content", "Client");

        // Case 1: Unauthenticated client sandbox -> ClientAuthRequired
        var authFake = new FakeProcessRunner((spec, monitor) =>
        {
            var clientLog = Path.Combine(spec.LogDirectory, "client-main.log");
            File.WriteAllText(clientLog, "14.12.2026 00:52:00 [Notification] Cached session key is invalid, require login\n");
            var sig = monitor(new SmokeMonitorContext(null, File.ReadAllText(clientLog)));
            Assert.Equal(SmokeSignal.TerminateClientWindow, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner1 = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), authFake);
        var authReport = runner1.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client"));
        Assert.False(authReport.IsSuccess);
        Assert.Equal(SmokeOutcome.ClientAuthRequired, authReport.Outcome);
        Assert.Contains("--dataPath", authReport.SummaryMessage);

        // Case 2: Authenticated client sandbox -> Received level finalize + cleanup temporary world save
        string? createdSaveFile = null;
        var readyFake = new FakeProcessRunner((spec, monitor) =>
        {
            var openWorldIdx = spec.Arguments.ToList().IndexOf("--openWorld");
            Assert.True(openWorldIdx >= 0);
            var worldName = spec.Arguments[openWorldIdx + 1];
            var savesDir = Path.Combine(_paths.SandboxClientDataDirectory, "Saves");
            Directory.CreateDirectory(savesDir);
            createdSaveFile = Path.Combine(savesDir, worldName + ".vcdbs");
            File.WriteAllText(createdSaveFile, "fake_world_db");

            var clientLog = Path.Combine(spec.LogDirectory, "client-main.log");
            File.WriteAllText(clientLog, """
                14.12.2026 00:53:00 [Notification] Mods, sorted by dependency: game, survival, clienthud
                14.12.2026 00:53:10 [Notification] Received level finalize
                """);
            var sig = monitor(new SmokeMonitorContext(null, File.ReadAllText(clientLog)));
            Assert.Equal(SmokeSignal.TerminateClientWindow, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner2 = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), readyFake);
        var okReport = runner2.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", KeepLogs: false));
        Assert.True(okReport.IsSuccess, okReport.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, okReport.Outcome);
        Assert.NotNull(createdSaveFile);
        Assert.False(File.Exists(createdSaveFile));
    }

    [Fact]
    public void RunSmokeTest_ClientMode_IgnoresEmbeddedServerDisableForClientMod_FailsOnClientDisable()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("clienthud", "Content", "Client");

        // Embedded singleplayer server-main.log disables Client-only mod on Server; client-main.log loads it -> PASS
        var spFake = new FakeProcessRunner((spec, monitor) =>
        {
            File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                15.12.2026 00:10:00 [Notification] Mods, sorted by dependency: game, survival, clienthud
                15.12.2026 00:10:01 [Notification] Mod clienthud is disabled because it is not compatible with the current side (Server)
                """);
            var clientLog = Path.Combine(spec.LogDirectory, "client-main.log");
            File.WriteAllText(clientLog, """
                15.12.2026 00:10:00 [Notification] Mods, sorted by dependency: game, survival, clienthud
                15.12.2026 00:10:05 [Notification] Received level finalize
                """);
            var sig = monitor(new SmokeMonitorContext(null, File.ReadAllText(clientLog)));
            Assert.Equal(SmokeSignal.TerminateClientWindow, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runnerOk = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), spFake);
        var okReport = runnerOk.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", KeepLogs: false));
        Assert.True(okReport.IsSuccess, okReport.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, okReport.Outcome);

        // Disabled on Client side itself -> FAIL
        var clientDisabledFake = new FakeProcessRunner((spec, monitor) =>
        {
            var clientLog = Path.Combine(spec.LogDirectory, "client-main.log");
            File.WriteAllText(clientLog, """
                15.12.2026 00:10:00 [Notification] Mods, sorted by dependency: game, survival, clienthud
                15.12.2026 00:10:01 [Notification] Mod clienthud is disabled because it is not compatible with the current side (Client)
                15.12.2026 00:10:05 [Notification] Received level finalize
                """);
            monitor(new SmokeMonitorContext(null, File.ReadAllText(clientLog)));
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runnerFail = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), clientDisabledFake);
        var failReport = runnerFail.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", KeepLogs: false));
        Assert.False(failReport.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, failReport.Outcome);
    }

    [Fact]
    public void RunSmokeTest_ClientMode_TreatsServerValidationResponseBadAsClientAuthRequired()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("clienthud", "Content", "Client");
        var badAuthFake = new FakeProcessRunner((spec, monitor) =>
        {
            var clientLog = Path.Combine(spec.LogDirectory, "client-main.log");
            File.WriteAllText(clientLog, "15.12.2026 00:11:00 [Notification] Server validation response: Bad\n");
            var sig = monitor(new SmokeMonitorContext(null, File.ReadAllText(clientLog)));
            Assert.Equal(SmokeSignal.TerminateClientWindow, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), badAuthFake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", KeepLogs: false));
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.ClientAuthRequired, report.Outcome);
    }

    [Fact]
    public void LiveIntegration_HeadlessServerSmokeTest_ScaffoldedContentMod_WhenEnvSet()
    {
        var vsEnv = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(vsEnv) || !File.Exists(Path.Combine(vsEnv, "VintagestoryServer.exe")))
        {
            return;
        }

        var liveHome = Path.Combine(_tempRoot, "live_home");
        var livePaths = new ToolkitPaths(liveHome);
        var liveRegistry = new InstallRegistryService(livePaths, _ => null);
        var profile = liveRegistry.RegisterInstall(vsEnv, alias: "live", setAsDefault: true);

        var modDir = Path.Combine(_tempRoot, "live_content_mod");
        var scaffolder = new ModScaffolderService();
        scaffolder.Scaffold(new ScaffoldRequest(
            OutputDirectory: modDir,
            ModId: "smoketestmod",
            ModName: "Smoke Test Mod",
            TemplateType: "content",
            Side: "Universal"));

        var runner = new SandboxSmokeRunnerService(liveRegistry, new LogAnalyzerService(), new SystemSmokeProcessRunner());
        var report = runner.RunSmokeTest(new SmokeRunRequest(
            ModPath: modDir,
            Version: "live",
            Mode: "server",
            TimeoutSeconds: 90,
            KeepLogs: false));

        Assert.True(report.IsSuccess, $"{report.Outcome}: {report.SummaryMessage}");
        Assert.Equal(SmokeOutcome.Completed, report.Outcome);
        Assert.NotNull(report.LogReport);
        if (profile.VersionId.StartsWith("1.23.", StringComparison.OrdinalIgnoreCase))
        {
            Assert.True(report.LogReport!.Milestones.TagsRegistriesLocked);
        }
        else
        {
            Assert.False(report.LogReport!.Milestones.TagsRegistriesLocked);
        }
        Assert.True(report.LogReport!.Milestones.ServerRunning);
        Assert.Contains("smoketestmod", report.LogReport.LoadedModIds);
        Assert.Equal(0, report.LogReport.TargetModErrorCount);
        Assert.False(Directory.Exists(report.SandboxDataPath));
        Assert.False(Directory.Exists(report.SandboxLogPath));
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_HappyPath_JoinsAndStopsBothSides()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpmod", "Content", "Universal");
        var seenModes = new List<string>();
        string? serverPort = null;
        string? clientConnect = null;
        SmokeSignal? clientSignal = null;
        SmokeSignal? serverSignal = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                seenModes.Add("server");
                var portIdx = spec.Arguments.ToList().IndexOf("--port");
                Assert.True(portIdx >= 0);
                serverPort = spec.Arguments[portIdx + 1];

                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                    1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, mpmod
                    1.1.2026 12:00:02 [Event] Dedicated Server now running on 127.0.0.1!
                    """);
                serverSignal = monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, serverSignal == SmokeSignal.SendServerStop, "", "");
            }
            else
            {
                seenModes.Add("client");
                var connIdx = spec.Arguments.ToList().IndexOf("--connect");
                Assert.True(connIdx >= 0);
                clientConnect = spec.Arguments[connIdx + 1];

                // Append server join line after client connects, then emit client level finalize
                var serverLog = Path.Combine(Path.GetDirectoryName(spec.LogDirectory)!, "server-logs", "server-main.log");
                File.AppendAllText(serverLog, "\n1.1.2026 12:00:04 [Notification] Tester 127.0.0.1:50000 joins.\n");
                File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"), """
                    1.1.2026 12:00:03 [Notification] Mods, sorted by dependency: game, survival, mpmod
                    1.1.2026 12:00:05 [Notification] Received level finalize
                    """);
                clientSignal = monitor(new SmokeMonitorContext("Received level finalize", ""));
                return new SmokeProcessResult(0, false, clientSignal == SmokeSignal.TerminateClientWindow, "", "");
            }
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer", KeepLogs: false));

        Assert.Equal(["server", "client"], seenModes);
        Assert.Equal($"127.0.0.1:{serverPort}", clientConnect);
        Assert.Equal(SmokeSignal.TerminateClientWindow, clientSignal);
        Assert.Equal(SmokeSignal.SendServerStop, serverSignal);
        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, report.Outcome);
        Assert.NotNull(report.LogReport);
        Assert.NotNull(report.ClientLogReport);
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_ServerFailsEarly_DoesNotLaunchClient()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpfail", "Content", "Universal");
        int callCount = 0;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            callCount++;
            File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"),
                "1.1.2026 12:00:00 [Fatal] Server crashed during startup\n");
            monitor(new SmokeMonitorContext("Server crashed", ""));
            return new SmokeProcessResult(1, false, false, "", "fatal crash");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer"));

        Assert.Equal(1, callCount);
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, report.Outcome);
        Assert.Null(report.ClientLogReport);
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_ClientAuthRequired_TearsDownServerCleanly()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpauth", "Content", "Universal");
        SmokeSignal? serverSignal = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"),
                    "1.1.2026 12:00:01 [Notification] Dedicated Server now running\n");
                serverSignal = monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, serverSignal == SmokeSignal.SendServerStop, "", "");
            }

            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"),
                "1.1.2026 12:00:02 [Warning] Cached session key is invalid, require login\n");
            var sig = monitor(new SmokeMonitorContext("Cached session key is invalid, require login", ""));
            Assert.Equal(SmokeSignal.TerminateClientWindow, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer"));

        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.ClientAuthRequired, report.Outcome);
        Assert.Equal(SmokeSignal.SendServerStop, serverSignal);
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_FailsOnClientTargetModError()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpcerr", "Content", "Universal");

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                    1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, mpcerr
                    1.1.2026 12:00:01 [Event] Dedicated Server now running
                    """);
                monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, true, "", "");
            }

            var serverLog = Path.Combine(Path.GetDirectoryName(spec.LogDirectory)!, "server-logs", "server-main.log");
            File.AppendAllText(serverLog, "\n1.1.2026 12:00:02 [Notification] Tester 127.0.0.1:50001 joins.\n");
            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"), """
                1.1.2026 12:00:02 [Notification] Mods, sorted by dependency: game, survival, mpcerr
                1.1.2026 12:00:02 [Error] [mpcerr] Client handler blew up
                1.1.2026 12:00:03 [Notification] Received level finalize
                """);
            monitor(new SmokeMonitorContext("Received level finalize", ""));
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer"));

        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, report.Outcome);
        Assert.Contains("mpcerr", report.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_FailsWhenServerNeverSeesPlayerJoin()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpnojoin", "Content", "Universal");
        SmokeSignal? clientSignal = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                    1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, mpnojoin
                    1.1.2026 12:00:01 [Event] Dedicated Server now running
                    """);
                monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, true, "", "");
            }

            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"), """
                1.1.2026 12:00:02 [Notification] Mods, sorted by dependency: game, survival, mpnojoin
                1.1.2026 12:00:03 [Notification] Received level finalize
                """);
            clientSignal = monitor(new SmokeMonitorContext("Received level finalize", ""));
            return new SmokeProcessResult(0, false, false, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer"));

        Assert.Equal(SmokeSignal.Continue, clientSignal);
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, report.Outcome);
    }

    [Fact]
    public void RunSmokeTest_MultiplayerMode_FailsWhenClientNeverFinalizes()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpnofin", "Content", "Universal");

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                    1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, mpnofin
                    1.1.2026 12:00:01 [Event] Dedicated Server now running
                    """);
                monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, true, "", "");
            }

            var serverLog = Path.Combine(Path.GetDirectoryName(spec.LogDirectory)!, "server-logs", "server-main.log");
            File.AppendAllText(serverLog, "\n1.1.2026 12:00:02 [Notification] Tester 127.0.0.1:50002 joins.\n");
            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"),
                "1.1.2026 12:00:02 [Notification] Mods, sorted by dependency: game, survival, mpnofin\n");
            monitor(new SmokeMonitorContext("Connecting...", ""));
            return new SmokeProcessResult(0, false, false, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer"));

        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.CrashedOrFailed, report.Outcome);
    }

    [Fact]
    public void ParseServerCommands_SplitsNewlinesAndSemicolons_TrimsAndSkipsBlank()
    {
        Assert.Empty(SandboxSmokeRunnerService.ParseServerCommands(null));
        Assert.Empty(SandboxSmokeRunnerService.ParseServerCommands("   ; \r\n "));

        var parsed = SandboxSmokeRunnerService.ParseServerCommands(" /time set day ; \n /weather setpattern rain\r\n; /stats ");
        Assert.Equal(["/time set day", "/weather setpattern rain", "/stats"], parsed);
    }

    [Fact]
    public void RunSmokeTest_RejectsServerCommands_InClientMode()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("cmdclient", "Content", "Client");
        bool invoked = false;
        var fake = new FakeProcessRunner((_, _) =>
        {
            invoked = true;
            return new SmokeProcessResult(0, false, false, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", ServerCommands: ["/time set day"])));

        Assert.False(invoked);
        Assert.Contains("serverCommands", ex.Message);
        Assert.Contains("vs_debug_session", ex.Message);
    }

    [Fact]
    public void RunSmokeTest_ServerMode_DispatchesServerCommandsOnce_DwellsAndStops()
    {
        var modDir = CreateModDir("cmdsrv", "Content", "Universal");
        var sentCommands = new List<string>();
        var signals = new List<SmokeSignal>();
        SmokeProcessSpec? capturedSpec = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            capturedSpec = spec;
            var mainLog = Path.Combine(spec.LogDirectory, "server-main.log");
            File.WriteAllText(mainLog, """
                1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, cmdsrv
                1.1.2026 12:00:02 [Event] Dedicated Server now running on 127.0.0.1!
                """);

            // First poll: readiness triggers command dispatch and dwells for commandWaitSeconds (1s)
            signals.Add(monitor(new SmokeMonitorContext("Dedicated Server now running", "", cmd => sentCommands.Add(cmd))));
            // Second poll immediately: still dwelling, must not re-dispatch
            signals.Add(monitor(new SmokeMonitorContext("Time set to day", "   ", cmd => sentCommands.Add(cmd))));
            // Wait past dwell window, then emit long output to verify bounded excerpt
            Thread.Sleep(1100);
            signals.Add(monitor(new SmokeMonitorContext(new string('A', 9000), "", cmd => sentCommands.Add(cmd))));
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(
            modDir,
            Mode: "server",
            ServerCommands: ["/time set day", "  ", "/weather setpattern rain"],
            CommandWaitSeconds: 1,
            KeepOpen: false));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.True(capturedSpec!.IsHeadlessServer);
        Assert.False(capturedSpec!.GracefulStopOnTimeout);
        Assert.Equal(["/time set day", "/weather setpattern rain"], sentCommands);
        Assert.Equal(["/time set day", "/weather setpattern rain"], report.ExecutedCommands);
        Assert.Equal([SmokeSignal.Continue, SmokeSignal.Continue, SmokeSignal.SendServerStop], signals);
        Assert.NotNull(report.CommandOutputExcerpt);
        Assert.Contains("Time set to day", report.CommandOutputExcerpt!);
        Assert.InRange(report.CommandOutputExcerpt!.Length, 100, 8_192);
        Assert.DoesNotContain("keepOpen", report.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_ServerMode_SingleCommandAndNegativeWait_DispatchesWithoutDwelling()
    {
        var modDir = CreateModDir("cmdone", "Content", "Universal");
        var sentCommands = new List<string>();
        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, cmdone
                1.1.2026 12:00:02 [Event] Dedicated Server now running
                """);
            var sig = monitor(new SmokeMonitorContext("Dedicated Server now running", "", cmd => sentCommands.Add(cmd)));
            Assert.Equal(SmokeSignal.SendServerStop, sig);
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "server", ServerCommands: ["/help"], CommandWaitSeconds: -5));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(["/help"], sentCommands);
        Assert.Equal(["/help"], report.ExecutedCommands);
        Assert.Null(report.CommandOutputExcerpt);
    }

    [Fact]
    public void CommandHelpers_ShouldDwell_AppendBounded_AndGetFileLength_HandleBoundaries()
    {
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(SandboxSmokeRunnerService.ShouldDwellForCommands(false, 5, now, now));
        Assert.False(SandboxSmokeRunnerService.ShouldDwellForCommands(true, 0, now, now));
        Assert.False(SandboxSmokeRunnerService.ShouldDwellForCommands(true, 2, null, now));
        Assert.True(SandboxSmokeRunnerService.ShouldDwellForCommands(true, 1, now.AddMilliseconds(-999), now));
        Assert.False(SandboxSmokeRunnerService.ShouldDwellForCommands(true, 1, now.AddSeconds(-1), now));

        var sb = new System.Text.StringBuilder();
        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "   ");
        Assert.Equal(0, sb.Length);

        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "first");
        Assert.Equal("first", sb.ToString());

        sb.Clear();
        sb.Append('a');
        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "b");
        Assert.Equal("a" + Environment.NewLine + "b", sb.ToString());

        sb.Clear();
        sb.Append(new string('x', 8_192));
        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "overflow");
        Assert.Equal(8_192, sb.Length);

        var sepLen = Environment.NewLine.Length;
        sb.Clear();
        sb.Append(new string('x', 8_192 - sepLen));
        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "no_room");
        Assert.Equal(8_192 - sepLen, sb.Length);

        sb.Clear();
        sb.Append(new string('x', 8_192 - sepLen - 2));
        SandboxSmokeRunnerService.AppendBoundedCommandOutput(sb, "abcdef");
        Assert.Equal(8_192, sb.Length);
        Assert.EndsWith(Environment.NewLine + "ab", sb.ToString());

        Assert.Equal(0, SandboxSmokeRunnerService.GetFileLengthSafe(Path.Combine(_tempRoot, "missing_log.txt")));
    }

    [Theory]
    [InlineData("server", "Universal", true)]
    [InlineData("server", "Universal", false)]
    [InlineData("client", "Client", true)]
    [InlineData("client", "Client", false)]
    public void RunSmokeTest_KeepOpen_SuppressesAutoStop_AndSetsGracefulStopOnTimeout(string mode, string side, bool timedOut)
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir($"keepopen_{mode}", "Content", side);
        SmokeProcessSpec? capturedSpec = null;
        SmokeSignal? signal = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            capturedSpec = spec;
            var logName = mode == "server" ? "server-main.log" : "client-main.log";
            var readyLine = mode == "server"
                ? "1.1.2026 12:00:02 [Event] Dedicated Server now running"
                : "1.1.2026 12:00:02 [Notification] Received level finalize";
            File.WriteAllText(Path.Combine(spec.LogDirectory, logName), $"""
                1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, keepopen_{mode}
                {readyLine}
                """);
            signal = monitor(new SmokeMonitorContext(readyLine, ""));
            return new SmokeProcessResult(0, timedOut, timedOut, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(
            modDir,
            Mode: mode,
            TimeoutSeconds: 45,
            KeepOpen: true,
            CommandWaitSeconds: 0));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, report.Outcome);
        Assert.Equal(mode == "server", capturedSpec!.IsHeadlessServer);
        Assert.True(capturedSpec!.GracefulStopOnTimeout);
        Assert.Equal(SmokeSignal.Continue, signal);
        Assert.Contains(timedOut ? "keepOpen bounded timeout reached at 45s" : "keepOpen ended after manual close", report.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_KeepOpen_WhenNotReady_StillReportsTimeoutOrFailure()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("keepopen_fail", "Content", "Universal");
        var fake = new FakeProcessRunner((_, _) => new SmokeProcessResult(1, true, false, "", "boom"));
        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);

        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "server", KeepOpen: true, TimeoutSeconds: 15));
        Assert.False(report.IsSuccess);
        Assert.Equal(SmokeOutcome.TimedOut, report.Outcome);
        Assert.DoesNotContain("keepOpen", report.SummaryMessage);

        var mpFake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), "1.1.2026 12:00:00 [Event] Dedicated Server now running\n");
                monitor(new SmokeMonitorContext("Dedicated Server now running", ""));
                return new SmokeProcessResult(0, false, true, "", "");
            }
            return new SmokeProcessResult(1, true, false, "", "client timed out");
        });
        var mpRunner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), mpFake);
        var mpReport = mpRunner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "multiplayer", KeepOpen: true, TimeoutSeconds: 15));
        Assert.False(mpReport.IsSuccess);
        Assert.Equal(SmokeOutcome.TimedOut, mpReport.Outcome);
        Assert.DoesNotContain("keepOpen", mpReport.SummaryMessage);
    }

    [Fact]
    public void RunSmokeTest_Multiplayer_DispatchesServerCommandsAfterJoin_AndRespectsKeepOpen()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("mpcmd", "Content", "Universal");
        var sentCommands = new List<string>();
        var clientSignals = new List<SmokeSignal>();
        SmokeProcessSpec? serverSpecCaptured = null;
        SmokeProcessSpec? clientSpecCaptured = null;

        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            if (spec.IsHeadlessServer)
            {
                serverSpecCaptured = spec;
                File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                    1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, mpcmd
                    1.1.2026 12:00:02 [Event] Dedicated Server now running on 127.0.0.1!
                    """);
                monitor(new SmokeMonitorContext("Dedicated Server now running", "", cmd => sentCommands.Add(cmd)));
                return new SmokeProcessResult(0, false, true, "", "");
            }

            clientSpecCaptured = spec;
            var serverLog = Path.Combine(Path.GetDirectoryName(spec.LogDirectory)!, "server-logs", "server-main.log");
            File.AppendAllText(serverLog, "\n1.1.2026 12:00:03 [Notification] Tester 127.0.0.1:50003 joins.\n");
            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"), """
                1.1.2026 12:00:03 [Notification] Mods, sorted by dependency: game, survival, mpcmd
                1.1.2026 12:00:04 [Notification] Received level finalize
                """);

            clientSignals.Add(monitor(new SmokeMonitorContext("Received level finalize", "")));
            File.AppendAllText(serverLog, "1.1.2026 12:00:05 [Notification] Ok, time set to day\n");
            clientSignals.Add(monitor(new SmokeMonitorContext("Idle", "")));
            return new SmokeProcessResult(0, true, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(
            modDir,
            Mode: "multiplayer",
            ServerCommands: ["/time set day"],
            CommandWaitSeconds: 0,
            KeepOpen: true,
            TimeoutSeconds: 60));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.True(serverSpecCaptured!.GracefulStopOnTimeout);
        Assert.True(clientSpecCaptured!.GracefulStopOnTimeout);
        Assert.Equal(["/time set day"], sentCommands);
        Assert.Equal(["/time set day"], report.ExecutedCommands);
        Assert.All(clientSignals, s => Assert.Equal(SmokeSignal.Continue, s));
        Assert.Contains("Ok, time set to day", report.CommandOutputExcerpt!);
        Assert.Contains("keepOpen bounded timeout reached at 60s", report.SummaryMessage);
    }

    [Fact]
    public void SmokeTools_FormatsExecutedCommandsAndExcerpt()
    {
        var modDir = CreateModDir("toolcmd", "Content", "Universal");
        var sent = new List<string>();
        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            File.WriteAllText(Path.Combine(spec.LogDirectory, "server-main.log"), """
                1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, toolcmd
                1.1.2026 12:00:02 [Event] Dedicated Server now running
                """);
            monitor(new SmokeMonitorContext("Dedicated Server now running", "", cmd => sent.Add(cmd)));
            monitor(new SmokeMonitorContext("Current time: 12:00", ""));
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var tools = new SmokeTools(new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake));
        var output = tools.RunSmokeTest(
            modPath: modDir,
            mode: "server",
            serverCommands: "/time get",
            commandWaitSeconds: 0,
            keepOpen: false);

        Assert.Equal(["/time get"], sent);
        Assert.Contains("## Server Commands", output);
        Assert.Contains("`/time get`", output);
        Assert.Contains("Current time: 12:00", output);

        var noCmdOutput = tools.RunSmokeTest(modPath: modDir, mode: "server", serverCommands: null, commandWaitSeconds: 0);
        Assert.DoesNotContain("## Server Commands", noCmdOutput);
    }

    [Fact]
    public void SystemSmokeProcessRunner_SendsAtomicStdinLine_AndGracefulStopsOnTimeout()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var logDir = Path.Combine(_tempRoot, "sysrunner_logs");
        Directory.CreateDirectory(logDir);

        var runner = new SystemSmokeProcessRunner();
        bool sent = false;
        var script = "$l = [Console]::ReadLine(); if ($l -eq '/echo hi') { [Console]::WriteLine('ECHO:' + $l); } while ($true) { $s = [Console]::ReadLine(); if ($s -eq '/stop') { [Console]::WriteLine('STOPPED'); exit 0 } }";
        var spec = new SmokeProcessSpec(
            FileName: "powershell.exe",
            WorkingDirectory: _tempRoot,
            Arguments: ["-NoProfile", "-Command", script],
            LogDirectory: logDir,
            PrimaryLogFileName: "server-main.log",
            TimeoutSeconds: 10,
            GracefulShutdownSeconds: 5,
            IsHeadlessServer: true,
            GracefulStopOnTimeout: true);

        var result = runner.Run(spec, ctx =>
        {
            if (!sent && ctx.SendStdinLine is not null)
            {
                sent = true;
                ctx.SendStdinLine("   \r\n");
                ctx.SendStdinLine("/echo hi\r\n");
            }
            return SmokeSignal.Continue;
        });

        Assert.True(sent);
        Assert.True(result.TimedOut);
        Assert.True(result.StopSignalSent);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("ECHO:/echo hi", result.StdOut);
        Assert.Contains("STOPPED", result.StdOut);

        var hardKillSpec = spec with { GracefulStopOnTimeout = false };
        var hardKillResult = runner.Run(hardKillSpec, _ => SmokeSignal.Continue);
        Assert.True(hardKillResult.TimedOut);
        Assert.False(hardKillResult.StopSignalSent);
    }

    [Fact]
    public void RunSmokeTest_ClientMode_AllowsServerOnlyModDisabledOnClientSide()
    {
        EnsureFakeClientSession();
        var modDir = CreateModDir("srvonly", "Content", "Server");
        var fake = new FakeProcessRunner((spec, monitor) =>
        {
            File.WriteAllText(Path.Combine(spec.LogDirectory, "client-main.log"), """
                1.1.2026 12:00:00 [Notification] Mods, sorted by dependency: game, survival, srvonly
                1.1.2026 12:00:01 [Warning] Mod srvonly will not be loaded because its side is Server, not Client
                1.1.2026 12:00:03 [Notification] Received level finalize
                """);
            monitor(new SmokeMonitorContext("Received level finalize", ""));
            return new SmokeProcessResult(0, false, true, "", "");
        });

        var runner = new SandboxSmokeRunnerService(_registry, new LogAnalyzerService(), fake);
        var report = runner.RunSmokeTest(new SmokeRunRequest(modDir, Mode: "client", KeepLogs: false));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(SmokeOutcome.Completed, report.Outcome);
    }

    private void EnsureFakeClientSession()
    {
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        File.WriteAllText(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"), "{}");
    }

    private string CreateModDir(string modId, string type, string side)
    {
        var dir = Path.Combine(_tempRoot, "mod_" + modId + "_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), $$"""
            {
              "type": "{{type}}",
              "modid": "{{modId}}",
              "name": "{{modId}}",
              "version": "1.0.0",
              "side": "{{side}}"
            }
            """);
        return dir;
    }

    private sealed class FakeProcessRunner : ISmokeProcessRunner
    {
        private readonly Func<SmokeProcessSpec, Func<SmokeMonitorContext, SmokeSignal>, SmokeProcessResult> _handler;

        public FakeProcessRunner(Func<SmokeProcessSpec, Func<SmokeMonitorContext, SmokeSignal>, SmokeProcessResult> handler)
        {
            _handler = handler;
        }

        public SmokeProcessResult Run(SmokeProcessSpec spec, Func<SmokeMonitorContext, SmokeSignal> monitor) =>
            _handler(spec, monitor);
    }
}
