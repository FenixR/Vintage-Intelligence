using System.IO.Compression;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Tools;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class JsonPatchSimulatorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly string _fakeVsDir;
    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly JsonPatchSimulatorService _simulator;

    public JsonPatchSimulatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_patch_" + Guid.NewGuid().ToString("N"));
        _homeDir = Path.Combine(_tempRoot, "home");
        _fakeVsDir = Path.Combine(_tempRoot, "vs_game");
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(Path.Combine(_fakeVsDir, "assets", "game", "blocktypes", "stone"));
        Directory.CreateDirectory(Path.Combine(_fakeVsDir, "assets", "survival", "blocktypes"));

        File.Copy(typeof(JsonPatchSimulatorTests).Assembly.Location, Path.Combine(_fakeVsDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(_fakeVsDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        File.WriteAllText(Path.Combine(_fakeVsDir, "assets", "game", "blocktypes", "stone", "granite.json"), """
        {
          code: "rock-granite",
          attributes: {
            handbook: { exclude: false },
            existing: { a: 1 }
          },
          behaviors: [ { name: "Base" } ]
        }
        """);
        File.WriteAllText(Path.Combine(_fakeVsDir, "assets", "game", "blocktypes", "stone", "basalt.json"), """
        {
          code: "rock-basalt",
          attributes: { handbook: { exclude: false } },
          behaviors: []
        }
        """);

        _registry = new InstallRegistryService(new ToolkitPaths(_homeDir));
        _registry.RegisterInstall(_fakeVsDir, "fake", setAsDefault: true);
        _assetIndex = new AssetIndexService(_registry);
        _simulator = new JsonPatchSimulatorService(_registry, _assetIndex);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void TavisEngine_SupportsAllSevenOperationsAndPointerErrors()
    {
        var doc = RelaxedJsonParser.Parse("""
        {
          "a": { "x": 1 },
          "arr": [10, 20],
          "src": { "k": "v" },
          "slash/key": 42
        }
        """);

        // add (replaces key)
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("add", "/newKey", JToken.Parse("123")));
        Assert.Equal(123, doc["newKey"]!.Value<int>());

        // addmerge (merges JObject without wiping x)
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("addmerge", "/a", JToken.Parse("""{"y": 2}""")));
        Assert.Equal(1, doc["a"]!["x"]!.Value<int>());
        Assert.Equal(2, doc["a"]!["y"]!.Value<int>());

        // addeach at '-' and '0'
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("addeach", "/arr/-", JToken.Parse("[30, 40]")));
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("addeach", "/arr/0", JToken.Parse("[1, 2]")));
        Assert.Equal([1, 2, 10, 20, 30, 40], doc["arr"]!.Select(x => x.Value<int>()).ToArray());

        // addeach missing index/'-' must fail cleanly
        var badEach = Assert.Throws<PatchApplicationException>(() =>
            TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("addeach", "/arr", JToken.Parse("[99]"))));
        Assert.Contains("-", badEach.Message);

        // replace with ~1 escape
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("replace", "/slash~1key", JToken.Parse("99")));
        Assert.Equal(99, doc["slash/key"]!.Value<int>());

        // copy & move
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("copy", "/copied", null, FromPath: "/src"));
        Assert.Equal("v", doc["copied"]!["k"]!.Value<string>());

        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("move", "/moved", null, FromPath: "/src"));
        Assert.Null(doc["src"]);
        Assert.Equal("v", doc["moved"]!["k"]!.Value<string>());

        // self-descendant move rejected
        Assert.Throws<PatchApplicationException>(() =>
            TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("move", "/moved/sub", null, FromPath: "/moved")));

        // remove property and array element
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("remove", "/copied"));
        Assert.Null(doc["copied"]);
        TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("remove", "/arr/0"));
        Assert.Equal(2, doc["arr"]![0]!.Value<int>());

        // root replace throws PatchApplicationException (not raw InvalidOperationException)
        Assert.Throws<PatchApplicationException>(() =>
            TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("replace", "", JToken.Parse("{}"))));

        // missing pointer path reports exact traversed prefix
        var notFound = Assert.Throws<PatchPathNotFoundException>(() =>
            TavisJsonPatchEngine.Apply(doc, new VsJsonPatch("replace", "/a/missing/deep", JToken.Parse("1"))));
        Assert.Contains("/a", notFound.Message);
        Assert.Contains("missing", notFound.Message);
    }

    [Fact]
    public void Simulate_WildcardFile_DependsOn_Condition_Enabled_AndSide()
    {
        var modDir = Path.Combine(_tempRoot, "my_patch_mod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "mypatch", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """
        { "type": "Content", "modid": "mypatch", "name": "My Patch", "version": "1.0.0" }
        """);

        File.WriteAllText(Path.Combine(modDir, "assets", "mypatch", "patches", "test.json"), """
        [
          {
            "op": "add",
            "path": "/attributes/patchedAllStones",
            "value": true,
            "file": "blocktypes/stone/*"
          },
          {
            "op": "add",
            "path": "/attributes/disabledFlag",
            "value": true,
            "file": "game:blocktypes/stone/granite",
            "enabled": false
          },
          {
            "op": "add",
            "path": "/attributes/clientOnlyFlag",
            "value": true,
            "file": "game:blocktypes/stone/granite.json",
            "side": "Client"
          },
          {
            "op": "add",
            "path": "/attributes/depPresent",
            "value": true,
            "file": "game:blocktypes/stone/granite.json",
            "dependsOn": [{ "modid": "othermod", "invert": false }]
          },
          {
            "op": "add",
            "path": "/attributes/depInverted",
            "value": true,
            "file": "game:blocktypes/stone/granite.json",
            "dependsOn": [{ "modid": "absentmod", "invert": true }]
          },
          {
            "op": "replace",
            "path": "/attributes/handbook/exclude",
            "value": true,
            "file": "game:blocktypes/stone/granite.json",
            "condition": { "when": "hideRocks", "isValue": "true" }
          },
          {
            "op": "add",
            "path": "/attributes/customRate",
            "value": 1,
            "file": "game:blocktypes/stone/granite.json",
            "condition": { "when": "dropRate", "useValue": true }
          }
        ]
        """);

        var report = _simulator.SimulatePatches(
            modDir,
            version: "fake",
            side: "Server",
            enabledModIds: ["othermod"],
            worldConfigJson: """{"hideRocks": true, "dropRate": 2.5}""");

        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(0, report.NotFoundCount);
        // Wildcard matched 2 stones + depPresent + depInverted + hideRocks + dropRate = 6 applied
        Assert.Equal(6, report.AppliedCount);
        // disabled + Client side skipped = 2 skipped
        Assert.Equal(2, report.SkippedCount);

        var graniteDiff = report.ModifiedAssets.Single(a => a.AssetPath == "game:blocktypes/stone/granite.json");
        Assert.Contains("\"customRate\": 2.5", graniteDiff.AfterJson);
        Assert.Contains("\"exclude\": true", graniteDiff.AfterJson);
        Assert.Contains("\"patchedAllStones\": true", graniteDiff.AfterJson);
    }

    [Fact]
    public void Simulate_ModpackLoadOrderCollision_AttributesEarlierMod()
    {
        var modA = Path.Combine(_tempRoot, "modalpha");
        Directory.CreateDirectory(Path.Combine(modA, "assets", "modalpha", "patches"));
        File.WriteAllText(Path.Combine(modA, "modinfo.json"), """
        { "type": "Content", "modid": "modalpha", "name": "Mod Alpha", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(modA, "assets", "modalpha", "patches", "strip.json"), """
        [
          {
            "op": "remove",
            "path": "/attributes/handbook",
            "file": "game:blocktypes/stone/granite.json"
          }
        ]
        """);

        var modB = Path.Combine(_tempRoot, "modbeta");
        Directory.CreateDirectory(Path.Combine(modB, "assets", "modbeta", "patches"));
        File.WriteAllText(Path.Combine(modB, "modinfo.json"), """
        { "type": "Content", "modid": "modbeta", "name": "Mod Beta", "version": "1.0.0", "dependencies": { "modalpha": "" } }
        """);
        File.WriteAllText(Path.Combine(modB, "assets", "modbeta", "patches", "break.json"), """
        [
          {
            "op": "replace",
            "path": "/attributes/handbook/exclude",
            "value": true,
            "file": "game:blocktypes/stone/granite.json"
          }
        ]
        """);

        var report = _simulator.SimulatePatches(modB, version: "fake", extraModPaths: [modA]);
        Assert.True(report.ErrorCount > 0);
        var fail = report.Entries.Single(e => e.Status == PatchOutcomeStatus.InvalidPointerPath);
        Assert.Contains("handbook", fail.Message);
        Assert.Contains("modalpha", fail.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Simulate_CompatibilityFolderRemapping_RunsOnlyWhenTargetModActive()
    {
        var modDir = Path.Combine(_tempRoot, "compat_mod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "compatmod", "compatibility", "othermod", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """
        { "type": "Content", "modid": "compatmod", "name": "Compat Mod", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(modDir, "assets", "compatmod", "compatibility", "othermod", "patches", "compat.json"), """
        [
          {
            "op": "add",
            "path": "/attributes/compatApplied",
            "value": true,
            "file": "game:blocktypes/stone/granite.json"
          }
        ]
        """);

        // Without othermod enabled: compatibility patch is NOT remapped
        var without = _simulator.SimulatePatches(modDir, version: "fake");
        Assert.Equal(0, without.AppliedCount);
        Assert.Empty(without.ModifiedAssets);

        // With othermod enabled: remapped to othermod:patches/compat.json and applied
        var with = _simulator.SimulatePatches(modDir, version: "fake", enabledModIds: ["othermod"]);
        Assert.Equal(1, with.AppliedCount);
        Assert.Contains("\"compatApplied\": true", with.ModifiedAssets.Single().AfterJson);
    }

    [Fact]
    public void Simulate_WildcardOver200Assets_TargetFilter_AndClientModpackSideExclusion()
    {
        // Populate 215 JSON files + 20 PNG files under game:blocktypes/many/ to prove no 200-row truncation
        var manyDir = Path.Combine(_fakeVsDir, "assets", "game", "blocktypes", "many");
        Directory.CreateDirectory(manyDir);
        for (int i = 0; i < 215; i++)
        {
            File.WriteAllText(Path.Combine(manyDir, $"b{i:D3}.json"), $$"""{ "code": "b{{i}}", "attributes": {} }""");
        }
        for (int i = 0; i < 20; i++)
        {
            File.WriteAllBytes(Path.Combine(manyDir, $"tex{i:D2}.png"), [1, 2, 3]);
        }
        _assetIndex.BuildOrRefreshIndex(_registry.ResolveInstall("fake"), includeModPaths: false);

        // Client-only modpack mod must be skipped when simulating Server side
        var clientOnlyMod = Path.Combine(_tempRoot, "clientonly");
        Directory.CreateDirectory(Path.Combine(clientOnlyMod, "assets", "clientonly", "patches"));
        File.WriteAllText(Path.Combine(clientOnlyMod, "modinfo.json"), """
        { "type": "Content", "modid": "clientonly", "name": "Client Only", "version": "1.0.0", "side": "Client" }
        """);
        File.WriteAllText(Path.Combine(clientOnlyMod, "assets", "clientonly", "patches", "strip.json"), """
        [ { "op": "remove", "path": "/attributes", "file": "game:blocktypes/many/b000.json" } ]
        """);

        var patchMod = Path.Combine(_tempRoot, "bulkpatch");
        Directory.CreateDirectory(Path.Combine(patchMod, "assets", "bulkpatch", "patches"));
        File.WriteAllText(Path.Combine(patchMod, "modinfo.json"), """
        { "type": "Content", "modid": "bulkpatch", "name": "Bulk Patch", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(patchMod, "assets", "bulkpatch", "patches", "all.json"), """
        [
          { "op": "add", "path": "/attributes/bulk", "value": true, "file": "game:blocktypes/many/*" },
          { "op": "add", "path": "/attributes/skipme", "value": true, "file": "game:blocktypes/stone/basalt.json", "enabled": false }
        ]
        """);

        var fullReport = _simulator.SimulatePatches(patchMod, version: "fake", side: "Server", extraModPaths: [clientOnlyMod]);
        Assert.Equal(0, fullReport.ErrorCount);
        Assert.Equal(215, fullReport.AppliedCount);
        Assert.DoesNotContain("clientonly", fullReport.LoadOrder);

        // targetFilter excludes unrelated skipped basalt entry
        var filtered = _simulator.SimulatePatches(patchMod, version: "fake", side: "Server", targetFilter: "many/b000");
        Assert.Equal(1, filtered.AppliedCount);
        Assert.Equal(0, filtered.SkippedCount);
    }

    [Fact]
    public void Simulate_LiveVanillaAssetPatch_AppliesCleanlyAgainst123()
    {
        var vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(vsPath) || !File.Exists(Path.Combine(vsPath, "VintagestoryAPI.dll")))
        {
            return;
        }

        _registry.RegisterInstall(vsPath, "live", setAsDefault: false);

        var modDir = Path.Combine(_tempRoot, "live_patch");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "livepatch", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """
        { "type": "Content", "modid": "livepatch", "name": "Live Patch", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(modDir, "assets", "livepatch", "patches", "stone.json"), """
        [
          {
            "op": "add",
            "path": "/attributes/livePatchTested",
            "value": true,
            "file": "survival:blocktypes/stone/rock.json"
          }
        ]
        """);

        var report = _simulator.SimulatePatches(modDir, version: "live");
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(0, report.NotFoundCount);
        Assert.Equal(1, report.AppliedCount);
        Assert.Single(report.ModifiedAssets);
        Assert.Contains("livePatchTested", report.ModifiedAssets[0].UnifiedDiff);
    }

    [Fact]
    public void Simulate_SideTypeAlias_LcsUnifiedDiff_AndExtraModPathParsing()
    {
        var modDir = Path.Combine(_tempRoot, "sidetype_mod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "sidetypemod", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Content", "modid": "sidetypemod", "name": "SideType Mod", "version": "1.0.0" }
            """);
        File.WriteAllText(Path.Combine(modDir, "assets", "sidetypemod", "patches", "p.json"), """
            [
              { "op": "add", "path": "/attributes/clientOnly", "value": true, "file": "game:blocktypes/stone/granite.json", "sideType": "Client" },
              { "op": "add", "path": "/attributes/serverOk", "value": true, "file": "game:blocktypes/stone/granite.json", "sideType": "Server" }
            ]
            """);

        var report = _simulator.SimulatePatches(modDir, version: "fake", side: "Server");
        Assert.Equal(1, report.AppliedCount);
        Assert.Equal(1, report.SkippedCount);
        var diff = report.ModifiedAssets.Single().UnifiedDiff;
        Assert.Contains("@@", diff);
        Assert.Contains("+     \"serverOk\": true", diff);
        // Unchanged trailing behaviors section must NOT be emitted as removed/added by LCS diff
        Assert.DoesNotContain("-   \"behaviors\"", diff);

        // PatchTools.ParseExtraModPaths supports semicolon, JSON array, and Windows drive paths
        var fromJson = PatchTools.ParseExtraModPaths("""["C:\\Mods\\ModA", "/opt/mods/modb"]""");
        Assert.NotNull(fromJson);
        Assert.Equal(2, fromJson!.Count);
        Assert.Equal(@"C:\Mods\ModA", fromJson[0]);
        Assert.Equal("/opt/mods/modb", fromJson[1]);

        var fromSemi = PatchTools.ParseExtraModPaths(@"C:\Mods\A; D:\Mods\B");
        Assert.Equal([@"C:\Mods\A", @"D:\Mods\B"], fromSemi!);

        var fromPosix = PatchTools.ParseExtraModPaths("/opt/mods/a:/opt/mods/b");
        Assert.Equal(["/opt/mods/a", "/opt/mods/b"], fromPosix!);
    }

    [Fact]
    public void ComputeCompactDiff_HugeInput_UsesFallbackAndTruncates()
    {
        var items = string.Join(",\n", Enumerable.Range(0, 1050).Select(i => $"\"old-{i}\""));
        var targetPath = Path.Combine(_fakeVsDir, "assets", "game", "blocktypes", "stone", "huge.json");
        File.WriteAllText(targetPath, $$"""{ "code": "huge", "list": [{{items}}] }""");
        _assetIndex.BuildOrRefreshIndex(_registry.ResolveInstall("fake"), includeModPaths: false);

        var modDir = Path.Combine(_tempRoot, "huge_mod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "hugemod", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Content", "modid": "hugemod", "name": "Huge", "version": "1.0.0" }
            """);
        var replacement = string.Join(",\n", Enumerable.Range(0, 1050).Select(i => $"\"new-{i}\""));
        File.WriteAllText(Path.Combine(modDir, "assets", "hugemod", "patches", "h.json"), $$"""
            [{ "op": "replace", "path": "/list", "value": [{{replacement}}], "file": "game:blocktypes/stone/huge.json" }]
            """);

        var report = _simulator.SimulatePatches(modDir, version: "fake");
        var diff = report.ModifiedAssets.Single().UnifiedDiff;
        Assert.Contains("-     \"old-0\"", diff);
        Assert.Contains("+     \"new-0\"", diff);
        Assert.Contains("(diff truncated)", diff);
    }

    [Fact]
    public void ComputeCompactDiff_CoversEmpty_MultiHunk_Insertions_Deletions_AndExactEdges()
    {
        // Identical inputs yield header only with no hunks
        Assert.DoesNotContain("@@", JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", "a\nb", "a\nb"));
        Assert.DoesNotContain("@@", JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", "", ""));

        // Pure insertion into empty and pure deletion to empty
        var ins = JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", "", "x\ny");
        Assert.Contains("+ x", ins);
        Assert.Contains("+ y", ins);
        var del = JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", "x\ny", "");
        Assert.Contains("- x", del);
        Assert.Contains("- y", del);

        // Two separate hunks separated by 10 unchanged lines (context = 2)
        var beforeLines = Enumerable.Range(0, 20).Select(i => $"line-{i}").ToArray();
        var afterLines = (string[])beforeLines.Clone();
        afterLines[2] = "CHANGED-2";
        afterLines[17] = "CHANGED-17";
        var multi = JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", string.Join("\n", beforeLines), string.Join("\n", afterLines));
        Assert.Equal(2, multi.Split("@@", StringSplitOptions.None).Length / 2);
        Assert.Contains("- line-2", multi);
        Assert.Contains("+ CHANGED-2", multi);
        Assert.Contains("- line-17", multi);
        Assert.Contains("+ CHANGED-17", multi);
        Assert.DoesNotContain("line-9", multi);

        // Reordered / mixed insert + delete middle to hit all LCS backtrack branches
        var mixedBefore = "h1\nh2\na\nb\nc\nd\ne\nf\ng\nt1\nt2";
        var mixedAfter = "h1\nh2\nx\nb\ny\nz\nd\ng\nw\nt1\nt2";
        var mixed = JsonPatchSimulatorService.ComputeCompactDiff("game:a.json", mixedBefore, mixedAfter);
        Assert.Contains("- a", mixed);
        Assert.Contains("+ x", mixed);
        Assert.Contains("- e", mixed);
        Assert.Contains("+ w", mixed);
        Assert.Contains("  b", mixed);
    }

    [Fact]
    public void SimulatePatches_LoadsZipAndNestedModsFromExtraModsDirectory()
    {
        var extraDir = Path.Combine(_tempRoot, "extra_mods");
        Directory.CreateDirectory(extraDir);

        var zipPath = Path.Combine(extraDir, "earlyzip.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("modinfo.json").Open()))
            {
                w.Write("""{ "type": "Content", "modid": "earlyzip", "name": "Early Zip", "version": "1.0.0" }""");
            }
            using (var w = new StreamWriter(zip.CreateEntry("assets/earlyzip/patches/p.json").Open()))
            {
                w.Write("""[{ "op": "add", "path": "/attributes/fromZip", "value": true, "file": "game:blocktypes/stone/granite.json" }]""");
            }
            using (var w = new StreamWriter(zip.CreateEntry("assets/earlyzip/notes.txt").Open()))
            {
                w.Write("ignored");
            }
        }

        var targetDir = Path.Combine(_tempRoot, "target_mod");
        Directory.CreateDirectory(Path.Combine(targetDir, "assets", "targetmod", "patches"));
        File.WriteAllText(Path.Combine(targetDir, "modinfo.json"), """
            { "type": "Content", "modid": "targetmod", "name": "Target", "version": "1.0.0", "dependencies": { "earlyzip": "" } }
            """);
        File.WriteAllText(Path.Combine(targetDir, "assets", "targetmod", "patches", "t.json"), """
            [{ "op": "replace", "path": "/attributes/fromZip", "value": false, "file": "game:blocktypes/stone/granite.json" }]
            """);

        var report = _simulator.SimulatePatches(targetDir, version: "fake", extraModPaths: [extraDir]);
        Assert.Equal(1, report.AppliedCount);
        Assert.Contains("earlyzip", report.LoadOrder);
        Assert.Contains("+     \"fromZip\": false", report.ModifiedAssets.Single().UnifiedDiff);
    }
}
