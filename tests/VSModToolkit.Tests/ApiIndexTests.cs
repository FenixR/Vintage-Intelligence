using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class ApiIndexTests : IDisposable
{
    private readonly string _tempRoot;

    public ApiIndexTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_api_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void XmlDocReader_ParsesTypeAndMemberSummaries()
    {
        var xmlPath = Path.Combine(_tempRoot, "sample.xml");
        File.WriteAllText(xmlPath, """
            <?xml version="1.0"?>
            <doc>
              <members>
                <member name="T:Vintagestory.API.Common.IAmbientManager">
                  <summary>
                    Manages ambient settings such as fog and clouds.
                  </summary>
                </member>
                <member name="P:Vintagestory.API.Common.IAmbientManager.Base">
                  <summary>Base ambient value.</summary>
                </member>
              </members>
            </doc>
            """);

        var docs = XmlDocReader.LoadFromFile(xmlPath);
        Assert.True(docs.TryGetValue("T:Vintagestory.API.Common.IAmbientManager", out var typeDoc));
        Assert.Contains("fog and clouds", typeDoc);
        Assert.True(docs.TryGetValue("P:Vintagestory.API.Common.IAmbientManager.Base", out var propDoc));
        Assert.Equal("Base ambient value.", propDoc);
    }

    [Fact]
    public void ApiIndexService_SyntheticAssembly_SearchesTypesAndReturnsHintsOnZeroMatches()
    {
        var home = Path.Combine(_tempRoot, "home");
        var gameDir = Path.Combine(_tempRoot, "vs_synth");
        Directory.CreateDirectory(gameDir);
        File.Copy(typeof(InstallRegistryService).Assembly.Location, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(gameDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(gameDir, setAsDefault: true);
        var svc = new ApiIndexService(registry);
        var decompiler = new DecompilerService();
        var tools = new ApiTools(registry, svc, decompiler);

        var stats = svc.BuildOrRefreshIndex(profile);
        Assert.True(stats.TotalTypes > 0);
        Assert.True(stats.TotalMembers > 0);

        var hits = svc.SearchApi(profile, query: "InstallRegistryService");
        Assert.True(hits.TotalMatches >= 1);
        Assert.Contains(hits.Items, i => i.FullTypeName.Contains("InstallRegistryService"));

        var zeroText = tools.SearchApi(query: "InstalRegistryServce");
        Assert.Contains("Total: 0", zeroText);
        Assert.Contains("Did you mean", zeroText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("InstallRegistryService", zeroText);

        // Short / lowercase name should resolve to canonical full type name for decompilation
        var decShort = tools.DecompileType("installregistryservice", endLine: 20);
        Assert.DoesNotContain("ERROR:", decShort);
        Assert.Contains("class InstallRegistryService", decShort);
    }

    public sealed class NestedOuterForTest
    {
        public sealed class NestedInnerForTest { }
    }

    public abstract class BaseSampleForDecompile
    {
        public string InheritedHelper() => "ok";
    }

    public sealed class DerivedSampleForDecompile : BaseSampleForDecompile
    {
    }

    public sealed class UniqueHintSentinel7391
    {
    }

    [Fact]
    public void DecompilerService_ResolvesInheritedMember_AndSuggestsSimilarTypes()
    {
        var home = Path.Combine(_tempRoot, "home_inherit");
        var gameDir = Path.Combine(_tempRoot, "vs_inherit");
        Directory.CreateDirectory(gameDir);
        File.Copy(typeof(ApiIndexTests).Assembly.Location, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(gameDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(gameDir, setAsDefault: true);
        var decompiler = new DecompilerService();

        var inheritedCode = decompiler.DecompileType(
            profile,
            typeof(DerivedSampleForDecompile).FullName!,
            memberName: nameof(BaseSampleForDecompile.InheritedHelper));
        Assert.Contains("// Declared on ", inheritedCode);
        Assert.Contains(nameof(BaseSampleForDecompile), inheritedCode);
        Assert.Contains(nameof(BaseSampleForDecompile.InheritedHelper), inheritedCode);

        var ex = Assert.Throws<FileNotFoundException>(() =>
            decompiler.DecompileType(profile, "DerivedSampleForDecompil"));
        Assert.Contains("Did you mean:", ex.Message);
        Assert.Contains(nameof(DerivedSampleForDecompile), ex.Message);

        var noHintEx = Assert.Throws<FileNotFoundException>(() =>
            decompiler.DecompileType(profile, "ZzzQqq999NoSuchType"));
        Assert.DoesNotContain("Did you mean:", noHintEx.Message);

        var missingMemberEx = Assert.Throws<InvalidOperationException>(() =>
            decompiler.DecompileType(profile, typeof(DerivedSampleForDecompile).FullName!, memberName: "NoSuchMember"));
        Assert.Contains(nameof(BaseSampleForDecompile.InheritedHelper), missingMemberEx.Message);

        // L147: compiler-generated '<Module>' must be excluded from CollectCoreTypeNames
        var coreNames = DecompilerService.CollectCoreTypeNames(profile);
        Assert.DoesNotContain(coreNames, n => n.StartsWith('<'));

        // L28 (0 -> 1): single fuzzy hint must still emit "Did you mean:"
        var singleMatch = VSModToolkit.Core.FuzzySuggester.Suggest("UniqueHintSentinel739", coreNames, 5);
        Assert.Single(singleMatch);
        var singleHintEx = Assert.Throws<FileNotFoundException>(() =>
            decompiler.DecompileType(profile, "UniqueHintSentinel739"));
        Assert.Contains("Did you mean:", singleHintEx.Message);
    }

    [Fact]
    public void ApiIndexService_NestedPublicType_PreservesNamespaceAndEnclosingType()
    {
        var home = Path.Combine(_tempRoot, "home_nested");
        var gameDir = Path.Combine(_tempRoot, "vs_nested");
        Directory.CreateDirectory(gameDir);
        File.Copy(typeof(ApiIndexTests).Assembly.Location, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(gameDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(gameDir, setAsDefault: true);
        var svc = new ApiIndexService(registry);
        svc.BuildOrRefreshIndex(profile);

        var hits = svc.SearchApi(profile, query: "NestedInnerForTest");
        Assert.Contains(hits.Items, t => t.FullTypeName == "VSModToolkit.Tests.ApiIndexTests+NestedOuterForTest+NestedInnerForTest");
    }

    [Fact]
    public void ApiIndexService_LiveInstallFromEnv_WhenPresent_IndexesXmlDocsAndTypes()
    {
        var livePath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(livePath) || !File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
        {
            return;
        }

        var home = Path.Combine(_tempRoot, "home_live");
        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(livePath, setAsDefault: true);
        var svc = new ApiIndexService(registry);

        var stats = svc.BuildOrRefreshIndex(profile);
        Assert.True(stats.TotalTypes > 1000);
        Assert.True(stats.XmlDocsLoaded > 1000);

        var ambient = svc.SearchApi(profile, query: "IAmbientManager");
        Assert.Contains(ambient.Items, t =>
            t.FullTypeName == "Vintagestory.API.Common.IAmbientManager" &&
            t.Summary.Contains("ambient", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DecompilerService_LiveInstallFromEnv_WhenPresent_DecompilesModJsonPatchLoaderApplyPatch()
    {
        var livePath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(livePath) || !File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
        {
            return;
        }

        var home = Path.Combine(_tempRoot, "home_dec");
        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(livePath, setAsDefault: true);
        var decompiler = new DecompilerService();

        var code = decompiler.DecompileType(profile, "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", memberName: "ApplyPatch");
        Assert.Contains("ApplyPatch", code);
        Assert.Contains("JsonPatch", code);
    }

    [Fact]
    public void ApiIndexService_MultiWordFtsAndSuffixFallback_AndCorruptXmlGuard()
    {
        var home = Path.Combine(_tempRoot, "home_fts");
        var gameDir = Path.Combine(_tempRoot, "vs_fts");
        Directory.CreateDirectory(gameDir);
        File.Copy(typeof(InstallRegistryService).Assembly.Location, Path.Combine(gameDir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(gameDir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        File.WriteAllText(Path.Combine(gameDir, "VintagestoryAPI.xml"), """
            <?xml version="1.0"?>
            <doc>
              <members>
                <member name="T:VSModToolkit.Core.InstallRegistry.InstallRegistryService">
                  <summary>Manages ambient fog and clouds for registered local game folders.</summary>
                </member>
              </members>
            </doc>
            """);

        var registry = new InstallRegistryService(new ToolkitPaths(home));
        var profile = registry.RegisterInstall(gameDir, setAsDefault: true);
        var svc = new ApiIndexService(registry);
        var stats = svc.BuildOrRefreshIndex(profile);
        Assert.True(stats.TotalTypes > 0);
        Assert.True(stats.XmlDocsLoaded >= 1);

        // Multi-word FTS5 search matches non-adjacent summary tokens
        var ftsHits = svc.SearchApi(profile, query: "ambient clouds");
        Assert.Contains(ftsHits.Items, t => t.TypeName == "InstallRegistryService");

        // Mid-word CamelCase suffix fallback still matches when FTS5 prefix misses
        var suffixHits = svc.SearchApi(profile, query: "RegistryService");
        Assert.Contains(suffixHits.Items, t => t.TypeName == "InstallRegistryService");

        // Corrupt XML sidecar must not abort indexing the companion DLL
        File.WriteAllText(Path.Combine(gameDir, "VintagestoryAPI.xml"), "<doc><broken");
        var corruptStats = svc.BuildOrRefreshIndex(profile);
        Assert.True(corruptStats.TotalTypes > 0);
        Assert.Equal(0, corruptStats.XmlDocsLoaded);
    }

    [Fact]
    public void DecompilerService_SuggestCoreTypes_PrioritizesExactShortNameAcrossNamespaces()
    {
        string[] candidates =
        [
            "Vintagestory.API.Client.IEventSomethingElse",
            "Vintagestory.API.Common.IEventAPI",
            "Vintagestory.GameContent.EntityProjectile",
            "Vintagestory.API.Common.Entities.EntityPlayer"
        ];

        var eventHints = DecompilerService.SuggestCoreTypes("Vintagestory.API.Client.IEventAPI", candidates, 5);
        Assert.Equal("Vintagestory.API.Common.IEventAPI", eventHints[0]);

        var projHints = DecompilerService.SuggestCoreTypes("Vintagestory.API.Common.Entities.EntityProjectile", candidates, 5);
        Assert.Equal("Vintagestory.GameContent.EntityProjectile", projHints[0]);

        var exactBare = DecompilerService.SuggestCoreTypes("EntityProjectile", candidates, 1);
        Assert.Single(exactBare);
        Assert.Equal("Vintagestory.GameContent.EntityProjectile", exactBare[0]);

        string[] fuzzyExtra = ["Vintagestory.GameContent.EntityProjectile", "Vintagestory.GameContent.EntityProjectil2"];
        var cappedOne = DecompilerService.SuggestCoreTypes("EntityProjectile", fuzzyExtra, 1);
        Assert.Single(cappedOne);
        var filledTwo = DecompilerService.SuggestCoreTypes("EntityProjectile", fuzzyExtra, 2);
        Assert.Equal(2, filledTwo.Count);
        Assert.Equal("Vintagestory.GameContent.EntityProjectile", filledTwo[0]);
        Assert.Equal("Vintagestory.GameContent.EntityProjectil2", filledTwo[1]);
    }
}
