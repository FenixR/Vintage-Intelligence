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

        var zeroText = tools.SearchApi(query: "CompletelyNonExistentTypeZzz");
        Assert.Contains("Total: 0", zeroText);
        Assert.Contains("Available assemblies", zeroText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApiIndexService_LivePre123Install_IndexesXmlDocsAnd123Types()
    {
        const string livePath = @"L:\Vintage Story\VintagestoryPre1.23.0";
        if (!File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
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

        var ability = svc.SearchApi(profile, query: "AbilityAsset");
        Assert.Contains(ability.Items, t => t.FullTypeName == "Vintagestory.GameContent.AbilityAsset");

        var stateTree = svc.SearchApi(profile, query: "StateTreeAsset");
        Assert.Contains(stateTree.Items, t => t.FullTypeName == "Vintagestory.StateTree.StateTreeAsset");

        var actions = svc.SearchApi(profile, query: "ActionDefinition");
        Assert.True(actions.TotalMatches >= 1);
    }

    [Fact]
    public void DecompilerService_LivePre123Install_DecompilesModJsonPatchLoaderApplyPatch()
    {
        const string livePath = @"L:\Vintage Story\VintagestoryPre1.23.0";
        if (!File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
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
}
