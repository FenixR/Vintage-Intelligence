using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using VSModToolkit.CLI;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Smoke;
using VSModToolkit.Core.Tools;
using VSModToolkit.Core.Validation;

namespace VSModToolkit.Tests;

public sealed class ToolsFormattingTests
{
    [Fact]
    public void PortingTools_BuildApiDetail_AndFormatDiffReport_CoverAllBranches()
    {
        Assert.Equal("newType", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.TypeAdded, "A", "T", null, null, "newType", true)));
        Assert.Equal("oldType", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.TypeRemoved, "A", "T", null, "oldType", null, true)));
        Assert.Equal("chgType", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.TypeChanged, "A", "T", null, "old", "chgType", true)));
        Assert.Equal("M()", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.MemberAdded, "A", "T", "M()", null, "after", false)));
        Assert.Equal("M()", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.MemberRemoved, "A", "T", "M()", "before", null, true)));
        Assert.Equal("M() -> obs", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.MemberObsoleted, "A", "T", "M()", null, "obs", false)));
        Assert.Equal("b -> a", PortingTools.BuildApiDetail(new ApiDiffEntry(ApiDiffKind.MemberChanged, "A", "T", "M()", "b", "a", true)));
        Assert.Equal("fallback", PortingTools.BuildApiDetail(new ApiDiffEntry((ApiDiffKind)999, "A", "T", null, null, "fallback", false)));

        var report = new VersionDiffReport(
            FromVersionRequested: "1.22.7",
            FromVersionResolved: "1.22.7",
            ToVersionRequested: "1.23.0",
            ToVersionResolved: "1.23.0",
            LiveBinaryDiffExecuted: true,
            LiveAssetDiffExecuted: true,
            FallbackNotice: "fallback note",
            TotalApiChanges: 1,
            BreakingApiChanges: 1,
            ApiChanges: [new ApiDiffEntry(ApiDiffKind.MemberRemoved, "VintagestoryAPI", "Foo", "Bar()", "old", null, true)],
            TotalAssetChanges: 1,
            TotalAssetAdded: 1,
            TotalAssetRemoved: 0,
            TotalAssetSchemaChanged: 0,
            AssetChanges: [new AssetDiffEntry(AssetDiffKind.AssetAdded, "game:blocktypes/a.json", "game", "blocktypes", "added")],
            Suggestions: ["FooBar"],
            AuditedModPath: "/mod",
            AuditedModId: "testmod",
            AuditedModSide: "Universal",
            PortingFindings: [new PortingFinding("R1", PortingSeverity.Error, "a.cs", 12, "bad|msg", "fix\nit")],
            BuiltInMigrationRules: [new StaticMigrationRule("M1", "Title", "Summary", "Rem")]);

        var formatted = PortingTools.FormatDiffReport(report, "all", "missing", "VintagestoryAPI", "game", "blocktypes");
        Assert.Contains("fallback note", formatted);
        Assert.Contains("bad\\|msg", formatted);
        Assert.Contains("Did you mean: `FooBar`", formatted);
        Assert.Contains("Built-In 1.22.8 <-> 1.23.0 Migration Rules", formatted);

        var emptyLive = report with
        {
            FallbackNotice = null,
            TotalApiChanges = 0,
            BreakingApiChanges = 0,
            ApiChanges = [],
            TotalAssetChanges = 0,
            AssetChanges = [],
            Suggestions = [],
            AuditedModPath = null,
            PortingFindings = [],
            BuiltInMigrationRules = []
        };
        var emptyLiveText = PortingTools.FormatDiffReport(emptyLive, "api", "nope", "VintagestoryAPI", null, null);
        Assert.Contains("0 matches for query `nope`", emptyLiveText);
        Assert.DoesNotContain("| Kind | Breaking |", emptyLiveText);
        Assert.DoesNotContain("| Kind | Asset Path |", emptyLiveText);

        var noQueryText = PortingTools.FormatDiffReport(emptyLive, "api", null);
        Assert.DoesNotContain("0 matches for query", noQueryText);

        var apiOnlyEmpty = emptyLive with { LiveAssetDiffExecuted = false };
        Assert.Contains("0 matches for query `nope`", PortingTools.FormatDiffReport(apiOnlyEmpty, "api", "nope"));

        var assetOnlyEmpty = emptyLive with { LiveBinaryDiffExecuted = false };
        Assert.Contains("0 matches for query `nope`", PortingTools.FormatDiffReport(assetOnlyEmpty, "assets", "nope"));

        var offlineEmpty = emptyLive with { LiveBinaryDiffExecuted = false, LiveAssetDiffExecuted = false };
        Assert.DoesNotContain("0 matches for query", PortingTools.FormatDiffReport(offlineEmpty, "rules", "nope"));
    }

    [Fact]
    public void PatchValidationScaffoldAndLogTools_FormatReports_CoverAllBranches()
    {
        var patchReport = new PatchSimulationReport(
            "/mod", "testmod", "1.23.0", "Universal", ["a", "b"],
            [new PatchOutcomeEntry("testmod", "p.json", 0, "replace", "game:a.json", "/x", PatchOutcomeStatus.OperationError, "fail|here")],
            [new ModifiedAssetDiff("game:a.json", ["testmod"], "{}", "{\"a\":1}", "--- a\n+++ b")]);
        var patchText = PatchTools.FormatPatchReport(patchReport, showDiffs: true);
        Assert.Contains("FAIL", patchText);
        Assert.Contains("Load order (2 mods): a -> b", patchText);
        Assert.Contains("fail\\|here", patchText);
        Assert.Contains("### Diff: `game:a.json`", patchText);

        var passPatch = new PatchSimulationReport(
            "/mod", "testmod", "1.23.0", "Universal", ["a"],
            [new PatchOutcomeEntry("testmod", "p.json", 0, "replace", "game:a.json", "/x", PatchOutcomeStatus.Applied, "ok")], []);
        var passPatchText = PatchTools.FormatPatchReport(passPatch, showDiffs: false);
        Assert.Contains("[PASS |", passPatchText);
        Assert.DoesNotContain("Load order", passPatchText);
        var notFoundPatch = new PatchSimulationReport(
            "/mod", "testmod", "1.23.0", "Universal", ["a"],
            [new PatchOutcomeEntry("testmod", "p.json", 0, "replace", "game:a.json", "/x", PatchOutcomeStatus.TargetFileNotFound, "missing")], []);
        Assert.Contains("[FAIL |", PatchTools.FormatPatchReport(notFoundPatch, showDiffs: false));
        var hundredEntries = Enumerable.Range(0, 100)
            .Select(i => new PatchOutcomeEntry("testmod", "p.json", i, "replace", "game:a.json", "/x", PatchOutcomeStatus.Applied, "ok"))
            .ToList();
        var hundredText = PatchTools.FormatPatchReport(new PatchSimulationReport("/mod", "testmod", "1.23.0", "Universal", ["a"], hundredEntries, []), showDiffs: false);
        Assert.DoesNotContain("additional entries truncated", hundredText);
        Assert.Equal(["a", "b"], PatchTools.ParseExtraModPaths(" a ;; b ; "));
        Assert.Throws<InvalidOperationException>(() => PatchTools.ParseExtraModPaths("[123]"));

        var valOk = new ModValidationReport("/mod", "m", "content", "Universal", "1.23.0", 3, []);
        Assert.Contains("No issues found.", ValidationTools.FormatReport(valOk));

        var valErr = new ModValidationReport("/mod", "m", "content", "Universal", "1.23.0", 3,
            [new ValidationDiagnostic("E1", ValidationSeverity.Error, "a.json", 5, "boom", "fix")]);
        var valText = ValidationTools.FormatReport(valErr);
        Assert.Contains("FAIL", valText);
        Assert.Contains("Suggestion: fix", valText);

        var scaffoldText = ScaffoldTools.FormatResult(new ScaffoldResult("/out", "mymod", "content", "Universal", ["/out/modinfo.json"]));
        Assert.Contains("- modinfo.json", scaffoldText);

        var logReport = new LogAnalysisReport(
            "/logs", ["server-main.log"], "1.23.0", "mymod", ["mymod"],
            [new DisabledModEntry("cmod", "Client", "server-main.log", 2)],
            new JsonPatchLoaderSummary(1, 0, 0, 1, "1/1"),
            new SmokeMilestones(true, true, true, false, false),
            [new LogFinding(LogFindingSeverity.Error, "Patch", "mymod", true, "server-main.log", 7, "00:00", "oops")],
            1, 0, 1, 0, 0, 0, 0);
        var logText = LogTools.FormatReport(logReport, onlyTargetMod: true, maxFindings: 10);
        Assert.Contains("**mymod**", logText);
        Assert.Contains("Side-disabled mods", logText);
        Assert.Contains("JsonPatch Loader: 1/1", logText);

        var bgOnlyReport = new LogAnalysisReport(
            "/logs", ["server-main.log"], "1.23.0", "mymod", [], [], null,
            new SmokeMilestones(true, true, true, false, false),
            [
                new LogFinding(LogFindingSeverity.Fatal, "Crash", "other", false, "server-main.log", 1, "00:00", "fatal bg"),
                new LogFinding(LogFindingSeverity.Error, "Patch", "other", false, "server-main.log", 2, "00:00", "err bg")
            ],
            2, 0, 0, 0, 1, 0, 0);
        var bgFiltered = LogTools.FormatReport(bgOnlyReport, onlyTargetMod: true, maxFindings: 2);
        Assert.Contains("[CLEAN |", bgFiltered);
        Assert.Contains("fatal bg", bgFiltered);
        Assert.DoesNotContain("err bg", bgFiltered);
        Assert.DoesNotContain("Loaded mods", bgFiltered);
        Assert.DoesNotContain("Side-disabled mods", bgFiltered);
        Assert.DoesNotContain("additional findings truncated", bgFiltered);

        var noTargetWithErrors = bgOnlyReport with { TargetModId = null };
        var noTargetText = LogTools.FormatReport(noTargetWithErrors, onlyTargetMod: true, maxFindings: 10);
        Assert.Contains("[ISSUES |", noTargetText);
        Assert.Contains("err bg", noTargetText);

        var thirtyMods = Enumerable.Range(0, 30).Select(i => $"m{i}").ToList();
        var thirtyOneMods = Enumerable.Range(0, 31).Select(i => $"m{i}").ToList();
        Assert.DoesNotContain("more)", LogTools.FormatReport(bgOnlyReport with { LoadedModIds = thirtyMods, TotalErrorCount = 0, TargetModErrorCount = 0, CrashCount = 0 }, false, 10));
        Assert.Contains("(+1 more)", LogTools.FormatReport(bgOnlyReport with { LoadedModIds = thirtyOneMods, TotalErrorCount = 0, TargetModErrorCount = 0, CrashCount = 0 }, false, 10));
        Assert.Contains("[ISSUES |", LogTools.FormatReport(bgOnlyReport with { CrashCount = 1 }, false, 10));
    }

    [Fact]
    public void AssetApiSmokeTools_FormatReports_CoverAllBranches()
    {
        var profile = new VsInstallProfile("1.23.0", "pre", "/vs", "net10.0", "1.23.0", null, ["/mods"], DateTimeOffset.UtcNow);
        var noModsProfile = profile with { ModPaths = [] };
        var emptyAssets = new AssetSearchResult("1.23.0", 0, [], ["game"], ["blocktypes"], ["dirt"]);
        var assetText = AssetTools.FormatSearchResult(emptyAssets, profile, "drit", null, null, null, countOnly: false, includeModPaths: false);
        Assert.Contains("Did you mean: dirt", assetText);
        Assert.Contains("includeModPaths=true", assetText);
        Assert.DoesNotContain("includeModPaths=true", AssetTools.FormatSearchResult(emptyAssets, noModsProfile, "drit", null, null, null, countOnly: false, includeModPaths: false));
        Assert.DoesNotContain("includeModPaths=true", AssetTools.FormatSearchResult(emptyAssets, profile, "drit", null, null, null, countOnly: false, includeModPaths: true));
        Assert.Equal("[Version: 1.23.0 | Total: 4]",
            AssetTools.FormatSearchResult(emptyAssets with { TotalMatches = 4 }, profile, "x", null, null, null, countOnly: true, includeModPaths: true));
        var oneAsset = emptyAssets with
        {
            TotalMatches = 1,
            Items = [new AssetSummary("game", "blocktypes", "a.json", "game:a.json", "vanilla", "folder", 12)]
        };
        Assert.DoesNotContain("TRUNCATED", AssetTools.FormatSearchResult(oneAsset, profile, "a", null, null, null, countOnly: false, includeModPaths: false));

        var emptyApi = new ApiSearchResult("1.23.0", 0, [], ["VintagestoryAPI"], ["ModSystem"]);
        Assert.Contains("Available assemblies: VintagestoryAPI",
            ApiTools.FormatSearchResult(emptyApi, "x", null, null, null, countOnly: false));
        Assert.Equal("[Version: 1.23.0 | Total: 2]",
            ApiTools.FormatSearchResult(emptyApi with { TotalMatches = 2 }, "x", null, null, null, countOnly: true));
        var exact120 = new string('s', 120);
        var oneApi = emptyApi with
        {
            TotalMatches = 1,
            Items = [new ApiTypeSummary("VintagestoryAPI", "Ns", "T", "Ns.T", "class", "object", exact120, "")]
        };
        var oneApiText = ApiTools.FormatSearchResult(oneApi, "T", null, null, null, countOnly: false);
        Assert.Contains(exact120, oneApiText);
        Assert.DoesNotContain("TRUNCATED", oneApiText);

        var bgLog = new LogAnalysisReport(
            "/logs", ["server-main.log"], "1.23.0", "m", [], [], null,
            new SmokeMilestones(true, true, true, false, false),
            [new LogFinding(LogFindingSeverity.Error, "Patch", "other", false, "server-main.log", 2, "00:00", "visible-bg")],
            1, 0, 0, 0, 1, 0, 0);
        var smokeText = SmokeTools.FormatReport(new SmokeTestReport(
            true, SmokeOutcome.Completed, "server", "1.23.0", "m", "Universal", "/sandbox", "/logs", true, 1.2, 0, "ok",
            bgLog, null, ["/time set day"], "Day set"));
        Assert.Contains("PASS", smokeText);
        Assert.Contains("Retained logs:", smokeText);
        Assert.Contains("Day set", smokeText);
        Assert.Contains("visible-bg", smokeText);
        var smokeBlankLog = SmokeTools.FormatReport(new SmokeTestReport(
            true, SmokeOutcome.Completed, "server", "1.23.0", "m", "Universal", "/sandbox", " ", true, 1.2, 0, "ok",
            null, null, null, null));
        Assert.DoesNotContain("Retained logs:", smokeBlankLog);
    }

    [McpServerToolType]
    public sealed class ExtendedCliToolHost
    {
        [McpServerTool(Name = "ext_void_task", Title = "Void Task")]
        [Description("Returns Task.")]
        public static Task VoidTask() => Task.CompletedTask;

        [McpServerTool(Name = "ext_void_vt", Title = "Void ValueTask")]
        [Description("Returns ValueTask.")]
        public static ValueTask VoidValueTask() => ValueTask.CompletedTask;

        [McpServerTool(Name = "ext_gen_vt", Title = "Generic ValueTask")]
        [Description("Returns ValueTask<int>.")]
        public static ValueTask<int> GenValueTask([Description("Val.")] int v) => ValueTask.FromResult(v);

        [McpServerTool(Name = "ext_gen_task", Title = "Generic Task")]
        [Description("Returns Task<int>.")]
        public static Task<int> GenTask([Description("Val.")] int v) => Task.FromResult(v);

        [McpServerTool(Name = "ext_scalars", Title = "Scalars")]
        [Description("Tests scalar conversions.")]
        public static string Scalars(
            [Description("Bool.")] bool b = false,
            [Description("Int.")] int i = 0,
            [Description("Long.")] long l = 0,
            [Description("Double.")] double d = 0,
            [Description("Short.")] short s = 0) => FormattableString.Invariant($"{b}|{i}|{l}|{d}|{s}");
    }

    [Fact]
    public void CliRunner_CoversTaskVariants_ScalarConversions_AndFlagErrors()
    {
        var runner = new CliRunner(new ServiceCollection().BuildServiceProvider(), typeof(ExtendedCliToolHost).Assembly);

        Assert.Equal(0, runner.Execute(["--help"]).ExitCode);
        Assert.Equal(1, runner.Execute(["nonexistent_tool"]).ExitCode);
        Assert.Equal("OK", runner.Execute(["ext_void_task"]).Output);
        Assert.Equal("OK", runner.Execute(["ext_void_vt"]).Output);
        Assert.Equal("42", runner.Execute(["ext_gen_vt", "--v=42"]).Output);
        Assert.Equal("9", runner.Execute(["ext_gen_task", "--v", "9"]).Output);

        var scalarRes = runner.Execute(["ext_scalars", "--b", "--i=3", "--l=4", "--d=1.5", "--s=2"]);
        Assert.Equal(0, scalarRes.ExitCode);
        Assert.Equal("True|3|4|1.5|2", scalarRes.Output);

        Assert.Equal(1, runner.Execute(["ext_scalars", "--s=bad"]).ExitCode);
        Assert.Equal(1, runner.Execute(["ext_scalars", "--args"]).ExitCode);
        Assert.Equal(1, runner.Execute(["ext_scalars", "positional"]).ExitCode);
    }

    [Fact]
    public void ApiTools_DecompileType_RespectsStartAndEndLineBounds()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "vsmod_apitools_" + Guid.NewGuid().ToString("N"));
        try
        {
            var gameDir = Path.Combine(tempRoot, "game");
            var homeDir = Path.Combine(tempRoot, "home");
            Directory.CreateDirectory(Path.Combine(gameDir, "assets"));
            var testDll = typeof(InstallTools).Assembly.Location;
            File.Copy(testDll, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
            File.WriteAllText(Path.Combine(gameDir, "assets", "version-1.23.0.txt"), "1.23.0");

            var paths = new ToolkitPaths(homeDir);
            var registry = new InstallRegistryService(paths, envLookup: _ => null);
            registry.RegisterInstall(gameDir, alias: "t");
            var apiIndex = new ApiIndexService(registry);
            var decompiler = new DecompilerService();
            var tools = new ApiTools(registry, apiIndex, decompiler);

            var sliced = tools.DecompileType(typeof(InstallTools).FullName!, version: "t", startLine: 2, endLine: 4);
            Assert.Contains("lines 2-4 of", sliced);
            var bodyLines = sliced.Split('\n')[1..];
            Assert.Equal(3, bodyLines.Length);

            var missingTypeHint = tools.DecompileType(null, version: "t");
            Assert.Contains("use parameter 'fullTypeName', not 'typeName'", missingTypeHint);

            var assetTools = new AssetTools(registry, new AssetIndexService(registry));
            Assert.Contains("use parameter 'assetPath', not 'path'", assetTools.ReadAsset(null, version: "t"));

            var validationTools = new ValidationTools(new ModValidatorService(registry, new AssetIndexService(registry), apiIndex));
            Assert.Contains("use parameter 'modPath', not 'path'", validationTools.ValidateMod(null, version: "t"));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
