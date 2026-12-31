using System.Diagnostics;
using System.IO.Compression;
using FsCheck;
using FsCheck.Xunit;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Validation;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class ModValidatorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly ApiIndexService _apiIndex;
    private readonly ModValidatorService _validator;

    public ModValidatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_val_" + Guid.NewGuid().ToString("N"));
        _homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_homeDir);

        _registry = new InstallRegistryService(new ToolkitPaths(_homeDir));
        _assetIndex = new AssetIndexService(_registry);
        _apiIndex = new ApiIndexService(_registry);
        _validator = new ModValidatorService(_registry, _assetIndex, _apiIndex);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Property(MaxTest = 60)]
    public bool WildcardSubsume_GlobalStarAlwaysSubsumesAnyPattern(NonEmptyString pattern)
    {
        var p = pattern.Get.Replace('\0', 'a');
        return WildcardReachabilityAnalyzer.DoesPatternSubsume("*", p)
            && WildcardReachabilityAnalyzer.DoesPatternSubsume(p, p);
    }

    [Fact]
    public void WildcardSubsume_DistinguishesTrueShadowingFromDisjointPatterns()
    {
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("*", "*-copper"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("rock-*", "rock-granite"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("rock-*", "rock-granite-*"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("*-*", "rock-granite-cobble"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("rock-granite", "rock-*"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("*-copper", "pickaxe-*"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("*copper*", "*"));
    }

    [Fact]
    public void Validate_ScaffoldedMods_PassWithZeroErrors()
    {
        var scaffolder = new ModScaffolderService();
        foreach (var (id, type, side) in new[] { ("oktheme", "theme", "Universal"), ("okcontent", "content", "Universal"), ("okcode", "code", "Server") })
        {
            var dir = Path.Combine(_tempRoot, id);
            scaffolder.Scaffold(new ScaffoldRequest(dir, id, id, TemplateType: type, Side: side));
            var report = _validator.ValidateMod(dir, buildCode: false);
            Assert.True(report.IsValid, $"Expected valid mod '{id}', got errors: {string.Join("; ", report.Diagnostics.Where(d => d.Severity == ValidationSeverity.Error).Select(d => $"{d.RuleId}: {d.Message}"))}");
        }
    }

    [Fact]
    public void Validate_InvalidModInfoAndJsonSyntax_ReportsExactRules()
    {
        var dir = Path.Combine(_tempRoot, "bad_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "badmod", "blocktypes"));
        Directory.CreateDirectory(Path.Combine(dir, "obj"));

        // Invalid modid + invalid semver
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
        {
          "type": "Content",
          "modid": "Bad-Mod_1",
          "name": "Bad Mod",
          "version": "not-a-semver",
          "dependencies": { "game": "bad.ver" }
        }
        """);

        // Valid relaxed JSON (unquoted keys, comments, trailing comma) should PASS
        File.WriteAllText(Path.Combine(dir, "assets", "badmod", "blocktypes", "relaxed.json"), """
        {
          // comment allowed
          code: "relaxedblock",
          creativeinventory: { general: ["*"], },
        }
        """);

        // Invalid JSON with trailing brace should FAIL
        File.WriteAllText(Path.Combine(dir, "assets", "badmod", "blocktypes", "broken.json"), """
        { "code": "broken" }}
        """);

        // Broken JSON inside obj/ MUST be ignored
        File.WriteAllText(Path.Combine(dir, "obj", "project.assets.json"), "{ invalid");

        var report = _validator.ValidateMod(dir, version: "unregistered-version", buildCode: false);
        Assert.False(report.IsValid);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MODINFO-INVALID-ID" && d.Severity == ValidationSeverity.Error);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MODINFO-SEMVER");
        Assert.Contains(report.Diagnostics, d => d.RuleId == "JSON-SYNTAX" && d.FilePath.Contains("broken.json"));
        Assert.DoesNotContain(report.Diagnostics, d => d.FilePath.Contains("relaxed.json") && d.RuleId == "JSON-SYNTAX");
        Assert.DoesNotContain(report.Diagnostics, d => d.FilePath.Contains("project.assets.json"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "INSTALL-UNREGISTERED" && d.Severity == ValidationSeverity.Info);
    }

    [Fact]
    public void Validate_ByTypeReachabilityAndVariantExplosion_DetectsBoth()
    {
        var dir = Path.Combine(_tempRoot, "bytype_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "bytypemod", "blocktypes"));
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
        { "type": "Content", "modid": "bytypemod", "name": "ByType Mod", "version": "1.0.0" }
        """);

        File.WriteAllText(Path.Combine(dir, "assets", "bytypemod", "blocktypes", "shadowed.json"), """
        {
          code: "testrock",
          variantgroups: [
            { code: "a", states: ["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20"] },
            { code: "b", states: ["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20"] },
            { code: "c", states: ["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20","21","22","23","24","25","26"] }
          ],
          resistanceByType: {
            "*": 1.0,
            "*-copper": 5.0
          },
          texturesByType: {
            "rock-granite": { all: { base: "bytypemod:block/ok" } },
            "rock-*": { all: { base: "bytypemod:block/ok" } },
            "*": { all: { base: "bytypemod:block/ok" } }
          }
        }
        """);

        var report = _validator.ValidateMod(dir, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "UNREACHABLE-BYTYPE-BRANCH" && d.Message.Contains("*-copper"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "UNREACHABLE-BYTYPE-BRANCH" && d.Message.Contains("texturesByType"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "VARIANT-EXPLOSION" && d.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void Validate_EntityMultiplyDomainAndMissingAssetRefs_ReportsWithHelpfulHints()
    {
        var dir = Path.Combine(_tempRoot, "refs_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "refsmod", "entities"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "refsmod", "blocktypes"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "refsmod", "textures", "block"));
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
        { "type": "Content", "modid": "refsmod", "name": "Refs Mod", "version": "1.0.0" }
        """);
        File.WriteAllBytes(Path.Combine(dir, "assets", "refsmod", "textures", "block", "custom.png"), [1, 2, 3]);

        File.WriteAllText(Path.Combine(dir, "assets", "refsmod", "entities", "critter.json"), """
        {
          code: "critter",
          server: {
            behaviors: [
              {
                code: "multiply",
                requiresNearbyEntityCodes: ["pig-male", "game:pig-female"],
                spawnEntityCode: "pig-piglet"
              }
            ]
          }
        }
        """);

        File.WriteAllText(Path.Combine(dir, "assets", "refsmod", "blocktypes", "myblock.json"), """
        {
          code: "myblock",
          textures: {
            side: { base: "block/custom" },
            top: { base: "refsmod:block/{variant}" },
            bottom: { base: "refsmod:block/missingtex" },
            inherited: { base: "inherit" }
          },
          texturesByType: {
            "*-extra": {
              all: { base: "refsmod:block/missingbytype" }
            }
          },
          sounds: {
            walk: "walk/customstep",
            place: { path: "refsmod:block/missingsound" }
          }
        }
        """);
        Directory.CreateDirectory(Path.Combine(dir, "assets", "refsmod", "sounds", "walk"));
        File.WriteAllBytes(Path.Combine(dir, "assets", "refsmod", "sounds", "walk", "customstep1.ogg"), [1, 2, 3]);

        var report = _validator.ValidateMod(dir, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-ENTITY-MULTIPLY-DOMAIN" && d.Message.Contains("pig-male"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-ENTITY-MULTIPLY-DOMAIN" && d.Message.Contains("pig-piglet"));
        // Unprefixed 'block/custom' resolves to asset's own domain (refsmod:textures/block/custom.png) -> NO warning!
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("block/custom"));
        // 'inherit' sentinel and numbered sound prefix 'walk/customstep' -> customstep1.ogg -> NO warning!
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("inherit"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("customstep"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("missingtex"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("missingbytype"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("missingsound"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("{variant}"));
    }

    [Fact]
    public void Validate_LangAssets_WarnsWhenEnJsonOrTabNameMissing()
    {
        var missingLangDir = Path.Combine(_tempRoot, "nolang_mod");
        Directory.CreateDirectory(Path.Combine(missingLangDir, "assets", "nolangmod", "itemtypes"));
        File.WriteAllText(Path.Combine(missingLangDir, "modinfo.json"), """
        { "type": "Content", "modid": "nolangmod", "name": "No Lang Mod", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(missingLangDir, "assets", "nolangmod", "itemtypes", "herb.json"), """
        { code: "herb", creativeinventory: { nolangmod: ["*"] } }
        """);

        var missingReport = _validator.ValidateMod(missingLangDir, buildCode: false);
        Assert.Contains(missingReport.Diagnostics, d => d.RuleId == "LANG-EN-MISSING" && d.Severity == ValidationSeverity.Warning);

        // Add en.json without tabname-nolangmod -> LANG-TABNAME-MISSING
        Directory.CreateDirectory(Path.Combine(missingLangDir, "assets", "nolangmod", "lang"));
        var enPath = Path.Combine(missingLangDir, "assets", "nolangmod", "lang", "en.json");
        File.WriteAllText(enPath, """{ "item-herb": "Herb" }""");
        var missingTabReport = _validator.ValidateMod(missingLangDir, buildCode: false);
        Assert.DoesNotContain(missingTabReport.Diagnostics, d => d.RuleId == "LANG-EN-MISSING");
        Assert.Contains(missingTabReport.Diagnostics, d => d.RuleId == "LANG-TABNAME-MISSING" && d.Message.Contains("tabname-nolangmod"));

        // Add tabname-nolangmod -> clean
        File.WriteAllText(enPath, """{ "item-herb": "Herb", "tabname-nolangmod": "No Lang Mod" }""");
        var cleanReport = _validator.ValidateMod(missingLangDir, buildCode: false);
        Assert.DoesNotContain(cleanReport.Diagnostics, d => d.RuleId == "LANG-EN-MISSING");
        Assert.DoesNotContain(cleanReport.Diagnostics, d => d.RuleId == "LANG-TABNAME-MISSING");

        // Also detect tab usage via creativeinventorystacks array when tabname is absent
        File.WriteAllText(Path.Combine(missingLangDir, "assets", "nolangmod", "itemtypes", "herb.json"), """
        { code: "herb", creativeinventorystacks: [ { tabs: ["nolangmod"], stacks: [] } ] }
        """);
        File.WriteAllText(enPath, """{ "item-herb": "Herb" }""");
        var stacksReport = _validator.ValidateMod(missingLangDir, buildCode: false);
        Assert.Contains(stacksReport.Diagnostics, d => d.RuleId == "LANG-TABNAME-MISSING");
    }

    [Fact]
    public void Validate_ZipArchive_DetectsBundledGameDllAndValidatesAssets()
    {
        var zipPath = Path.Combine(_tempRoot, "packaged.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{ "type": "Code", "modid": "zipmod", "name": "Zip Mod", "version": "1.0.0" }""");
            WriteZipEntry(zip, "VintagestoryAPI.dll", "fake");
            WriteZipEntry(zip, "assets/zipmod/blocktypes/b.json", """{ "code": "b", "dropsByType": { "*": [], "b-1": [] } }""");
        }

        var report = _validator.ValidateMod(zipPath, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "PACKAGED-GAME-DLL" && d.Severity == ValidationSeverity.Warning);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "UNREACHABLE-BYTYPE-BRANCH");
    }

    [Fact]
    public void Validate_CilSideIsolation_CatchesServerAndUniversalViolationsWithoutFalsePositives()
    {
        var stubDll = CompileStubVsAssembly(Path.Combine(_tempRoot, "stubs"));

        // 1. Server mod touching Vintagestory.API.Client -> VIOLATION
        var serverModDir = CompileModAssembly(
            Path.Combine(_tempRoot, "srv_bad"),
            stubDll,
            "srvbad",
            "Server",
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Client;
            public class SrvBadMod : ModSystem
            {
                public void Touch(ICoreClientAPI c) => c.ShowChat();
            }
            """);
        var srvReport = _validator.ValidateMod(serverModDir, buildCode: false);
        Assert.Contains(srvReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Severity == ValidationSeverity.Error);

        // 2. Universal mod with StartServerSide -> private helper -> Cairo.Context -> VIOLATION
        var uniTransitiveDir = CompileModAssembly(
            Path.Combine(_tempRoot, "uni_trans"),
            stubDll,
            "unitrans",
            "Universal",
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Server;
            public class UniTransMod : ModSystem
            {
                public override void StartServerSide(ICoreServerAPI api) => Helper();
                private void Helper() { var ctx = new Cairo.Context(); ctx.Paint(); }
            }
            """);
        var transReport = _validator.ValidateMod(uniTransitiveDir, buildCode: false);
        Assert.Contains(transReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("Cairo.Context"));

        // 3. Universal mod referencing GuiDialog directly inside Start(ICoreAPI) -> VIOLATION
        var uniStartDir = CompileModAssembly(
            Path.Combine(_tempRoot, "uni_start"),
            stubDll,
            "unistart",
            "Universal",
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Client;
            public class UniStartMod : ModSystem
            {
                public override void Start(ICoreAPI api)
                {
                    if (api.Side == EnumAppSide.Client)
                    {
                        var d = new GuiDialog();
                        d.TryOpen();
                    }
                }
            }
            """);
        var startReport = _validator.ValidateMod(uniStartDir, buildCode: false);
        Assert.Contains(startReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("GuiDialog"));

        // 4. Clean Universal mod isolating ICoreClientAPI + GuiDialog + Cairo inside StartClientSide -> ZERO VIOLATIONS
        var uniCleanDir = CompileModAssembly(
            Path.Combine(_tempRoot, "uni_clean"),
            stubDll,
            "uniclean",
            "Universal",
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Client;
            using Vintagestory.API.Server;
            public class UniCleanMod : ModSystem
            {
                public override void Start(ICoreAPI api) { Vintagestory.API.Client.INetworkChannel ch = null!; _ = ch; }
                public override void StartServerSide(ICoreServerAPI api) { }
                public override void StartClientSide(ICoreClientAPI api)
                {
                    api.ShowChat();
                    var d = new MyDialog();
                    d.Render();
                }
            }
            public class MyDialog : GuiDialog
            {
                public void Render() { var c = new Cairo.Context(); c.Paint(); }
            }
            """);
        var cleanReport = _validator.ValidateMod(uniCleanDir, buildCode: false);
        Assert.DoesNotContain(cleanReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION");
        Assert.True(cleanReport.IsValid, string.Join("; ", cleanReport.Diagnostics.Select(d => $"{d.RuleId}: {d.Message}")));

        // 5. Universal BlockEntityContainer subclass touching OpenTK in Initialize + generic MethodSpecification in Start -> VIOLATIONS
        var uniBeDir = CompileModAssembly(
            Path.Combine(_tempRoot, "uni_be"),
            stubDll,
            "unibe",
            "Universal",
            """
            using Vintagestory.API.Common;
            using Vintagestory.GameContent;
            public class MyChest : BlockEntityContainer
            {
                public override void Initialize(ICoreAPI api)
                {
                    OpenTK.Graphics.GL.Clear();
                }
            }
            public class GenericCallMod : ModSystem
            {
                public override void Start(ICoreAPI api) => Touch<Cairo.Context>();
                private void Touch<T>() { }
            }
            """);
        var beReport = _validator.ValidateMod(uniBeDir, buildCode: false);
        Assert.Contains(beReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("OpenTK.Graphics.GL"));
        Assert.Contains(beReport.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("Cairo.Context"));
    }

    [Fact]
    public void Validate_CaseInsensitiveVariantGroupsAndMissingModInfo_Detected()
    {
        var dir = Path.Combine(_tempRoot, "no_modinfo");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "nomod", "blocktypes"));
        File.WriteAllText(Path.Combine(dir, "assets", "nomod", "blocktypes", "huge.json"), """
        {
          code: "huge",
          variantGroups: [
            { code: "a", states: ["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20","21","22","23","24","25","26","27","28","29","30","31","32","33","34","35","36","37","38","39","40","41","42","43","44","45","46","47","48","49","50","51","52","53","54","55","56","57","58","59","60","61","62","63","64","65","66","67","68","69","70","71","72","73","74","75","76","77","78","79","80","81","82","83","84","85","86","87","88","89","90","91","92","93","94","95","96","97","98","99","100","101"] },
            { code: "b", states: ["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20","21","22","23","24","25","26","27","28","29","30","31","32","33","34","35","36","37","38","39","40","41","42","43","44","45","46","47","48","49","50","51","52","53","54","55","56","57","58","59","60","61","62","63","64","65","66","67","68","69","70","71","72","73","74","75","76","77","78","79","80","81","82","83","84","85","86","87","88","89","90","91","92","93","94","95","96","97","98","99","100","101"] }
          ]
        }
        """);

        var report = _validator.ValidateMod(dir, version: "unregistered", buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MODINFO-MISSING" && d.Severity == ValidationSeverity.Error);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "VARIANT-EXPLOSION" && d.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void Validate_Live123DollarType_ValidatesAgainstIndexedApi()
    {
        var vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(vsPath) || !File.Exists(Path.Combine(vsPath, "VintagestoryAPI.dll")))
        {
            return;
        }

        var profile = _registry.RegisterInstall(vsPath, "live", setAsDefault: true);
        if (!profile.VersionId.StartsWith("1.23.", StringComparison.OrdinalIgnoreCase))
        {
            return; // AbilityAsset / 1.23 $type validation applies to 1.23+ installs
        }

        var dir = Path.Combine(_tempRoot, "ability_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "abmod", "abilities"));
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
        { "type": "Content", "modid": "abmod", "name": "Ab Mod", "version": "1.0.0" }
        """);
        File.WriteAllText(Path.Combine(dir, "assets", "abmod", "abilities", "test.json"), """
        {
          "$type": "AbilityAsset",
          "Id": "test",
          "Action": { "$type": "ConeActionDefinitonTypo" }
        }
        """);

        var report = _validator.ValidateMod(dir, version: "live", buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-INVALID-DOLLAR-TYPE" && d.Message.Contains("ConeActionDefinitonTypo"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "1.23-INVALID-DOLLAR-TYPE" && d.Message.Contains("AbilityAsset"));
    }

    [Fact]
    public void ValidateMod_ZipSkipsIgnoredDirs_AndDollarTypeAcceptsModOwnDllTypes()
    {
        var fakeGame = Path.Combine(_tempRoot, "fake_vs_game");
        Directory.CreateDirectory(fakeGame);
        File.Copy(typeof(InstallRegistryService).Assembly.Location, Path.Combine(fakeGame, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(fakeGame, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        _registry.RegisterInstall(fakeGame, "synth123", setAsDefault: true);

        var zipPath = Path.Combine(_tempRoot, "custom_dollar_mod.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{ "type": "Code", "modid": "customdollar", "name": "Custom Dollar", "version": "1.0.0" }""");
            WriteZipEntry(zip, "obj/project.assets.json", "{ broken json in obj");
            WriteZipEntry(zip, "bin/Debug/junk.json", "{ broken json in bin");
            zip.CreateEntryFromFile(typeof(ModValidatorTests).Assembly.Location, "CustomDollarMod.dll");
            WriteZipEntry(zip, "assets/customdollar/abilities/test.json", """
            {
              "$type": "VSModToolkit.Tests.ModValidatorTests",
              "Action": { "$type": "MyCustomMod.DoesNotExistDefinition" }
            }
            """);
        }

        var report = _validator.ValidateMod(zipPath, version: "synth123", buildCode: false);
        Assert.DoesNotContain(report.Diagnostics, d => d.FilePath.Contains("project.assets.json") || d.FilePath.Contains("junk.json"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "1.23-INVALID-DOLLAR-TYPE" && d.Message.Contains("ModValidatorTests"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-INVALID-DOLLAR-TYPE" && d.Message.Contains("DoesNotExistDefinition"));
    }

    [Fact]
    public void Validate_LoadFromPropertiesVariantExplosion_AndTailoredAllowedVariantsSuggestion()
    {
        var dir = Path.Combine(_tempRoot, "lfp_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "lfpmod", "worldproperties"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "lfpmod", "blocktypes"));
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
            { "type": "Content", "modid": "lfpmod", "name": "LFP Mod", "version": "1.0.0" }
            """);

        var variants120 = string.Join(",", Enumerable.Range(1, 120).Select(i => $$"""{"code":"m{{i}}"}"""));
        File.WriteAllText(Path.Combine(dir, "assets", "lfpmod", "worldproperties", "metals.json"), $$"""
            { "code": "metals", "variants": [{{variants120}}] }
            """);

        File.WriteAllText(Path.Combine(dir, "assets", "lfpmod", "blocktypes", "heavy.json"), """
            {
              "code": "heavy",
              "variantgroups": [
                { "code": "metal1", "loadFromProperties": "metals" },
                { "code": "metal2", "loadFromProperties": "lfpmod:metals" }
              ],
              "allowedVariants": ["heavy-m1-m1"]
            }
            """);

        var report = _validator.ValidateMod(dir, buildCode: false);
        var diag = Assert.Single(report.Diagnostics, d => d.RuleId == "VARIANT-EXPLOSION");
        Assert.Contains("variantgroups expands to", diag.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("before filtering", diag.Suggestion ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_CilSideIsolation_CatchesAsyncMoveNextAndHelperClassClientFields()
    {
        var stubDll = CompileStubVsAssembly(Path.Combine(_tempRoot, "stubs_async"));
        var modDir = CompileModAssembly(
            Path.Combine(_tempRoot, "uni_async_helper"),
            stubDll,
            "uniasync",
            "Universal",
            """
            using System.Threading.Tasks;
            using Vintagestory.API.Common;
            using Vintagestory.API.Client;
            using Vintagestory.API.Server;

            public class ServerHelperWithClientField
            {
                public GuiDialog? HiddenDialog;
                public void Ping() { }
            }

            public class UniAsyncMod : ModSystem
            {
                public override void StartServerSide(ICoreServerAPI api)
                {
                    var h = new ServerHelperWithClientField();
                    h.Ping();
                    _ = RunAsync();
                }

                private async Task RunAsync()
                {
                    await Task.Yield();
                    var ctx = new Cairo.Context();
                    ctx.Paint();
                }
            }
            """);

        var report = _validator.ValidateMod(modDir, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("Cairo.Context"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-SIDE-VIOLATION" && d.Message.Contains("GuiDialog"));
    }

    private static string CompileStubVsAssembly(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "VsStubs.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dir, "Stubs.cs"), """
        namespace Vintagestory.API.Common
        {
            public enum EnumAppSide { Server = 1, Client = 2, Universal = 3 }
            public interface ICoreAPI { EnumAppSide Side { get; } }
            public abstract class ModSystem
            {
                public virtual void Start(ICoreAPI api) { }
                public virtual void StartServerSide(Vintagestory.API.Server.ICoreServerAPI api) { }
                public virtual void StartClientSide(Vintagestory.API.Client.ICoreClientAPI api) { }
            }
        }
        namespace Vintagestory.API.Server
        {
            public interface ICoreServerAPI : Vintagestory.API.Common.ICoreAPI { }
        }
        namespace Vintagestory.API.Client
        {
            public interface ICoreClientAPI : Vintagestory.API.Common.ICoreAPI { void ShowChat(); }
            public interface INetworkChannel { }
            public class GuiDialog { public void TryOpen() { } }
        }
        namespace Cairo
        {
            public class Context { public void Paint() { } }
        }
        namespace OpenTK.Graphics
        {
            public static class GL { public static void Clear() { } }
        }
        namespace Vintagestory.GameContent
        {
            public class BlockEntityContainer
            {
                public virtual void Initialize(Vintagestory.API.Common.ICoreAPI api) { }
            }
        }
        """);

        var outDir = Path.Combine(dir, "out");
        RunDotnetBuild(Path.Combine(dir, "VsStubs.csproj"), outDir);
        return Path.Combine(outDir, "VsStubs.dll");
    }

    private static string CompileModAssembly(string dir, string stubDll, string modId, string side, string sourceCode)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "modinfo.json"),
            $$"""{ "type": "Code", "modid": "{{modId}}", "name": "{{modId}}", "version": "1.0.0", "side": "{{side}}" }""");
        File.WriteAllText(Path.Combine(dir, $"{modId}.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="VsStubs">
              <HintPath>{stubDll}</HintPath>
              <Private>false</Private>
            </Reference>
          </ItemGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dir, "Mod.cs"), sourceCode);
        var buildOut = Path.Combine(dir, "build_out");
        RunDotnetBuild(Path.Combine(dir, $"{modId}.csproj"), buildOut);
        File.Copy(Path.Combine(buildOut, $"{modId}.dll"), Path.Combine(dir, $"{modId}.dll"), overwrite: true);
        Directory.Delete(buildOut, recursive: true);
        return dir;
    }

    private static void RunDotnetBuild(string csproj, string outDir)
    {
        var psi = new ProcessStartInfo("dotnet", $"build \"{csproj}\" --nologo -c Release -o \"{outDir}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);
        Assert.True(proc.ExitCode == 0, $"Build failed for {csproj}:\n{stdout}\n{stderr}");
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var sw = new StreamWriter(entry.Open());
        sw.Write(content);
    }

    [Fact]
    public void WildcardReachability_CoversRegexLiterals_AddCombine_WorldProps_AndOverflow()
    {
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("", "a"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("a", ""));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("***", "anything"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("@exact", "@exact"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("@exact", "@other"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("a", "@a"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("ab*cd", "abXYZcd"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("ab*cd", "abXYZce"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("foo**", "fooBAR"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("foo*", "FOObar"));
        Assert.True(WildcardReachabilityAnalyzer.DoesPatternSubsume("a*b*c", "axxbxxbxxc"));
        Assert.False(WildcardReachabilityAnalyzer.DoesPatternSubsume("a*b*c", "axxbxxd"));

        // Variant explosion with Add combine, overflow, allowedVariants/skipVariants hint, and loadFromPropertiesCombine
        var diags = new List<ValidationDiagnostic>();
        var json = Newtonsoft.Json.Linq.JObject.Parse("""
        {
          "variantgroups": [
            { "code": "a", "states": ["1","2"], "loadFromProperties": "game:block/wood", "loadFromPropertiesCombine": ["mod:extra", " "] },
            { "code": "b", "combine": "Add", "states": ["x","y","z"] },
            { "code": "c", "states": ["1","2","3","4","5","6","7","8","9","10"] },
            { "code": "d", "states": ["1","2","3","4","5","6","7","8","9","10"] },
            { "code": "e", "states": ["1","2","3","4","5","6","7","8","9","10"] },
            { "code": "f", "states": ["1","2","3","4","5","6","7","8","9","10"] }
          ],
          "allowedVariants": ["a-1"]
        }
        """);
        WildcardReachabilityAnalyzer.AnalyzeAsset("assets/m/blocktypes/big.json", json, diags, key => key == "game:block/wood" ? 3 : 2);
        var exp = Assert.Single(diags, d => d.RuleId == "VARIANT-EXPLOSION");
        Assert.Contains($">{10_000:N0}", exp.Message);
        Assert.Contains("still expands before filtering", exp.Suggestion);

        // CountVariantGroupStates returns states count when resolver is null
        var vgObj = (Newtonsoft.Json.Linq.JObject)((Newtonsoft.Json.Linq.JArray)json["variantgroups"]!)[0];
        Assert.Equal(2, WildcardReachabilityAnalyzer.CountVariantGroupStates(vgObj, null));
        Assert.Equal(7, WildcardReachabilityAnalyzer.CountVariantGroupStates(vgObj, key => key == "game:block/wood" ? 3 : 2));

        // Exact threshold boundary (10,000 does NOT warn; 10,001 DOES warn)
        var exactDiags = new List<ValidationDiagnostic>();
        var exactJson = Newtonsoft.Json.Linq.JObject.Parse($$"""
        { "variantgroups": [ { "code": "a", "states": [{{string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"{i}\""))}}] }, { "code": "b", "states": [{{string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"{i}\""))}}] } ] }
        """);
        WildcardReachabilityAnalyzer.AnalyzeAsset("assets/m/blocktypes/ok.json", exactJson, exactDiags);
        Assert.Empty(exactDiags);
    }

    [Fact]
    public void Validate_SideFlags_EntityMultiplyArrays_AndAssetRefEdgeCases()
    {
        var dir = Path.Combine(_tempRoot, "edge_mod");
        Directory.CreateDirectory(Path.Combine(dir, "assets", "edgemod", "entities"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "edgemod", "blocktypes"));
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """
        {
          "type": "Content",
          "modid": "edgemod",
          "name": "Edge Mod",
          "version": "1.0.0",
          "side": "Server",
          "requiredOnClient": false,
          "requiredOnServer": true,
          "dependencies": { "game": "*" }
        }
        """);
        File.WriteAllText(Path.Combine(dir, "assets", "edgemod", "entities", "e.json"), """
        {
          "code": "e",
          "server": {
            "behaviors": [
              {
                "code": "multiply",
                "requiresNearbyEntityCodes": ["", "game:ok", "mod:{var}", "bare-code", 123]
              }
            ]
          }
        }
        """);
        File.WriteAllText(Path.Combine(dir, "assets", "edgemod", "blocktypes", "b.json"), """
        {
          "code": "b",
          "textures": {
            "a": { "base": "edgemod:block/missing1" },
            "b": { "base": "game:block/skipped" },
            "c": { "base": "edgemod:block/{dynamic}" }
          }
        }
        """);

        var report = _validator.ValidateMod(dir, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "1.23-ENTITY-MULTIPLY-DOMAIN" && d.Message.Contains("bare-code"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "1.23-ENTITY-MULTIPLY-DOMAIN" && d.Message.Contains("game:ok"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "1.23-ENTITY-MULTIPLY-DOMAIN" && d.Message.Contains("{var}"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("missing1"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "MISSING-ASSET-REF" && d.Message.Contains("{dynamic}"));
    }

    [Fact]
    public void Validate_StrayScripts_EmitsWarning_InDirectoryAndZip()
    {
        var dir = Path.Combine(_tempRoot, "stray_scripts");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "modinfo.json"), """{ "type": "Content", "modid": "straymod", "name": "Stray", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(dir, "tool.py"), "print('hi')");
        File.WriteAllText(Path.Combine(dir, "run.ps1"), "Write-Host hi");

        var dirReport = _validator.ValidateMod(dir, buildCode: false);
        Assert.Contains(dirReport.Diagnostics, d => d.RuleId == "MOD-STRAY-SCRIPT" && d.Severity == ValidationSeverity.Warning && d.FilePath == "tool.py");
        Assert.Contains(dirReport.Diagnostics, d => d.RuleId == "MOD-STRAY-SCRIPT" && d.Severity == ValidationSeverity.Warning && d.FilePath == "run.ps1");

        var zipPath = Path.Combine(_tempRoot, "stray_scripts.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{ "type": "Content", "modid": "straymod", "name": "Stray", "version": "1.0.0" }""");
            WriteZipEntry(zip, "patch.sh", "echo hi");
        }
        var zipReport = _validator.ValidateMod(zipPath, buildCode: false);
        Assert.Contains(zipReport.Diagnostics, d => d.RuleId == "MOD-STRAY-SCRIPT" && d.Severity == ValidationSeverity.Warning && d.FilePath == "patch.sh");
    }

    [Fact]
    public void ValidationTools_InvalidAndMissingModPath_ReturnsActionableError()
    {
        var tools = new VSModToolkit.Core.Tools.ValidationTools(_validator);
        var emptyErr = tools.ValidateMod(modPath: "");
        Assert.StartsWith("ERROR:", emptyErr);
        Assert.Contains("modPath", emptyErr);

        var missingErr = tools.ValidateMod(modPath: Path.Combine(_tempRoot, "does-not-exist"));
        Assert.StartsWith("ERROR:", missingErr);
        Assert.Contains("does not exist", missingErr);
    }

    [Fact]
    public void TryBuildCsproj_AppendsTrailingSeparator_ForOutputPathConcat()
    {
        var modDir = Path.Combine(_tempRoot, "outdir_sep_mod");
        var outDir = Path.Combine(_tempRoot, "outdir_sep_out");
        var copyDir = Path.Combine(_tempRoot, "outdir_sep_copy");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(copyDir);

        var csprojPath = Path.Combine(modDir, "OutDirSepMod.csproj");
        File.WriteAllText(csprojPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>OutDirSepMod</AssemblyName>
              </PropertyGroup>
              <Target Name="CopyConcat" AfterTargets="Build">
                <Copy SourceFiles="$(OutputPath)$(AssemblyName).dll" DestinationFolder="{{copyDir}}" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(modDir, "Dummy.cs"), "public sealed class Dummy {}");

        var dlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
        var diagnostics = new List<ValidationDiagnostic>();

        ModValidatorService.TryBuildCsproj(csprojPath, _tempRoot, outDir, modDir, dlls, diagnostics);

        Assert.DoesNotContain(diagnostics, d => d.RuleId == "CSHARP-BUILD-FAILED");
        Assert.True(File.Exists(Path.Combine(copyDir, "OutDirSepMod.dll")));
    }

    [Fact]
    public void TryBuildCsproj_SetsVintageStoryEnvVar_EvenWhenUnsetInCaller()
    {
        var modDir = Path.Combine(_tempRoot, "vs_env_mod");
        var outDir = Path.Combine(_tempRoot, "vs_env_out");
        var fakeGameDir = Path.Combine(_tempRoot, "vs_env_game");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(fakeGameDir);

        var markerPath = Path.Combine(fakeGameDir, "env_check.txt");
        var csprojPath = Path.Combine(modDir, "VsEnvMod.csproj");
        File.WriteAllText(csprojPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="VerifyEnv" BeforeTargets="Build">
                <Error Condition="'$(VINTAGE_STORY)' == ''" Text="VINTAGE_STORY env var was empty" />
                <WriteLinesToFile File="{{markerPath}}" Lines="$(VINTAGE_STORY)" Overwrite="true" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(modDir, "Dummy.cs"), "public sealed class VsEnvDummy {}");

        var prevEnv = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        try
        {
            Environment.SetEnvironmentVariable("VINTAGE_STORY", null);
            var dlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
            var diagnostics = new List<ValidationDiagnostic>();

            ModValidatorService.TryBuildCsproj(csprojPath, fakeGameDir, outDir, modDir, dlls, diagnostics);

            Assert.DoesNotContain(diagnostics, d => d.RuleId == "CSHARP-BUILD-FAILED");
            Assert.True(File.Exists(markerPath));
            Assert.Equal(fakeGameDir, File.ReadAllText(markerPath).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VINTAGE_STORY", prevEnv);
        }
    }

    [Fact]
    public void CheckUnrewrittenCloneTargets_FlagsBaseTargets_AndAllowsRewrittenOrNormal()
    {
        var diagnostics = new List<ValidationDiagnostic>();

        // 1. Foreign-domain compat clone with unrewritten whenSpilled -> WARN
        var foreignJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-dar__oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "dar:oil" } }
                }
              }
            }
            """);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/oil.json", foreignJson, "mymod", diagnostics);
        Assert.Single(diagnostics, d => d.RuleId == "CLONE-TARGET-STATIC" && d.Message.Contains("whenSpilled.stack.code"));

        // 2. Same-domain clone with unrewritten juiceableProperties -> WARN x2
        diagnostics.Clear();
        var sameJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-superb-berry",
              "attributes": {
                "juiceableProperties": {
                  "pressedStack": { "code": "game:prod-berry" },
                  "liquidStack": { "code": "mymod:prod-berry" }
                }
              }
            }
            """);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/berry.json", sameJson, "mymod", diagnostics);
        Assert.Equal(2, diagnostics.Count(d => d.RuleId == "CLONE-TARGET-STATIC"));

        // 3. Properly rewritten target + non-clone item -> ZERO warnings
        diagnostics.Clear();
        var cleanJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-dar__oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "mymod:prod-wild-dar__oil" } }
                }
              }
            }
            """);
        var normalJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "dar:oil" } }
                }
              }
            }
            """);
        var wrongForeignJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-dar__oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "dar:other" } }
                }
              }
            }
            """);
        var dunderStartJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-__oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": ":oil" } }
                }
              }
            }
            """);
        var singleCharDomainJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-a__oil",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "a:oil" } }
                }
              }
            }
            """);
        var foreignSameDomainJson = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "prod-wild-berry",
              "attributes": {
                "waterTightContainerProps": {
                  "whenSpilled": { "stack": { "code": "other:prod-berry" } }
                }
              }
            }
            """);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/clean.json", cleanJson, "mymod", diagnostics);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/normal.json", normalJson, "mymod", diagnostics);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/wrong_foreign.json", wrongForeignJson, "mymod", diagnostics);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/dunder_start.json", dunderStartJson, "mymod", diagnostics);
        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/foreign_same.json", foreignSameDomainJson, "mymod", diagnostics);
        Assert.Empty(diagnostics);

        ModValidatorService.CheckUnrewrittenCloneTargets("assets/mymod/itemtypes/single_char.json", singleCharDomainJson, "mymod", diagnostics);
        Assert.Single(diagnostics, d => d.RuleId == "CLONE-TARGET-STATIC");
    }

    [Fact]
    public void CheckInPieProperties_AndPieLangKeys_FlagsObjectTextureAndMissingGameLang()
    {
        var diags = new List<ValidationDiagnostic>();
        var objTex = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "jam-berry",
              "attributes": {
                "inPieProperties": {
                  "texture": { "base": "mymod:block/food/pie/jam{bakeLevel}" }
                }
              }
            }
            """);
        var strTex = Newtonsoft.Json.Linq.JObject.Parse("""
            {
              "code": "jam-apple",
              "attributes": {
                "inPieProperties": {
                  "texture": "mymod:block/food/pie/jam{bakeLevel}"
                }
              }
            }
            """);
        ModValidatorService.CheckInPieProperties("assets/mymod/itemtypes/jam.json", objTex, diags);
        ModValidatorService.CheckInPieProperties("assets/mymod/itemtypes/apple.json", strTex, diags);
        Assert.Single(diags, d => d.RuleId == "PIE-TEXTURE-OBJECT" && d.Severity == ValidationSeverity.Warning);

        var modDir = Path.Combine(_tempRoot, "piemod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "piemod", "lang"));
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "piemod", "itemtypes"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{ "type": "Content", "modid": "piemod", "name": "Pie Mod", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(modDir, "assets", "piemod", "lang", "en.json"), """{ "item-jam": "Jam" }""");
        File.WriteAllText(Path.Combine(modDir, "assets", "piemod", "itemtypes", "jam.json"), """{ "code": "jam", "attributes": { "inPieProperties": { "texture": "piemod:block/food/pie/jam{bakeLevel}" } } }""");
        var missingPieLangReport = _validator.ValidateMod(modDir, buildCode: false);
        Assert.Contains(missingPieLangReport.Diagnostics, d => d.RuleId == "LANG-PIE-MISSING" && d.Severity == ValidationSeverity.Warning);

        Directory.CreateDirectory(Path.Combine(modDir, "assets", "game", "lang"));
        File.WriteAllText(Path.Combine(modDir, "assets", "game", "lang", "en.json"), """{ "pie-single-piemod:jam-raw": "Raw jam pie" }""");
        var cleanReport = _validator.ValidateMod(modDir, buildCode: false);
        Assert.DoesNotContain(cleanReport.Diagnostics, d => d.RuleId == "LANG-PIE-MISSING");
    }
}
