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

        // Create a .zip mod with modinfo.json, an override patch, and a compatibility asset
        var modsDir = Path.Combine(gameDir, "Data", "Mods");
        Directory.CreateDirectory(modsDir);
        var zipPath = Path.Combine(modsDir, "samplemod_1.0.0.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{ modid: "samplemod", name: "Sample Mod", version: "1.0.0", type: "Content" }""");
            WriteZipEntry(zip, "assets/samplemod/compatibility/other/extra.json", """{ code: "compat-item", enabled: true }""");
            WriteZipEntry(zip, "assets/survival/patches/fallingblocks.json", """[{ op: "replace", path: "/0/value/name", value: "ModdedFalling", file: "blocktypes/soil/soil.json" }]""");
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
    public void AssetTools_ZeroMatches_ReturnsScopeAndFuzzyHints()
    {
        var (registry, profile) = CreateSyntheticInstall();
        var svc = new AssetIndexService(registry);
        svc.BuildOrRefreshIndex(profile, includeModPaths: true);
        var tools = new AssetTools(registry, svc);

        var result = tools.SearchAssets(query: "totally_nonexistent_xyz_asset");
        Assert.Contains("Total: 0", result);
        Assert.Contains("1.23.0-synth", result);
        Assert.Contains("Available domains", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssetIndexService_LivePre123Install_ReadsFallingBlocksAndConeAbilityFast()
    {
        const string livePath = @"L:\Vintage Story\VintagestoryPre1.23.0";
        if (!File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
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

        var cone = svc.ReadAsset(profile, "game:abilities/examples/cone-ability.json");
        Assert.Contains("AbilityAsset", cone.Content);
    }
}
