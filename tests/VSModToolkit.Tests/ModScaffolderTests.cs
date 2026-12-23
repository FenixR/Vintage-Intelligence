using System.Diagnostics;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.Scaffolding;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class ModScaffolderTests : IDisposable
{
    private readonly string _tempRoot;

    public ModScaffolderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_scaffold_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("examplemod", true)]
    [InlineData("a", true)]
    [InlineData("mod123", true)]
    [InlineData("My-Cool_Mod", false)]
    [InlineData("123mod", false)]
    [InlineData("mod_name", false)]
    [InlineData("ModName", false)]
    [InlineData("", false)]
    public void IsValidModId_MatchesVanillaModInfoRules(string modId, bool expected)
    {
        Assert.Equal(expected, ModScaffolderService.IsValidModId(modId));
    }

    [Theory]
    [InlineData("My-Cool_Mod", "mycoolmod")]
    [InlineData("123mod", "mod123mod")]
    [InlineData("   ", "mymod")]
    [InlineData("ValidMod99", "validmod99")]
    public void SuggestValidModId_NormalizesInvalidIds(string raw, string expected)
    {
        Assert.Equal(expected, ModScaffolderService.SuggestValidModId(raw));
        Assert.True(ModScaffolderService.IsValidModId(expected));
    }

    [Fact]
    public void Scaffold_InvalidModId_FailsWithSuggestion()
    {
        var svc = new ModScaffolderService();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            svc.Scaffold(new ScaffoldRequest(Path.Combine(_tempRoot, "bad"), "My-Bad_Mod", "My Bad Mod")));
        Assert.Contains("mybadmod", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scaffold_ThemeAndContentTemplates_ProduceValidRelaxedJson()
    {
        var svc = new ModScaffolderService();

        var themeDir = Path.Combine(_tempRoot, "theme_mod");
        var themeRes = svc.Scaffold(new ScaffoldRequest(themeDir, "mytheme", "My Theme", TemplateType: "theme"));
        Assert.NotEmpty(themeRes.CreatedFiles);
        Assert.True(File.Exists(Path.Combine(themeDir, "modinfo.json")));
        Assert.True(File.Exists(Path.Combine(themeDir, "assets", "mytheme", "lang", "en.json")));
        AssertAllJsonValidAndClean(themeDir);

        var contentDir = Path.Combine(_tempRoot, "content_mod");
        var contentRes = svc.Scaffold(new ScaffoldRequest(contentDir, "mycontent", "My Content", TemplateType: "content"));
        Assert.True(File.Exists(Path.Combine(contentDir, "modinfo.json")));
        var samplePatchPath = Path.Combine(contentDir, "assets", "mycontent", "patches", "sample-patch.json");
        Assert.True(File.Exists(samplePatchPath));
        Assert.Contains("survival:itemtypes/resource/stone.json", File.ReadAllText(samplePatchPath));
        AssertAllJsonValidAndClean(contentDir);
    }

    [Fact]
    public void Scaffold_CodeTemplates_RespectSideAndHarmonyOptions()
    {
        var svc = new ModScaffolderService();

        // Server-only code mod must NOT reference Vintagestory.API.Client
        var serverDir = Path.Combine(_tempRoot, "server_mod");
        svc.Scaffold(new ScaffoldRequest(serverDir, "serveronly", "Server Only", TemplateType: "code", Side: "Server"));
        var serverCs = File.ReadAllText(Path.Combine(serverDir, "src", "ServeronlyModSystem.cs"));
        Assert.DoesNotContain("Vintagestory.API.Client", serverCs);
        Assert.Contains("StartServerSide", serverCs);
        AssertAllJsonValidAndClean(serverDir);

        // Universal + Harmony code mod
        var harmonyDir = Path.Combine(_tempRoot, "harmony_mod");
        svc.Scaffold(new ScaffoldRequest(harmonyDir, "harmonymod", "Harmony Mod", TemplateType: "code", Side: "Universal", IncludeHarmony: true));
        var csproj = File.ReadAllText(Path.Combine(harmonyDir, "harmonymod.csproj"));
        var cs = File.ReadAllText(Path.Combine(harmonyDir, "src", "HarmonymodModSystem.cs"));

        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", csproj);
        Assert.Contains("$(VintageStoryPath)", csproj);
        Assert.Contains("0Harmony.dll", csproj);
        Assert.Contains("<Private>false</Private>", csproj);
        Assert.DoesNotMatch(@"[A-Za-z]:\\", csproj);
        Assert.Contains("Harmony.HasAnyPatches", cs);
        Assert.Contains("UnpatchAll", cs);
        AssertAllJsonValidAndClean(harmonyDir);
    }

    [Fact]
    public void Scaffold_OverwriteGuard_PreventsAccidentalOverwrite()
    {
        var svc = new ModScaffolderService();
        var dir = Path.Combine(_tempRoot, "dup_mod");
        svc.Scaffold(new ScaffoldRequest(dir, "dupmod", "Dup Mod", TemplateType: "theme"));

        Assert.Throws<InvalidOperationException>(() =>
            svc.Scaffold(new ScaffoldRequest(dir, "dupmod", "Dup Mod", TemplateType: "theme", Overwrite: false)));

        var overwritten = svc.Scaffold(new ScaffoldRequest(dir, "dupmod", "Dup Mod", TemplateType: "theme", Overwrite: true));
        Assert.NotEmpty(overwritten.CreatedFiles);
    }

    [Fact]
    public void Scaffold_IncludeHarmonyOnNonCode_Throws()
    {
        var svc = new ModScaffolderService();
        Assert.Throws<InvalidOperationException>(() =>
            svc.Scaffold(new ScaffoldRequest(Path.Combine(_tempRoot, "c"), "contentmod", "Content", TemplateType: "content", IncludeHarmony: true)));
    }

    [Fact]
    public void Scaffold_IncludeNetworking_GeneratesConfigSyncAndProtobufRef()
    {
        var svc = new ModScaffolderService();
        Assert.Throws<InvalidOperationException>(() =>
            svc.Scaffold(new ScaffoldRequest(Path.Combine(_tempRoot, "cn"), "contentnet", "ContentNet", TemplateType: "content", IncludeNetworking: true)));

        var netDir = Path.Combine(_tempRoot, "net_mod");
        var res = svc.Scaffold(new ScaffoldRequest(netDir, "netmod", "Net Mod", TemplateType: "code", Side: "Universal", IncludeNetworking: true));

        var csproj = File.ReadAllText(Path.Combine(netDir, "netmod.csproj"));
        var cfg = File.ReadAllText(Path.Combine(netDir, "src", "NetmodConfig.cs"));
        var cs = File.ReadAllText(Path.Combine(netDir, "src", "NetmodModSystem.cs"));

        Assert.Contains("protobuf-net.dll", csproj);
        Assert.Contains("<Private>false</Private>", csproj);
        Assert.DoesNotContain("__NETWORKING_REFERENCE__", csproj);
        Assert.Contains("[ProtoContract]", cfg);
        Assert.Contains("[ProtoMember(1)]", cfg);
        Assert.Contains("RegisterChannel(Mod.Info.ModID).RegisterMessageType<NetmodConfig>()", cs);
        Assert.Contains("LoadModConfig<NetmodConfig>", cs);
        Assert.Contains("PlayerNowPlaying", cs);
        Assert.Contains("SetMessageHandler<NetmodConfig>", cs);
        Assert.Contains(res.CreatedFiles, f => f.EndsWith("NetmodConfig.cs", StringComparison.OrdinalIgnoreCase));
        AssertAllJsonValidAndClean(netDir);
    }

    [Fact]
    public void Scaffold_NullTemplateOrSideAndLiteralTokenText_HandledSafelySinglePass()
    {
        var svc = new ModScaffolderService();
        var dir = Path.Combine(_tempRoot, "singlepass_mod");
        var res = svc.Scaffold(new ScaffoldRequest(
            dir,
            "singlepass",
            "My __AUTHOR__ Mod",
            TemplateType: null!,
            Side: null!,
            Author: "RealAuthor",
            Description: "Keeps __MODSYSTEM_BODY__ and __MOD_NAME__ literal"));

        Assert.Equal("content", res.TemplateType);
        Assert.Equal("Universal", res.Side);

        var modInfo = File.ReadAllText(Path.Combine(dir, "modinfo.json"));
        Assert.Contains("My __AUTHOR__ Mod", modInfo);
        Assert.Contains("Keeps __MODSYSTEM_BODY__ and __MOD_NAME__ literal", modInfo);
        Assert.Contains("RealAuthor", modInfo);
        AssertAllJsonValidAndClean(dir);
    }

    [Fact]
    public void Scaffold_CodeMods_CompileCleanlyAgainstLiveVintageStory()
    {
        var vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(vsPath) || !File.Exists(Path.Combine(vsPath, "VintagestoryAPI.dll")))
        {
            return;
        }

        var svc = new ModScaffolderService();
        foreach (var (id, side, harmony, net) in new[] { ("liveuni", "Universal", true, false), ("livesrv", "Server", false, false), ("livenet", "Universal", false, true) })
        {
            var dir = Path.Combine(_tempRoot, id);
            svc.Scaffold(new ScaffoldRequest(dir, id, id, TemplateType: "code", Side: side, IncludeHarmony: harmony, IncludeNetworking: net));

            var outDir = Path.Combine(dir, "out");
            var psi = new ProcessStartInfo("dotnet", $"build \"{Path.Combine(dir, id + ".csproj")}\" --nologo -c Release -o \"{outDir}\" -p:VintageStoryPath=\"{vsPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(60_000);

            Assert.True(proc.ExitCode == 0, $"dotnet build failed for {id}:\n{stdout}\n{stderr}");
            Assert.True(File.Exists(Path.Combine(outDir, $"{id}.dll")));
            Assert.False(File.Exists(Path.Combine(outDir, "VintagestoryAPI.dll")), "VintagestoryAPI.dll must not be copied (<Private>false</Private>).");
            Assert.False(File.Exists(Path.Combine(outDir, "0Harmony.dll")), "0Harmony.dll must not be copied (<Private>false</Private>).");
            Assert.True(File.Exists(Path.Combine(outDir, "modinfo.json")));
        }
    }

    private static void AssertAllJsonValidAndClean(string dir)
    {
        foreach (var jsonFile in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(jsonFile);
            var syntax = RelaxedJsonParser.ValidateSyntax(text);
            Assert.True(syntax.IsValid, $"Invalid JSON in {jsonFile}: {syntax.ErrorMessage}");
            Assert.DoesNotMatch(@"[A-Za-z]:\\", text);
        }
    }
}
