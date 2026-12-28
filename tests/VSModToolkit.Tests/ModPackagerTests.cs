using System.IO.Compression;
using System.Security.Cryptography;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Packaging;
using VSModToolkit.Core.Tools;
using VSModToolkit.Core.Validation;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class ModPackagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeGameDir;
    private readonly ModPackagerService _packager;

    public ModPackagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"vsmod_pkg_{Guid.NewGuid():N}");
        var homeDir = Path.Combine(_tempRoot, "home");
        _fakeGameDir = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(_fakeGameDir);
        File.WriteAllText(Path.Combine(_fakeGameDir, "VintagestoryAPI.dll"), "");

        var paths = new ToolkitPaths(homeDir);
        var registry = new InstallRegistryService(paths);
        var profile = new VsInstallProfile(
            VersionId: "1.22.7",
            GamePath: _fakeGameDir,
            Tfm: "net10.0",
            ApiFileVersion: "1.22.0",
            Alias: "test",
            DefaultDataPath: Path.Combine(_tempRoot, "appdata"),
            ModPaths: [],
            IndexedAtUtc: null);
        File.WriteAllText(paths.InstallsFilePath, Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            DefaultVersionId = "1.22.7",
            Installs = new[] { profile }
        }));

        var assets = new AssetIndexService(registry);
        var api = new ApiIndexService(registry);
        var validator = new ModValidatorService(registry, assets, api);
        _packager = new ModPackagerService(registry, validator);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private string CreateContentMod(string name = "samplemod", string version = "1.2.3")
    {
        var modDir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(modDir, "assets", name, "itemtypes"));
        Directory.CreateDirectory(Path.Combine(modDir, "src"));
        Directory.CreateDirectory(Path.Combine(modDir, "bin"));
        Directory.CreateDirectory(Path.Combine(modDir, "obj"));
        Directory.CreateDirectory(Path.Combine(modDir, "_notes"));
        Directory.CreateDirectory(Path.Combine(modDir, "merged-assets", "default"));

        File.WriteAllText(
            Path.Combine(modDir, "modinfo.json"),
            $$"""{"type":"content","modid":"{{name}}","name":"Sample Mod","version":"{{version}}"}""");
        File.WriteAllText(
            Path.Combine(modDir, "assets", name, "itemtypes", "gem.json"),
            """{"code":"gem"}""");

        // Dev junk & game DLLs that must be excluded
        File.WriteAllText(Path.Combine(modDir, "src", "Helper.cs"), "class Helper {}");
        File.WriteAllText(Path.Combine(modDir, "bin", "debug.dll"), "junk");
        File.WriteAllText(Path.Combine(modDir, "obj", "cache.txt"), "junk");
        File.WriteAllText(Path.Combine(modDir, "_notes", "todo.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, "merged-assets", "default", "_manifest.json"), "{}");
        File.WriteAllText(Path.Combine(modDir, "Sample.cs"), "class Sample {}");
        File.WriteAllText(Path.Combine(modDir, "Sample.csproj.user"), "junk");
        File.WriteAllText(Path.Combine(modDir, "Sample.pdb"), "symbols");
        File.WriteAllText(Path.Combine(modDir, "VintagestoryAPI.dll"), "game-dll");
        File.WriteAllText(Path.Combine(modDir, "0Harmony.dll"), "game-dll");
        File.WriteAllText(Path.Combine(modDir, "SampleMod.dll"), "mod-dll");
        // File whose basename matches an excluded directory name must stay included
        File.WriteAllText(Path.Combine(modDir, "assets", name, "itemtypes", "bin"), "keep-me");

        return modDir;
    }

    [Fact]
    public void PackageMod_ExcludesDevFilesAndGameDlls_AndComputesSha256()
    {
        var modDir = CreateContentMod();
        var outDir = Path.Combine(_tempRoot, "dist");

        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outDir,
            BuildCode: false,
            ValidateFirst: true));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal("samplemod", report.ModId);
        Assert.Equal("1.2.3", report.ModVersion);
        Assert.Equal(Path.Combine(outDir, "samplemod-1.2.3.zip"), report.OutputZipPath);
        Assert.Equal(4, report.IncludedFileCount);
        Assert.Equal(10, report.ExcludedFileCount);
        Assert.True(report.SizeBytes > 0);

        using var stream = File.OpenRead(report.OutputZipPath);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(stream));
        Assert.Equal(expectedHash, report.Sha256);

        using var zip = ZipFile.OpenRead(report.OutputZipPath);
        var names = zip.Entries.Select(e => e.FullName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(["assets/samplemod/itemtypes/bin", "assets/samplemod/itemtypes/gem.json", "modinfo.json", "SampleMod.dll"], names);
    }

    [Fact]
    public void PackageMod_IncludesPdbWhenRequested()
    {
        var modDir = CreateContentMod();
        var outZip = Path.Combine(_tempRoot, "with-pdb.zip");

        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: false,
            ValidateFirst: false,
            IncludePdb: true));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        using var zip = ZipFile.OpenRead(outZip);
        Assert.Contains(zip.Entries, e => e.FullName == "Sample.pdb");
    }

    [Fact]
    public void PackageMod_RefusesOverwriteUnlessFlagSet()
    {
        var modDir = CreateContentMod();
        var outZip = Path.Combine(_tempRoot, "dup.zip");
        File.WriteAllText(outZip, "existing");

        Assert.Throws<InvalidOperationException>(() =>
            _packager.PackageMod(new ModPackageRequest(ModPath: modDir, OutputPath: outZip, BuildCode: false, ValidateFirst: false)));

        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: false,
            ValidateFirst: false,
            Overwrite: true));
        Assert.True(report.IsSuccess);
    }

    [Fact]
    public void PackageMod_RejectsOutputInsideModOrGameDirectory()
    {
        var modDir = CreateContentMod();
        Assert.Throws<InvalidOperationException>(() =>
            _packager.PackageMod(new ModPackageRequest(ModPath: modDir, OutputPath: Path.Combine(modDir, "out.zip"), BuildCode: false)));
        Assert.Throws<InvalidOperationException>(() =>
            _packager.PackageMod(new ModPackageRequest(ModPath: modDir, OutputPath: Path.Combine(_fakeGameDir, "Mods", "out.zip"), BuildCode: false)));
    }

    [Fact]
    public void PackageMod_AbortsWhenValidateFirstFindsErrors()
    {
        var modDir = Path.Combine(_tempRoot, "badmod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"invalidtype","modid":"badmod","name":"Bad","version":"1.0.0"}""");
        var outZip = Path.Combine(_tempRoot, "badmod.zip");

        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: false,
            ValidateFirst: true));

        Assert.False(report.IsSuccess);
        Assert.True(report.ValidationErrorCount > 0);
        Assert.False(File.Exists(outZip));
    }

    [Fact]
    public void PackageMod_ThrowsWhenMissingModInfo()
    {
        var modDir = Path.Combine(_tempRoot, "nomodinfo");
        Directory.CreateDirectory(modDir);

        Assert.Throws<InvalidOperationException>(() =>
            _packager.PackageMod(new ModPackageRequest(ModPath: modDir, BuildCode: false)));

        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"content","modid":"onlyid"}""");
        Assert.Throws<InvalidOperationException>(() =>
            _packager.PackageMod(new ModPackageRequest(ModPath: modDir, BuildCode: false)));
    }

    [Fact]
    public void PackageMod_BuildsSyntheticCsproj_IncludesPdb_AndAbortsOnBuildError()
    {
        var modDir = Path.Combine(_tempRoot, "codemod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"code","modid":"codemod","name":"Code Mod","version":"2.0.0"}""");
        File.WriteAllText(Path.Combine(modDir, "codemod.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(modDir, "Class1.cs"), "namespace CodeMod; public sealed class Ping { public int Ok => 1; }");

        var beforeTempDirs = Directory.GetDirectories(Path.GetTempPath(), "vsmodtoolkit_pkg_*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outZip = Path.Combine(_tempRoot, "codemod-out.zip");
        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: true,
            ValidateFirst: false,
            IncludePdb: true));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "vsmodtoolkit_pkg_*"), d => !beforeTempDirs.Contains(d));
        using (var zip = ZipFile.OpenRead(outZip))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "codemod.dll");
            Assert.Contains(zip.Entries, e => e.FullName == "codemod.pdb");
        }

        // Default IncludePdb: false omits built .pdb
        var noPdbZip = Path.Combine(_tempRoot, "codemod-nopdb.zip");
        var noPdbReport = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: noPdbZip,
            BuildCode: true,
            ValidateFirst: false,
            IncludePdb: false));
        Assert.True(noPdbReport.IsSuccess, noPdbReport.SummaryMessage);
        using (var zip = ZipFile.OpenRead(noPdbZip))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "codemod.dll");
            Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        }

        // Break compilation and ensure packaging aborts cleanly with error report
        File.WriteAllText(Path.Combine(modDir, "Class1.cs"), "invalid csharp {{{");
        var failZip = Path.Combine(_tempRoot, "codemod-fail.zip");
        var failReport = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: failZip,
            BuildCode: true,
            ValidateFirst: false));
        Assert.False(failReport.IsSuccess);
        Assert.Equal(0, failReport.SizeBytes);
        Assert.Equal(0, failReport.IncludedFileCount);
        Assert.True(failReport.ValidationErrorCount > 0);
        Assert.False(File.Exists(failZip));
    }

    [Fact]
    public void PackageMod_AbortsWhenCsprojPresentAndNoInstallRegistered()
    {
        var emptyHome = Path.Combine(_tempRoot, "empty-home");
        Directory.CreateDirectory(emptyHome);
        var paths = new ToolkitPaths(emptyHome);
        var reg = new InstallRegistryService(paths);
        var validator = new ModValidatorService(reg, new AssetIndexService(reg), new ApiIndexService(reg));
        var packager = new ModPackagerService(reg, validator);

        var modDir = Path.Combine(_tempRoot, "noinstallmod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"code","modid":"noinstallmod","name":"No Install","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(modDir, "noinstallmod.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        var prev = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        try
        {
            Environment.SetEnvironmentVariable("VINTAGE_STORY", null);
            var report = packager.PackageMod(new ModPackageRequest(ModPath: modDir, BuildCode: true, ValidateFirst: false));
            Assert.False(report.IsSuccess);
            Assert.Contains("no Vintage Story install", report.SummaryMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VINTAGE_STORY", prev);
        }
    }

    [Fact]
    public void PackagingTools_FormatsSuccessAndErrorResponses()
    {
        var tool = new PackagingTools(_packager);
        var modDir = CreateContentMod("toolpkg", "0.5.0");
        var outDir = Path.Combine(_tempRoot, "tool-dist");

        var ok = tool.PackageMod(modDir, outDir, buildCode: false, validateFirst: true);
        Assert.Contains("[PASS | toolpkg v0.5.0", ok);
        Assert.Contains("SHA-256:", ok);

        var err = tool.PackageMod(Path.Combine(_tempRoot, "missing-mod"));
        Assert.StartsWith("ERROR:", err);
    }

    [Fact]
    public void PackageMod_ExcludesStrayScriptExtensions()
    {
        var modDir = CreateContentMod("scriptmod", "1.0.0");
        string[] scripts = ["build.py", "build.pyc", "deploy.ps1", "run.sh", "fix.bat", "helper.cmd"];
        foreach (var s in scripts)
        {
            File.WriteAllText(Path.Combine(modDir, s), "script-content");
        }

        var outZip = Path.Combine(_tempRoot, "scriptmod.zip");
        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: false,
            ValidateFirst: false));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        using var zip = ZipFile.OpenRead(outZip);
        foreach (var s in scripts)
        {
            Assert.DoesNotContain(zip.Entries, e => string.Equals(e.FullName, s, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void PackageMod_AllowlistExcludesRepoAndToolingArtifacts_AndKeepsModIconAndDocs()
    {
        var modDir = Path.Combine(_tempRoot, "allowmod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "allowmod", "itemtypes"));
        string[] junkDirs = [".claude", ".github/workflows", ".metrics", ".repowise", ".serena", ".superpowers", ".vscode", "docs", "graphify-out", "Releases", "target", "tests", "extra"];
        foreach (var d in junkDirs)
            Directory.CreateDirectory(Path.Combine(modDir, d));

        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"type":"content","modid":"allowmod","name":"Allow Mod","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(modDir, "modicon.png"), "png");
        File.WriteAllText(Path.Combine(modDir, "LICENSE"), "mit");
        File.WriteAllText(Path.Combine(modDir, "LICENSE-GPL.txt"), "gpl");
        File.WriteAllText(Path.Combine(modDir, "LICENSE_ASSETS_CC4.0.txt"), "cc");
        File.WriteAllText(Path.Combine(modDir, "README.md"), "# Allow");
        File.WriteAllText(Path.Combine(modDir, "assets", "allowmod", "itemtypes", "gem.json"), """{"code":"gem"}""");
        File.WriteAllText(Path.Combine(modDir, "AllowMod.dll"), "dll");

        // Must be excluded by allowlist or stray-script filter
        File.WriteAllText(Path.Combine(modDir, ".claude", "note.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".github", "workflows", "ci.yml"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".metrics", "m.json"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".repowise", "r.json"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".serena", "s.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".superpowers", "p.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".vscode", "settings.json"), "junk");
        File.WriteAllText(Path.Combine(modDir, "docs", "guide.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, "graphify-out", "graph.json"), "junk");
        File.WriteAllText(Path.Combine(modDir, "Releases", "allowmod-0.9.0.zip"), "junk");
        File.WriteAllText(Path.Combine(modDir, "target", "cache"), "junk");
        File.WriteAllText(Path.Combine(modDir, "tests", "Test.cs"), "junk");
        File.WriteAllText(Path.Combine(modDir, "extra", "file.txt"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".gitignore"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".gitattributes"), "junk");
        File.WriteAllText(Path.Combine(modDir, ".ps_local_history"), "junk");
        File.WriteAllText(Path.Combine(modDir, "AGENTS.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, "SPECS.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, "ManualTesting.md"), "junk");
        File.WriteAllText(Path.Combine(modDir, "TestResults.MD"), "junk");
        File.WriteAllText(Path.Combine(modDir, "moddb-page.html"), "junk");
        File.WriteAllText(Path.Combine(modDir, "README.py"), "junk");
        File.WriteAllText(Path.Combine(modDir, "LICENSEHelper.txt"), "junk");
        File.WriteAllText(Path.Combine(modDir, "assets", "allowmod", "helper.py"), "junk");
        File.WriteAllText(Path.Combine(modDir, "assets", "allowmod", "AllowMod.pdb"), "junk");

        var outZip = Path.Combine(_tempRoot, "allowmod.zip");
        var report = _packager.PackageMod(new ModPackageRequest(
            ModPath: modDir,
            OutputPath: outZip,
            BuildCode: false,
            ValidateFirst: false));

        Assert.True(report.IsSuccess, report.SummaryMessage);
        Assert.Equal(8, report.IncludedFileCount);
        Assert.Equal(25, report.ExcludedFileCount);

        using var zip = ZipFile.OpenRead(outZip);
        var names = zip.Entries.Select(e => e.FullName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal([
            "AllowMod.dll",
            "assets/allowmod/itemtypes/gem.json",
            "LICENSE",
            "LICENSE-GPL.txt",
            "LICENSE_ASSETS_CC4.0.txt",
            "modicon.png",
            "modinfo.json",
            "README.md"
        ], names);
    }
}
