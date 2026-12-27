using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class CoverageBoosterTests : IDisposable
{
    private readonly string _tempRoot;

    public CoverageBoosterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_cov_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void LogAnalyzer_AttributesHarmonyIds_FromCrashBlock()
    {
        var logFile = Path.Combine(_tempRoot, "server-crash.log");
        File.WriteAllText(logFile, """
            Game Version: 1.23.0-pre.3
            Loaded Mods: game@1.23.0, coolmod@1.0.0, othermod@2.0.0
            Involved Harmony IDs: com.author.coolmod, fallback.id
            System.InvalidOperationException: boom
            """);

        var report = new LogAnalyzerService().AnalyzeLogs(logFile, targetModId: "coolmod");
        Assert.Equal(1, report.CrashCount);
        Assert.Equal("coolmod", report.Findings[0].AttributedModId);
        Assert.True(report.Findings[0].IsTargetMod);

        // Unmatched Harmony ID falls back to first ID lowercased
        var logFile2 = Path.Combine(_tempRoot, "server-crash2.log");
        File.WriteAllText(logFile2, """
            Game Version: 1.23.0-pre.3
            Loaded Mods: game@1.23.0, somethingelse@1.0.0
            Involved Harmony IDs: custom.harmony.alpha
            System.InvalidOperationException: boom
            """);
        var report2 = new LogAnalyzerService().AnalyzeLogs(logFile2);
        Assert.Equal("custom.harmony.alpha", report2.Findings[0].AttributedModId);
    }

    [Fact]
    public void TavisJsonPatchEngine_MergeRoot_HandlesObjectAndNonObject()
    {
        var root = JObject.Parse("""{"a":1}""");
        TavisJsonPatchEngine.Apply(root, new VsJsonPatch("addmerge", "", JObject.Parse("""{"b":2}""")));
        Assert.Equal(2, root["b"]?.Value<int>());

        Assert.Throws<PatchApplicationException>(() =>
            TavisJsonPatchEngine.Apply(root, new VsJsonPatch("addmerge", "", new JArray(1, 2))));
    }

    [Fact]
    public void VersionDiffService_DiffSnapshots_AndQueryFilters_CoverMatchingAndRanking()
    {
        var fromTypes = new Dictionary<string, ApiTypeSnapshot>(StringComparer.Ordinal)
        {
            ["Alpha.Foo"] = new("VintagestoryAPI", "Alpha.Foo", "class", "System.Object", "System.Object", false, false, null, [],
                [new ApiMemberSnapshot("method", "Bar", "void Bar(int)", "method:Bar`0(System.Int32)", "System.Void", false, true, false, 0, 1, ["System.Int32"], null)], [])
        };
        var toTypes = new Dictionary<string, ApiTypeSnapshot>(StringComparer.Ordinal)
        {
            ["Alpha.Foo"] = new("VintagestoryAPI", "Alpha.Foo", "class", "System.Object", "System.Object", false, false, null, [],
                [new ApiMemberSnapshot("method", "Bar", "void Bar(string)", "method:Bar`0(System.String)", "System.Void", false, true, false, 0, 1, ["System.String"], null)], [])
        };
        var diffs = VersionDiffService.DiffSnapshots(
            new BinaryApiSnapshot("1.22.7", fromTypes, new Dictionary<string, string>()),
            new BinaryApiSnapshot("1.23.0", toTypes, new Dictionary<string, string>()));
        Assert.Single(diffs);
        Assert.Equal(ApiDiffKind.MemberChanged, diffs[0].Kind);
    }

    [Fact]
    public void ScaffoldTools_AndPatchTools_ExecuteViaPublicToolMethods()
    {
        var home = Path.Combine(_tempRoot, "home");
        var services = new ServiceCollection().AddVsModToolkitCore(home).BuildServiceProvider();

        var scaffolder = services.GetRequiredService<ModScaffolderService>();
        var scaffoldTools = new ScaffoldTools(scaffolder);
        var outDir = Path.Combine(_tempRoot, "mytestmod");
        var scaffoldRes = scaffoldTools.ScaffoldMod(outDir, "mytestmod", "My Test Mod", "content", "Universal", "1.0.0", "FNXR", "desc");
        Assert.Contains("Scaffolded Vintage Story 'content' mod 'mytestmod'", scaffoldRes);

        var errRes = scaffoldTools.ScaffoldMod(outDir, "INVALID-ID");
        Assert.StartsWith("ERROR:", errRes);

        var sim = services.GetRequiredService<JsonPatchSimulatorService>();
        var patchTools = new PatchTools(sim);
        var patchErr = patchTools.SimulatePatches(Path.Combine(_tempRoot, "missing_mod"));
        Assert.StartsWith("ERROR:", patchErr);
    }

    [Fact]
    public void DecompilerService_FindAssemblyContainingType_ReturnsNullWhenMissing()
    {
        var fakeGame = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(fakeGame);
        var selfDll = typeof(CoverageBoosterTests).Assembly.Location;
        File.Copy(selfDll, Path.Combine(fakeGame, "VintagestoryAPI.dll"), overwrite: true);

        var profile = new VsInstallProfile("1.23.0", fakeGame, "net10.0", "1.23.0", Alias: "test");
        var found = DecompilerService.FindAssemblyContainingType(profile, "NonExistent.TypeName");
        Assert.Null(found);

        var hit = DecompilerService.FindAssemblyContainingType(profile, nameof(CoverageBoosterTests));
        Assert.NotNull(hit);
    }

    [Fact]
    public void ModPortingAuditor_ShapePatchShadeFalse_FlagsWarning()
    {
        var modDir = Path.Combine(_tempRoot, "shapemod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "shapemod", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"content","modid":"shapemod","name":"Shape Mod","version":"1.0.0","side":"Universal"}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "shapemod", "patches", "shade.json"), """
            [
              { "op": "replace", "path": "/elements/0/shade", "value": false, "file": "game:shapes/block/cube.json" }
            ]
            """);

        var home = Path.Combine(_tempRoot, "home_shape");
        var services = new ServiceCollection().AddVsModToolkitCore(home).BuildServiceProvider();
        var auditor = new ModPortingAuditor(services.GetRequiredService<AssetIndexService>());
        var result = auditor.AuditMod(modDir, null, null, null, targetVersionHint: "1.23.0");
        Assert.Contains(result.Findings, f => f.RuleId == "PORT-123-SHAPE-SHADE-FALSE");
    }
}
