using VSModToolkit.Core.Logging;

namespace VSModToolkit.Tests;

public sealed class LogAnalyzerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly LogAnalyzerService _analyzer = new();

    public LogAnalyzerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_logs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void AnalyzeLogs_ParsesDirectory_SkipsArchive_ExtractsMetadataAndMilestones()
    {
        var serverMain = """
            14.12.2026 00:35:01 [Notification] Server logger started.
            14.12.2026 00:35:01 [Notification] Game Version: 1.23.0-pre.3 (Unstable)
            14.12.2026 00:35:03 [Notification] Mods, sorted by dependency: game, creative, survival, mymod, clienthud, othermod
            14.12.2026 00:35:03 [Notification] Mod clienthud is disabled because it is not compatible with the current side (Server)
            14.12.2026 00:35:08 [Notification] JsonPatch Loader: 12 patches applied, 1 files not found, unmet conditions on 2 patches, had errors on 1 patches
            14.12.2026 00:35:09 [Notification] Tags registries are now locked.
            14.12.2026 00:35:10 [Event] Server assets loaded, parsed, registered and finalized
            14.12.2026 00:35:15 [Event] Dedicated Server now running on Port 42421 and ip 127.0.0.1!
            """;
        File.WriteAllText(Path.Combine(_tempDir, "server-main.log"), serverMain);

        var archiveDir = Path.Combine(_tempDir, "Archive", "2026-12-13_10_00_00");
        Directory.CreateDirectory(archiveDir);
        File.WriteAllText(
            Path.Combine(archiveDir, "server-main.log"),
            "13.12.2026 10:00:00 [Error] [mymod] Old archived error that must be ignored");

        var report = _analyzer.AnalyzeLogs(_tempDir, targetModId: "mymod");

        Assert.Single(report.FilesParsed);
        Assert.Equal("server-main.log", report.FilesParsed[0]);
        Assert.Equal("1.23.0-pre.3 (Unstable)", report.GameVersion);
        Assert.Contains("mymod", report.LoadedModIds);
        Assert.Contains("othermod", report.LoadedModIds);
        Assert.Single(report.DisabledMods);
        Assert.Equal("clienthud", report.DisabledMods[0].ModId);
        Assert.Equal("Server", report.DisabledMods[0].Side);
        Assert.NotNull(report.PatchSummary);
        Assert.Equal(12, report.PatchSummary!.Applied);
        Assert.Equal(1, report.PatchSummary.NotFound);
        Assert.Equal(2, report.PatchSummary.UnmetConditions);
        Assert.Equal(1, report.PatchSummary.Errors);
        Assert.True(report.Milestones.TagsRegistriesLocked);
        Assert.True(report.Milestones.ServerAssetsFinalized);
        Assert.True(report.Milestones.ServerRunning);
        Assert.False(report.Milestones.ClientLevelFinalized);
        Assert.Equal(0, report.TargetModErrorCount);
        Assert.Equal(0, report.TotalErrorCount);
    }

    [Fact]
    public void AnalyzeLogs_CoalescesTwoPartModException_AndSeparatesTargetFromBackground()
    {
        var logFile = Path.Combine(_tempDir, "server-main.log");
        var content = """
            14.12.2026 00:35:03 [Notification] Mods, sorted by dependency: game, survival, mymod, patchbrokenmod, otherpackmod
            14.12.2026 00:35:04 [Error] [mymod] An exception was thrown when trying to start the mod:
            14.12.2026 00:35:04 [Error] [mymod] System.NullReferenceException: Object reference not set to an instance of an object.
               at MyMod.Systems.MainSystem.StartServerSide(ICoreServerAPI api)
               at Vintagestory.Common.ModLoader.TryRunModPhase(...)
            14.12.2026 00:35:05 [Error] Patch 0 (target: game:itemtypes/resource/stone.json) in patchbrokenmod:patches/stone.json failed because supplied path /foo/bar is invalid: Path not found
            14.12.2026 00:35:06 [Error] Failed loading patches file patchbrokenmod:patches/bad.json:
            14.12.2026 00:35:06 [Error] Newtonsoft.Json.JsonReaderException: Unexpected character encountered
               at Newtonsoft.Json.JsonTextReader.ParseValue()
            14.12.2026 00:35:07 [Warning] Unable to find texture for block mycontentmod:block/missing
            14.12.2026 00:35:08 [Error] Unhandled exception in tick: System.InvalidOperationException: Boom
               at OtherPackMod.Systems.PackSystem.OnTick(Single dt)
            """;
        File.WriteAllText(logFile, content);

        var report = _analyzer.AnalyzeLogs(logFile, targetModId: "mymod");

        // 4 logical errors (mymod coalesced, patchbrokenmod path error, patchbrokenmod load coalesced, otherpackmod stack trace)
        Assert.Equal(4, report.TotalErrorCount);
        Assert.Equal(1, report.TargetModErrorCount);
        Assert.Equal(3, report.BackgroundErrorCount);
        Assert.Equal(1, report.TotalWarningCount);

        var myModFinding = Assert.Single(report.Findings, f => f.IsTargetMod);
        Assert.Equal("mymod", myModFinding.AttributedModId);
        Assert.Equal("MOD-LOAD-COMPILE", myModFinding.Category);
        Assert.Contains("NullReferenceException", myModFinding.Message);

        var patchFindings = report.Findings.Where(f => f.AttributedModId == "patchbrokenmod").ToList();
        Assert.Equal(2, patchFindings.Count);
        Assert.All(patchFindings, f => Assert.Equal("JSON-PATCH", f.Category));

        var missingAsset = Assert.Single(report.Findings, f => f.Category == "MISSING-ASSET");
        Assert.Equal("mycontentmod", missingAsset.AttributedModId);

        var stackMatch = Assert.Single(report.Findings, f => f.AttributedModId == "otherpackmod");
        Assert.Equal(LogFindingSeverity.Error, stackMatch.Severity);
    }

    [Fact]
    public void AnalyzeLogs_ParsesCrashLog_AndAttributesHarmonyAndSideLoadErrors()
    {
        var crashContent = """
            Game Version: 1.23.0-pre.3
            14.12.2026 00:40:00: Critical error occurred in the following mod: harmonybugmod@1.0.0
            Loaded Mods: game@1.23.0-pre.3, harmonybugmod@1.0.0
            Involved Harmony IDs: com.author.harmonybugmod
            System.TypeLoadException: Could not load type 'OpenTK.Graphics.OpenGL.GL' from assembly 'OpenTK.Graphics'
               at HarmonyBugMod.ClientHook.Patch()
            """;
        File.WriteAllText(Path.Combine(_tempDir, "server-crash.log"), crashContent);

        var mainContent = """
            14.12.2026 00:39:58 [Notification] Mods, sorted by dependency: game, harmonybugmod
            14.12.2026 00:39:59 [Error] [harmonybugmod_1.0.0.zip] Exception thrown when attempting to retrieve all types of the assembly HarmonyBugMod. Loader exceptions:
            14.12.2026 00:39:59 [Error] [harmonybugmod_1.0.0.zip] System.IO.FileNotFoundException: Could not load file or assembly 'Cairo, Version=1.0.0.0'
            """;
        File.WriteAllText(Path.Combine(_tempDir, "server-main.log"), mainContent);

        var report = _analyzer.AnalyzeLogs(_tempDir, targetModId: "harmonybugmod");

        Assert.Equal(1, report.CrashCount);
        Assert.Equal(2, report.TargetModErrorCount);
        Assert.Contains(report.Findings, f => f.Severity == LogFindingSeverity.Fatal && f.Category == "CRASH" && f.AttributedModId == "harmonybugmod");
        Assert.Contains(report.Findings, f => f.Category == "1.23-SIDE-LOAD" && f.AttributedModId == "harmonybugmod");
    }

    [Fact]
    public void AnalyzeLogs_DetectsClientAuthRequiredAndLevelFinalizeMilestones()
    {
        var clientMain = """
            14.12.2026 00:45:00 [Notification] Client logger started.
            14.12.2026 00:45:01 [Notification] Cached session key is invalid, require login
            """;
        File.WriteAllText(Path.Combine(_tempDir, "client-main.log"), clientMain);

        var report = _analyzer.AnalyzeLogs(_tempDir);
        Assert.True(report.Milestones.ClientLoginRequired);
        Assert.False(report.Milestones.ClientLevelFinalized);

        File.WriteAllText(Path.Combine(_tempDir, "client-main.log"),
            "14.12.2026 00:46:00 [Notification] Received level finalize\n");
        var report2 = _analyzer.AnalyzeLogs(_tempDir);
        Assert.True(report2.Milestones.ClientLevelFinalized);
        Assert.False(report2.Milestones.ClientLoginRequired);
    }

    [Fact]
    public void AnalyzeLogs_ThrowsOnMissingPath()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _analyzer.AnalyzeLogs(Path.Combine(_tempDir, "nonexistent")));
    }

    [Fact]
    public void AnalyzeLogs_DeduplicatesMirroredMainAndDebugLogs_AndCoalescesAcrossDebugLines()
    {
        var mainLog = """
            14.12.2026 00:55:00 [Notification] Mods, sorted by dependency: game, survival, mymod
            14.12.2026 00:55:01 [Error] [mymod] An exception was thrown when trying to start the mod:
            14.12.2026 00:55:01 [Error] [mymod] System.InvalidOperationException: Boom
               at MyMod.Main.Start()
            """;
        var debugLog = """
            14.12.2026 00:55:00 [Notification] Mods, sorted by dependency: game, survival, mymod
            14.12.2026 00:55:01 [Error] [mymod] An exception was thrown when trying to start the mod:
            14.12.2026 00:55:01.100 [VerboseDebug] Interleaved debug trace
            14.12.2026 00:55:01 [Error] [mymod] System.InvalidOperationException: Boom
               at MyMod.Main.Start()
            """;
        File.WriteAllText(Path.Combine(_tempDir, "server-main.log"), mainLog);
        File.WriteAllText(Path.Combine(_tempDir, "server-debug.log"), debugLog);

        var report = _analyzer.AnalyzeLogs(_tempDir, targetModId: "mymod");
        Assert.Equal(1, report.TotalErrorCount);
        Assert.Equal(1, report.TargetModErrorCount);
    }

    [Fact]
    public void AnalyzeLogs_AvoidsFalseAttributionOnPortUrlSubsystemTags_AndUsesTwoPassStackAndMultiModCrash()
    {
        var mainLog = """
            14.12.2026 00:56:00 [Notification] Mods, sorted by dependency: game, survival, mod, mod.extra, mytargetmod
            14.12.2026 00:56:01 [Error] [WorldGen] Failed connecting to localhost:8080 at line:42
               at SixLabors.ImageSharp.Decoder.Decode()
               at MyTargetMod.World.GenSystem.Run()
            14.12.2026 00:56:02 [Error] [mod.extra_1.0.0.zip] Failed to init
            """;
        var crashLog = """
            Game Version: 1.23.0-pre.3
            14.12.2026 00:56:05: Critical error occurred in the following mods: game@1.23.0, mytargetmod@1.0.0
            Loaded Mods: game@1.23.0, mytargetmod@1.0.0
            System.Exception: Crash
            """;
        File.WriteAllText(Path.Combine(_tempDir, "server-main.log"), mainLog);
        File.WriteAllText(Path.Combine(_tempDir, "server-crash.log"), crashLog);

        var report = _analyzer.AnalyzeLogs(_tempDir, targetModId: "mytargetmod");

        var worldGenErr = Assert.Single(report.Findings, f => f.Message.Contains("localhost:8080"));
        Assert.Equal("mytargetmod", worldGenErr.AttributedModId);
        Assert.True(worldGenErr.IsTargetMod);

        var prefixErr = Assert.Single(report.Findings, f => f.Message.Contains("Failed to init"));
        Assert.Equal("mod.extra", prefixErr.AttributedModId);

        var crashErr = Assert.Single(report.Findings, f => f.Category == "CRASH");
        Assert.Equal("mytargetmod", crashErr.AttributedModId);
        Assert.True(crashErr.IsTargetMod);
    }

    [Fact]
    public void AnalyzeLogs_ParsesSingularPatchSummary_AndStreamsInterleavedDebugLogs()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("15.12.2026 00:15:00 [Notification] Mods, sorted by dependency: game, survival, mymod");
        sb.AppendLine("15.12.2026 00:15:01 [Notification] JsonPatch Loader: Nothing seem to have broken. 1 patch applied, 1 file not found, unmet conditions on 1 patch, had errors on 1 patch");
        sb.AppendLine("15.12.2026 00:15:02 [Error] [mymod] Failed to initialize:");
        for (int i = 0; i < 2000; i++)
        {
            sb.AppendLine($"15.12.2026 00:15:02.100 [VerboseDebug] Noisy debug line {i}");
        }
        sb.AppendLine("15.12.2026 00:15:02 [Error] [mymod] System.Exception: Boom");
        sb.AppendLine("   at MyMod.System.Run()");
        sb.AppendLine("15.12.2026 00:15:03 [Notification] Server validation response: Bad");
        File.WriteAllText(Path.Combine(_tempDir, "server-debug.log"), sb.ToString());

        var report = _analyzer.AnalyzeLogs(_tempDir, targetModId: "mymod");
        Assert.NotNull(report.PatchSummary);
        Assert.Equal(1, report.PatchSummary!.Applied);
        Assert.Equal(1, report.PatchSummary.NotFound);
        Assert.Equal(1, report.PatchSummary.UnmetConditions);
        Assert.Equal(1, report.PatchSummary.Errors);
        Assert.Equal(1, report.TargetModErrorCount);
        Assert.True(report.Milestones.ClientLoginRequired);
    }

    [Fact]
    public void AnalyzeLogs_CoversAttributionEdgeCases_WarningsFlag_AndCrashHarmony()
    {
        var mainLog = new System.Text.StringBuilder();
        mainLog.AppendLine("15.12.2026 00:20:00 [Notification] Mods, sorted by dependency: game, survival, alphamod, beta-mod");
        // Warning entry excluded when includeWarnings: false
        mainLog.AppendLine("15.12.2026 00:20:01 [Warning] [alphamod] Benign warning");
        // Mod logger prefix with .dll and .cs extensions
        mainLog.AppendLine("15.12.2026 00:20:02 [Error] [alphamod.dll] Failed in dll");
        mainLog.AppendLine("15.12.2026 00:20:03 [Error] [beta-mod.cs] Failed in cs");
        // Two-part error with HarmonyLib / ProtoBuf payload
        mainLog.AppendLine("15.12.2026 00:20:04 [Error] [alphamod] An exception was thrown when trying to start the mod:");
        mainLog.AppendLine("15.12.2026 00:20:04 [Error] [alphamod] HarmonyLib.HarmonyException: Bad patch");
        // Namespace fuzzy alphanumeric match (BetaMod -> beta-mod)
        mainLog.AppendLine("15.12.2026 00:20:05 [Error] Unexpected failure in tick");
        mainLog.AppendLine("   at BetaMod.Systems.TickSystem.Step()");
        // Asset domain attribution (not vanilla 'game')
        mainLog.AppendLine("15.12.2026 00:20:06 [Error] Asset not found: alphamod:shapes/missing.json");
        // Side-load error with 1.23 token
        mainLog.AppendLine("15.12.2026 00:20:07 [Error] ReflectionTypeLoadException referencing OpenTK.Mathematics");
        // Very long message > 450 chars triggers SummarizeMessage truncation
        mainLog.AppendLine("15.12.2026 00:20:08 [Error] [alphamod] " + new string('x', 460));
        // Crash file attributed strictly via Involved Harmony IDs (no Critical error mod line)
        var crashLog = """
            Game Version: 1.23.0-pre.3
            Loaded Mods: game@1.23.0, alphamod@1.0.0, beta-mod@1.0.0
            Involved Harmony IDs: com.author.alphamod.patches
            System.InvalidOperationException: Crash via harmony id
            """;
        // Include disabled mod with includeWarnings: false
        mainLog.AppendLine("15.12.2026 00:20:09 [Notification] Mod alphamod is disabled because it is not compatible with the current side (Server)");
        File.WriteAllText(Path.Combine(_tempDir, "server-main.log"), mainLog.ToString());
        File.WriteAllText(Path.Combine(_tempDir, "server-crash.log"), crashLog);

        var noWarn = _analyzer.AnalyzeLogs(_tempDir, targetModId: "alphamod", includeWarnings: false);
        Assert.Equal(0, noWarn.TotalWarningCount);
        Assert.DoesNotContain(noWarn.Findings, f => f.Severity == LogFindingSeverity.Warning);
        Assert.Contains(noWarn.Findings, f => f.Category == "CRASH" && f.AttributedModId == "alphamod");
        Assert.Contains(noWarn.Findings, f => f.Message.Contains("Failed in dll") && f.AttributedModId == "alphamod");
        Assert.Contains(noWarn.Findings, f => f.Message.Contains("Failed in cs") && f.AttributedModId == "beta-mod");
        Assert.Contains(noWarn.Findings, f => f.Message.Contains("HarmonyException") && f.AttributedModId == "alphamod");
        Assert.Contains(noWarn.Findings, f => f.Message.Contains("Unexpected failure") && f.AttributedModId == "beta-mod");
        Assert.Contains(noWarn.Findings, f => f.Message.Contains("shapes/missing.json") && f.AttributedModId == "alphamod");
        Assert.Contains(noWarn.Findings, f => f.Category == "1.23-SIDE-LOAD");
        Assert.Contains(noWarn.Findings, f => f.Message.EndsWith("...", StringComparison.Ordinal));

        var withWarn = _analyzer.AnalyzeLogs(_tempDir, targetModId: "alphamod", includeWarnings: true);
        Assert.True(withWarn.TotalWarningCount >= 2);
        Assert.Contains(withWarn.Findings, f => f.Severity == LogFindingSeverity.Warning && f.Message.Contains("Benign warning"));
    }

    [Fact]
    public void FindMatchingLines_AndLogToolsPattern_SupportsRegexSubstringAndCap()
    {
        var logFile = Path.Combine(_tempDir, "server-main.log");
        File.WriteAllText(logFile, """
            15.12.2026 00:20:00 [Notification] [wildwildcrops] Boot step 1
            15.12.2026 00:20:01 [Notification] unrelated line
            15.12.2026 00:20:02 [Notification] [wildwildcrops] SELFTEST ok
            15.12.2026 00:20:03 [Notification] [wildwildcrops] SELFTEST line 2
            """);

        // Invalid regex falls back to case-insensitive substring matching
        var literal = _analyzer.FindMatchingLines(logFile, "wildwildcrops]", maxLines: 2);
        Assert.Equal(2, literal.Count);
        Assert.Equal(1, literal[0].Line);
        Assert.Contains("Boot step 1", literal[0].Text);

        Assert.Empty(_analyzer.FindMatchingLines("", "SELFTEST"));
        Assert.Empty(_analyzer.FindMatchingLines(logFile, ""));
        Assert.Empty(_analyzer.FindMatchingLines(logFile, "SELFTEST", maxLines: 0));

        // Multi-file cap stops scanning once maxLines reached
        var secondLog = Path.Combine(_tempDir, "server-debug.log");
        File.WriteAllText(secondLog, "15.12.2026 00:20:04 [Notification] SELFTEST extra\n");
        var cappedMulti = _analyzer.FindMatchingLines(_tempDir, "SELFTEST", maxLines: 2);
        Assert.Equal(2, cappedMulti.Count);

        var regex = _analyzer.FindMatchingLines(logFile, @"SELFTEST\s+\w+", maxLines: 10);
        Assert.Equal(2, regex.Count);

        var tools = new VSModToolkit.Core.Tools.LogTools(_analyzer);
        var formatted = tools.AnalyzeLogs(logFile, pattern: "SELFTEST", maxFindings: 1);
        Assert.Contains("## Pattern Matches (`SELFTEST`) — 1 (capped)", formatted);
        Assert.Contains("SELFTEST ok", formatted);

        // maxFindings: 0 clamps to 1
        var clamped = tools.AnalyzeLogs(logFile, pattern: "SELFTEST", maxFindings: 0);
        Assert.Contains("— 1 (capped)", clamped);
    }
}
