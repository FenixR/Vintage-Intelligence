using VSModToolkit.Core.Assets;
using VSModToolkit.Core.Export;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Patches;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class MergedAssetExportTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeGameDir;
    private readonly InstallRegistryService _registry;
    private readonly MergedAssetExportService _exporter;
    private readonly VsInstallProfile _profile;

    public MergedAssetExportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"vsmod_export_{Guid.NewGuid():N}");
        var homeDir = Path.Combine(_tempRoot, "home");
        _fakeGameDir = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(Path.Combine(_fakeGameDir, "assets", "survival", "itemtypes"));
        File.WriteAllText(Path.Combine(_fakeGameDir, "VintagestoryAPI.dll"), "");
        File.WriteAllText(
            Path.Combine(_fakeGameDir, "assets", "survival", "itemtypes", "apple.json"),
            """{ code: "apple", maxstacksize: 64 }""");

        var paths = new ToolkitPaths(homeDir);
        _registry = new InstallRegistryService(paths);
        _profile = new VsInstallProfile(
            VersionId: "1.22.7",
            GamePath: _fakeGameDir,
            Tfm: "net10.0",
            ApiFileVersion: "1.22.0",
            Alias: "test",
            DefaultDataPath: null,
            ModPaths: [],
            IndexedAtUtc: null);
        File.WriteAllText(paths.InstallsFilePath, Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            DefaultVersionId = "1.22.7",
            Installs = new[] { _profile }
        }));

        var assets = new AssetIndexService(_registry);
        var simulator = new JsonPatchSimulatorService(_registry, assets);
        var hygiene = new StorageHygieneService(paths);
        _exporter = new MergedAssetExportService(_registry, simulator, hygiene);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void StaticExport_WritesPatchedAndModAddedAssets_AndRewritesPerWorld()
    {
        var modDir = Path.Combine(_tempRoot, "mymod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "mymod", "patches"));
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "mymod", "itemtypes"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"content","modid":"mymod","name":"My Mod","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "mymod", "itemtypes", "pear.json"), """{"code":"pear"}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "mymod", "patches", "apple.json"),
            """[{"op":"replace","path":"/maxstacksize","value":128,"file":"game:itemtypes/apple.json"}]""");

        var outDir = Path.Combine(_tempRoot, "out-world");
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, MergedAssetExportService.ManifestFileName), "{}");
        File.WriteAllText(Path.Combine(outDir, "stale.txt"), "remove me");

        var report = _exporter.ExportMergedAssets(new MergedAssetExportRequest(
            ModPath: modDir,
            Version: "1.22.7",
            Mode: "static",
            WorldKey: "world1",
            OutputDir: outDir));

        Assert.True(report.IsSuccess);
        Assert.False(File.Exists(Path.Combine(outDir, "stale.txt")));
        Assert.True(File.Exists(Path.Combine(outDir, MergedAssetExportService.ManifestFileName)));
        Assert.True(File.Exists(Path.Combine(outDir, "assets", "mymod", "itemtypes", "pear.json")));
        var patchedApple = Path.Combine(outDir, "assets", "game", "itemtypes", "apple.json");
        Assert.True(File.Exists(patchedApple));
        Assert.Contains("128", File.ReadAllText(patchedApple));
    }

    [Fact]
    public void ResolveAndValidateOutputDirectory_RefusesNonEmptyDirectoryWithoutManifest()
    {
        var nonEmpty = Path.Combine(_tempRoot, "repo");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "README.md"), "do not delete");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MergedAssetExportService.ResolveAndValidateOutputDirectory(nonEmpty, "default", _profile));
        Assert.Contains("_manifest.json", ex.Message);
    }

    [Fact]
    public void ResolveAndValidateOutputDirectory_RefusesGamePathAndDriveRoot()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MergedAssetExportService.ResolveAndValidateOutputDirectory(_fakeGameDir, "default", _profile));
        Assert.Throws<InvalidOperationException>(() =>
            MergedAssetExportService.ResolveAndValidateOutputDirectory(Path.GetPathRoot(_tempRoot), "default", _profile));
    }

    [Fact]
    public void RuntimeDumperModTemplate_TargetsProfileTfm()
    {
        var profile121 = _profile with { VersionId = "1.21.6", Tfm = "net8.0" };
        var csproj121 = RuntimeDumperModTemplate.BuildCsproj(profile121);
        Assert.Contains("<TargetFramework>net8.0</TargetFramework>", csproj121);

        var profile123 = _profile with { VersionId = "1.23.0-pre.3", Tfm = "net10.0" };
        var csproj123 = RuntimeDumperModTemplate.BuildCsproj(profile123);
        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", csproj123);
    }

    [Fact]
    public void LiveIntegration_RuntimeServerExport_WhenEnvSet()
    {
        var vsDir = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(vsDir) || !Directory.Exists(vsDir))
        {
            return;
        }

        var liveHome = Path.Combine(_tempRoot, "live-home");
        var paths = new ToolkitPaths(liveHome);
        var reg = new InstallRegistryService(paths);
        var profile = reg.RegisterInstall(vsDir, alias: "live");
        var assets = new AssetIndexService(reg);
        var sim = new JsonPatchSimulatorService(reg, assets);
        var hygiene = new StorageHygieneService(paths);
        var exporter = new MergedAssetExportService(reg, sim, hygiene);

        var outDir = Path.Combine(_tempRoot, "live-dump");
        var report = exporter.ExportMergedAssets(new MergedAssetExportRequest(
            Version: profile.VersionId,
            Mode: "server",
            WorldKey: "live-smoke",
            OutputDir: outDir,
            IncludeUntouchedVanilla: false,
            TimeoutSeconds: 180));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.True(report.BlocksCount > 0, "Expected blocks snapshot to be non-empty.");
        Assert.True(report.ItemsCount > 0, "Expected items snapshot to be non-empty.");
        Assert.True(File.Exists(Path.Combine(outDir, MergedAssetExportService.ManifestFileName)));
        Assert.True(File.Exists(Path.Combine(outDir, "registry", "blocks.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "registry", "items.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "registry", "entities.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "registry", "grid-recipes.json")));
    }

    [Fact]
    public void DiffMode_DetectsMatchingAndMismatchedExports()
    {
        var left = Path.Combine(_tempRoot, "diff-left");
        var right = Path.Combine(_tempRoot, "diff-right");
        Directory.CreateDirectory(Path.Combine(left, "registry"));
        Directory.CreateDirectory(Path.Combine(left, "assets", "mymod"));
        Directory.CreateDirectory(Path.Combine(right, "registry"));
        Directory.CreateDirectory(Path.Combine(right, "assets", "mymod"));

        File.WriteAllText(Path.Combine(left, "registry", "blocks.json"), """[{"code":"mymod:stone"},{"code":"mymod:serveronly"}]""");
        File.WriteAllText(Path.Combine(right, "registry", "blocks.json"), """[{"code":"mymod:stone"},{"code":"mymod:clientonly"}]""");
        File.WriteAllText(Path.Combine(left, "registry", "items.json"), """["mymod:gem"]""");
        File.WriteAllText(Path.Combine(right, "registry", "items.json"), """["mymod:gem"]""");
        File.WriteAllText(Path.Combine(left, "registry", "grid-recipes.json"), """[{"name":"mymod:r1","output":"mymod:gem"},{"name":"mymod:r2","output":"mymod:only"},{"output":"mymod:outonly"}]""");
        File.WriteAllText(Path.Combine(right, "registry", "grid-recipes.json"), """[{"name":"mymod:r1","output":"mymod:gem"}]""");

        // Same JSON content with different whitespace -> must match after normalization
        File.WriteAllText(Path.Combine(left, "assets", "mymod", "same.json"), "{ code: \"same\", a: 1 }");
        File.WriteAllText(Path.Combine(right, "assets", "mymod", "same.json"), "{\"code\":\"same\",\"a\":1}");
        // Modified content and one-sided right asset
        File.WriteAllText(Path.Combine(left, "assets", "mymod", "changed.json"), """{"v":1}""");
        File.WriteAllText(Path.Combine(right, "assets", "mymod", "changed.json"), """{"v":2}""");
        File.WriteAllText(Path.Combine(right, "assets", "mymod", "only-right.json"), """{"v":3}""");

        var diffReport = _exporter.ExportMergedAssets(new MergedAssetExportRequest(
            Mode: "diff",
            OutputDir: left,
            CompareDir: right));

        Assert.False(diffReport.IsSuccess);
        Assert.False(diffReport.IncludesRuntimeCSharpMutations);
        Assert.Equal("diff", diffReport.Mode);
        Assert.Equal(2, diffReport.BlocksCount);
        Assert.Equal(0, diffReport.ItemsCount);
        Assert.Equal(2, diffReport.RecipesCount);
        Assert.Equal(2, diffReport.JsonAssetsWritten);
        Assert.Contains("Found 6 mismatch(es)", diffReport.SummaryMessage);
        Assert.Contains("mymod:r2->mymod:only", diffReport.SummaryMessage);
        Assert.Contains("->mymod:outonly", diffReport.SummaryMessage);
        Assert.Contains("mymod:serveronly", diffReport.SummaryMessage);
        Assert.Contains("mymod:clientonly", diffReport.SummaryMessage);
        Assert.Contains("mymod/changed.json", diffReport.SummaryMessage);
        Assert.Contains("mymod/only-right.json", diffReport.SummaryMessage);
        Assert.DoesNotContain("mymod/same.json", diffReport.SummaryMessage);

        // Single detail line still renders Samples: header
        var singleLeft = Path.Combine(_tempRoot, "diff-single-left");
        var singleRight = Path.Combine(_tempRoot, "diff-single-right");
        Directory.CreateDirectory(Path.Combine(singleLeft, "assets", "mymod"));
        Directory.CreateDirectory(Path.Combine(singleRight, "assets", "mymod"));
        File.WriteAllText(Path.Combine(singleLeft, "assets", "mymod", "a.json"), """{"v":1}""");
        var singleReport = _exporter.ExportMergedAssets(new MergedAssetExportRequest(
            Mode: "diff",
            OutputDir: singleLeft,
            CompareDir: singleRight));
        Assert.False(singleReport.IsSuccess);
        Assert.Contains("Samples:", singleReport.SummaryMessage);

        // Identical comparison passes with 0 mismatches
        var selfReport = _exporter.ExportMergedAssets(new MergedAssetExportRequest(
            Mode: "diff",
            OutputDir: left,
            CompareDir: left));
        Assert.True(selfReport.IsSuccess);
        Assert.Contains("0 mismatches", selfReport.SummaryMessage);
        Assert.DoesNotContain("Samples:", selfReport.SummaryMessage);
    }

    [Fact]
    public void DiffMode_RequiresExistingLeftAndRightDirectories()
    {
        var existing = Path.Combine(_tempRoot, "diff-exists");
        Directory.CreateDirectory(existing);
        Assert.Throws<InvalidOperationException>(() =>
            _exporter.ExportMergedAssets(new MergedAssetExportRequest(Mode: "diff", OutputDir: existing)));
        Assert.Throws<InvalidOperationException>(() =>
            _exporter.ExportMergedAssets(new MergedAssetExportRequest(
                Mode: "diff",
                OutputDir: existing,
                CompareDir: Path.Combine(_tempRoot, "missing"))));
    }
}
