using System.Diagnostics;
using System.IO.Compression;
using FsCheck;
using FsCheck.Xunit;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class AssetIndexTests : IDisposable
{
    private readonly string _tempRoot;

    public AssetIndexTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_assets_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (InstallRegistryService Registry, VsInstallProfile Profile) CreateSyntheticInstall()
    {
        var home = Path.Combine(_tempRoot, "home");
        var gameDir = Path.Combine(_tempRoot, "vs_synth");
        Directory.CreateDirectory(gameDir);
        File.Copy(typeof(AssetIndexTests).Assembly.Location, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(gameDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var survivalPatches = Path.Combine(gameDir, "assets", "survival", "patches");
        Directory.CreateDirectory(survivalPatches);
        File.WriteAllText(Path.Combine(gameDir, "assets", "version-1.23.0-synth.txt"), "1.23.0-synth");
        File.WriteAllText(
            Path.Combine(survivalPatches, "fallingblocks.json"),
            """
            [
              // Vanilla relaxed JSON with unquoted keys & trailing comma
              {
                "op": "add",
                "path": "/behaviors/-",
                "value": { "name": "UnstableFalling", properties: { fallSound: "effect/rockslide", dustIntensity: 0.25, } },
                "file": "blocktypes/soil/soil.json",
              },
            ]
            """);

        var gameAbilities = Path.Combine(gameDir, "assets", "game", "abilities", "examples");
        Directory.CreateDirectory(gameAbilities);
        File.WriteAllText(
            Path.Combine(gameAbilities, "cone-ability.json"),
            """{"$type":"AbilityAsset","Id":"example-cone-ability","Cooldown":1.5}""");

        // Create an unpacked mod folder and a .zip mod with >2KB JSON entry
        var modsDir = Path.Combine(gameDir, "Data", "Mods");
        Directory.CreateDirectory(modsDir);

        var unpackedDir = Path.Combine(modsDir, "unpackedmod");
        var unpackedAssets = Path.Combine(unpackedDir, "assets", "unpackedmod", "recipes", "grid");
        Directory.CreateDirectory(unpackedAssets);
        File.WriteAllText(Path.Combine(unpackedDir, "modinfo.json"), """{ modid: "unpackedmod", name: "Unpacked Mod", version: "1.0.0" }""");
        File.WriteAllText(Path.Combine(unpackedAssets, "widget.json"), """{ code: "unpacked-widget-recipe", output: { type: "item", code: "unpackedmod:widget" } }""");

        var zipPath = Path.Combine(modsDir, "samplemod_1.0.0.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{ modid: "samplemod", name: "Sample Mod", version: "1.0.0", type: "Content" }""");
            WriteZipEntry(zip, "assets/samplemod/compatibility/other/extra.json", """{ code: "compat-item", enabled: true }""");
            WriteZipEntry(zip, "assets/survival/patches/fallingblocks.json", """[{ op: "replace", path: "/0/value/name", value: "ModdedFalling", file: "blocktypes/soil/soil.json" }]""");
            var padding = new string('x', 2200);
            WriteZipEntry(zip, "assets/samplemod/itemtypes/large.json", $$"""{ "pad": "{{padding}}", "lateMarker": "deep_zip_token_987" }""");
        }

        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(gameDir, setAsDefault: true);
        return (registry, profile);
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    [Fact]
    public void RelaxedJsonParser_ParsesUnquotedKeysCommentsAndTrailingCommas()
    {
        const string raw = """
            // Leading comment
            {
              "name": "UnstableFalling",
              properties: { fallSound: "effect/rockslide", dustIntensity: 0.25, }, /* inline */
            }
            """;

        var token = RelaxedJsonParser.Parse(raw);
        Assert.Equal("UnstableFalling", token["name"]?.Value<string>());
        Assert.Equal("effect/rockslide", token["properties"]?["fallSound"]?.Value<string>());

        var validation = RelaxedJsonParser.ValidateSyntax(raw);
        Assert.True(validation.IsValid);

        var strict = RelaxedJsonParser.NormalizeToStrictJson(raw);
        Assert.Contains("\"properties\"", strict);
        Assert.Contains("\"fallSound\"", strict);
    }

    [Fact]
    public void RelaxedJsonParser_InvalidJson_ReportsLineAndColumn()
    {
        const string bad = "{\n  \"a\": 1,\n  \"b\": [1, 2\n}";
        var validation = RelaxedJsonParser.ValidateSyntax(bad);
        Assert.False(validation.IsValid);
        Assert.True(validation.LineNumber >= 3);
        Assert.False(string.IsNullOrWhiteSpace(validation.ErrorMessage));
    }

    [Property(MaxTest = 50)]
    public bool RelaxedJsonParser_UnquotedIdentifierKeysAndComments_NormalizeCleanly(PositiveInt val)
    {
        var raw = $"// comment\n{{ unquotedKey: {val.Get}, nested: {{ flag: true, }}, }}";
        var strict = RelaxedJsonParser.NormalizeToStrictJson(raw);
        var reparsed = System.Text.Json.JsonDocument.Parse(strict);
        return reparsed.RootElement.GetProperty("unquotedKey").GetInt32() == val.Get;
    }

    [Fact]
    public void AssetIndexService_IndexesVanillaAndZipMods_AndReadsFromBoth()
    {
        var (registry, profile) = CreateSyntheticInstall();
        var svc = new AssetIndexService(registry);

        var stats = svc.BuildOrRefreshIndex(profile, includeModPaths: true);
        Assert.True(stats.TotalAssets >= 4);
        Assert.True(stats.ModZipCount >= 1);

        var compatHits = svc.SearchAssets(profile, query: "compat-item", domain: "samplemod", category: "compatibility");
        Assert.Equal(1, compatHits.TotalMatches);
        Assert.Equal("samplemod", compatHits.Items[0].SourceModId);

        var zipRead = svc.ReadAsset(profile, "samplemod:compatibility/other/extra.json", normalizeJson: true);
        Assert.Contains("\"compat-item\"", zipRead.Content);
        Assert.Equal("samplemod", zipRead.SourceModId);

        var vanillaRead = svc.ReadAsset(profile, "survival:patches/fallingblocks.json", sourceModId: "vanilla", normalizeJson: true);
        Assert.Contains("UnstableFalling", vanillaRead.Content);

        var modOverrideRead = svc.ReadAsset(profile, "survival:patches/fallingblocks.json", sourceModId: "samplemod", normalizeJson: true);
        Assert.Contains("ModdedFalling", modOverrideRead.Content);
    }

    [Fact]
    public void RelaxedJsonParser_TrailingGarbageOrExtraBrace_IsInvalid()
    {
        var extraBrace = RelaxedJsonParser.ValidateSyntax("""{"a": 1}}""");
        Assert.False(extraBrace.IsValid);

        var trailingText = RelaxedJsonParser.ValidateSyntax("""{"a": 1} garbage""");
        Assert.False(trailingText.IsValid);
    }

    [Fact]
    public void AssetIndexService_VanillaCacheUpgradesWhenIncludeModPathsRequested_AndIndexesUnpackedAndLargeZip()
    {
        var (registry, profile) = CreateSyntheticInstall();
        var svc = new AssetIndexService(registry);

        svc.BuildOrRefreshIndex(profile, includeModPaths: false);
        Assert.Equal(0, svc.SearchAssets(profile, query: "compat-item", includeModPathsIfBuilding: false).TotalMatches);

        var zipHit = svc.SearchAssets(profile, query: "deep_zip_token_987", includeModPathsIfBuilding: true);
        Assert.Equal(1, zipHit.TotalMatches);

        var unpackedHit = svc.SearchAssets(profile, query: "unpacked-widget-recipe", includeModPathsIfBuilding: true);
        Assert.Equal(1, unpackedHit.TotalMatches);
        Assert.Equal("unpackedmod", unpackedHit.Items[0].SourceModId);
    }

    [Fact]
    public async Task AssetIndexService_ConcurrentRebuild_DoesNotThrow()
    {
        var (registry, profile) = CreateSyntheticInstall();
        var svc = new AssetIndexService(registry);
        await Task.WhenAll(
            Task.Run(() => svc.BuildOrRefreshIndex(profile, includeModPaths: true)),
            Task.Run(() => svc.BuildOrRefreshIndex(profile, includeModPaths: true)));
        Assert.True(svc.SearchAssets(profile, query: "fallingblocks").TotalMatches >= 1);
    }

    [Fact]
    public void AssetTools_ZeroMatches_ReturnsScopeAndFuzzySuggestions()
    {
        var (registry, profile) = CreateSyntheticInstall();
        var svc = new AssetIndexService(registry);
        svc.BuildOrRefreshIndex(profile, includeModPaths: true);
        var tools = new AssetTools(registry, svc);

        var result = tools.SearchAssets(query: "falingblocks");
        Assert.Contains("Total: 0", result);
        Assert.Contains("1.23.0-synth", result);
        Assert.Contains("Did you mean", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fallingblocks", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssetIndexService_LiveInstallFromEnv_WhenPresent_ReadsFallingBlocksFast()
    {
        var livePath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(livePath) || !File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
        {
            return;
        }

        var home = Path.Combine(_tempRoot, "home_live");
        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(livePath, setAsDefault: true);
        var svc = new AssetIndexService(registry);

        var stats = svc.BuildOrRefreshIndex(profile, includeModPaths: false);
        Assert.True(stats.TotalAssets > 1000);

        var sw = Stopwatch.StartNew();
        var search = svc.SearchAssets(profile, query: "fallingblocks", domain: "survival", category: "patches");
        sw.Stop();
        Assert.True(search.TotalMatches >= 1);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected fast SQLite search, took {sw.ElapsedMilliseconds}ms");

        var falling = svc.ReadAsset(profile, "survival:patches/fallingblocks.json", normalizeJson: true);
        Assert.Contains("UnstableFalling", falling.Content);
    }
}
