using System.Reflection;
using FsCheck;
using FsCheck.Xunit;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class InstallRegistryTests : IDisposable
{
    private readonly string _tempRoot;

    public InstallRegistryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private string CreateFakeInstall(string name, string versionMarker, string tfm, bool withDataDir = true)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        File.Copy(typeof(InstallRegistryTests).Assembly.Location, Path.Combine(dir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "assets", $"version-{versionMarker}.txt"), versionMarker);
        File.WriteAllText(
            Path.Combine(dir, "Vintagestory.runtimeconfig.json"),
            $$"""
            {
              "runtimeOptions": {
                "tfm": "{{tfm}}"
              }
            }
            """);
        if (withDataDir)
        {
            Directory.CreateDirectory(Path.Combine(dir, "Data", "Mods"));
        }
        return dir;
    }

    [Fact]
    public void RegisterInstall_MissingApiDll_ThrowsAndPreservesExistingRegistry()
    {
        var home = Path.Combine(_tempRoot, "home");
        var paths = new ToolkitPaths(home);
        var svc = new InstallRegistryService(paths);

        var validDir = CreateFakeInstall("vs123", "1.23.0-pre.3", "net10.0");
        var registered = svc.RegisterInstall(validDir);
        Assert.Equal("1.23.0-pre.3", registered.VersionId);

        var invalidDir = Path.Combine(_tempRoot, "not_vs");
        Directory.CreateDirectory(invalidDir);

        var ex = Assert.Throws<InvalidOperationException>(() => svc.RegisterInstall(invalidDir));
        Assert.Contains("VintagestoryAPI.dll", ex.Message, StringComparison.OrdinalIgnoreCase);

        var all = svc.ListInstalls();
        Assert.Single(all);
        Assert.Equal("1.23.0-pre.3", all[0].VersionId);
    }

    [Fact]
    public void RegisterInstall_DetectsVersionTfmAndSiblingDataMods_AndPersistsAtomically()
    {
        var home = Path.Combine(_tempRoot, "home");
        var paths = new ToolkitPaths(home);
        var svc = new InstallRegistryService(paths);

        var dir = CreateFakeInstall("vs123", "1.23.0-pre.3", "net10.0", withDataDir: true);
        var profile = svc.RegisterInstall(dir, alias: "pre123", setAsDefault: true);

        Assert.Equal("1.23.0-pre.3", profile.VersionId);
        Assert.Equal("pre123", profile.Alias);
        Assert.Equal("net10.0", profile.Tfm);
        Assert.Equal(Path.Combine(dir, "Data"), profile.DefaultDataPath);
        Assert.Contains(Path.Combine(dir, "Data", "Mods"), profile.ModPaths);

        // Reload in fresh service instance to prove disk persistence
        var reloaded = new InstallRegistryService(paths);
        var resolved = reloaded.ResolveInstall("pre123");
        Assert.Equal(profile.GamePath, resolved.GamePath);
        Assert.Equal("1.23.0-pre.3", reloaded.GetDefaultVersionId());
    }

    [Fact]
    public void ResolveInstall_EmptyRegistry_UsesVintageStoryEnvFallbackOrThrowsActionableMessage()
    {
        var home = Path.Combine(_tempRoot, "home_empty");
        var paths = new ToolkitPaths(home);
        var svcNoEnv = new InstallRegistryService(paths, envLookup: _ => null);

        var ex = Assert.Throws<InvalidOperationException>(() => svcNoEnv.ResolveInstall());
        Assert.Contains("vs_register_install", ex.Message, StringComparison.OrdinalIgnoreCase);

        var fallbackDir = CreateFakeInstall("vs_env", "1.22.7", "net10.0");
        var svcWithEnv = new InstallRegistryService(paths, envLookup: key => key == "VINTAGE_STORY" ? fallbackDir : null);
        var profile = svcWithEnv.ResolveInstall();
        Assert.Equal("1.22.7", profile.VersionId);
        Assert.Equal("net10.0", profile.Tfm);
    }

    [Fact]
    public void InstallTools_ListAndRegister_ReturnReadableSummaries()
    {
        var home = Path.Combine(_tempRoot, "home_tools");
        var svc = new InstallRegistryService(new ToolkitPaths(home), envLookup: _ => null);
        var tools = new InstallTools(svc);

        var emptyMsg = tools.ListInstalls();
        Assert.Contains("vs_register_install", emptyMsg, StringComparison.OrdinalIgnoreCase);

        var dir = CreateFakeInstall("vs123", "1.23.0-pre.3", "net10.0");
        var regMsg = tools.RegisterInstall(dir, alias: "latest");
        Assert.Contains("1.23.0-pre.3", regMsg);
        Assert.Contains("net10.0", regMsg);

        var listMsg = tools.ListInstalls();
        Assert.Contains("1.23.0-pre.3", listMsg);
        Assert.Contains("latest", listMsg);
    }

    [Property(MaxTest = 50)]
    public bool SanitizeVersionForFilename_NeverContainsInvalidChars(NonEmptyString raw)
    {
        var sanitized = ToolkitPaths.SanitizeVersionId(raw.Get);
        if (string.IsNullOrWhiteSpace(sanitized)) return false;
        var invalid = Path.GetInvalidFileNameChars();
        return !sanitized.Any(c => invalid.Contains(c));
    }

    [Fact]
    public void RegisterInstall_LiveInstallFromEnv_WhenPresent_DetectsTfmAndVersion()
    {
        var livePath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(livePath) || !File.Exists(Path.Combine(livePath, "VintagestoryAPI.dll")))
        {
            return; // Graceful skip when VINTAGE_STORY env var is unset
        }

        var home = Path.Combine(_tempRoot, "home_live");
        var svc = new InstallRegistryService(new ToolkitPaths(home));
        var profile = svc.RegisterInstall(livePath);

        Assert.False(string.IsNullOrWhiteSpace(profile.VersionId));
        Assert.NotEqual("unknown", profile.Tfm);
        Assert.False(string.IsNullOrWhiteSpace(profile.ApiFileVersion));
    }

    [Fact]
    public void Registry_MalformedJsonGuard_InPlaceDefaultUpgrade_AndEnvDisplayInListTools()
    {
        var home = Path.Combine(_tempRoot, "home_guard");
        var paths = new ToolkitPaths(home);
        Directory.CreateDirectory(home);
        File.WriteAllText(paths.InstallsFilePath, "{ not valid json !!!");

        var envDir = CreateFakeInstall("vs_env_only", "1.22.7", "net10.0");
        var svc = new InstallRegistryService(paths, envLookup: k => k == "VINTAGE_STORY" ? envDir : null);

        // Malformed installs.json recovers gracefully and creates .corrupt backup
        Assert.Empty(svc.ListInstalls());
        Assert.True(File.Exists(paths.InstallsFilePath + ".corrupt"));

        // InstallTools.ListInstalls displays VINTAGE_STORY env fallback when 0 persisted entries exist
        var tools = new InstallTools(svc);
        var envList = tools.ListInstalls();
        Assert.Contains("VINTAGE_STORY", envList);
        Assert.Contains("1.22.7", envList);

        // In-place GamePath upgrade of default install auto-updates DefaultVersionId even with setAsDefault: false
        var upgradeDir = CreateFakeInstall("vs_upgrade", "1.23.0-pre.3", "net10.0");
        svc.RegisterInstall(upgradeDir, alias: "pre123", setAsDefault: true);
        Assert.Equal("1.23.0-pre.3", svc.GetDefaultVersionId());

        File.Delete(Path.Combine(upgradeDir, "assets", "version-1.23.0-pre.3.txt"));
        File.WriteAllText(Path.Combine(upgradeDir, "assets", "version-1.23.0-rc.1.txt"), "1.23.0-rc.1");

        var upgraded = svc.RegisterInstall(upgradeDir, alias: "pre123", setAsDefault: false);
        Assert.Equal("1.23.0-rc.1", upgraded.VersionId);
        Assert.Equal("1.23.0-rc.1", svc.GetDefaultVersionId());

        // Registered list still displays VINTAGE_STORY env footer when set
        var regList = tools.ListInstalls();
        Assert.Contains("1.23.0-rc.1", regList);
        Assert.Contains("VINTAGE_STORY env:", regList);
    }

    [Fact]
    public void Registry_DefaultPreservation_ResolveErrors_VersionPrefix_AndNullJson()
    {
        var home = Path.Combine(_tempRoot, "home_edge");
        var paths = new ToolkitPaths(home);
        var svc = new InstallRegistryService(paths, envLookup: _ => null);

        var dir1 = CreateFakeInstall("vs_a", "1.22.7", "net10.0", withDataDir: false);
        Directory.CreateDirectory(Path.Combine(dir1, "Data")); // Data dir without Mods subdir
        var p1 = svc.RegisterInstall(dir1, alias: null, setAsDefault: true);
        Assert.Empty(p1.ModPaths);

        // Register second install without setAsDefault -> preserves first default
        var dir2 = CreateFakeInstall("vs_b", "1.23.0-pre.3", "net10.0");
        svc.RegisterInstall(dir2, alias: "pre123", setAsDefault: false);
        Assert.Equal("1.22.7", svc.GetDefaultVersionId());

        // Resolve by versionId when alias is null; unknown key lists both installs (with/without alias)
        Assert.Equal(dir1, svc.ResolveInstall("1.22.7").GamePath);
        var miss = Assert.Throws<InvalidOperationException>(() => svc.ResolveInstall("nope"));
        Assert.Contains("1.22.7", miss.Message);
        Assert.Contains("1.23.0-pre.3 (pre123)", miss.Message);

        // Re-registering dir2 with a new version marker updates its entry while preserving default dir1
        File.Delete(Path.Combine(dir2, "assets", "version-1.23.0-pre.3.txt"));
        File.WriteAllText(Path.Combine(dir2, "assets", "version-1.23.0-pre.4.txt"), "1.23.0-pre.4");
        svc.RegisterInstall(dir2, alias: "pre123", setAsDefault: false);
        Assert.Equal("1.22.7", svc.GetDefaultVersionId());
        Assert.Equal(2, svc.ListInstalls().Count);

        // UpdateIndexedTimestamp updates existing entry and no-ops on missing id
        var ts = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        svc.UpdateIndexedTimestamp("missing", ts);
        svc.UpdateIndexedTimestamp("1.22.7", ts);
        Assert.Equal(ts, svc.ResolveInstall("1.22.7").IndexedAtUtc);

        // Default install resolved even when it is not index 0
        var dir3 = CreateFakeInstall("vs_c", "1.24.0", "net10.0");
        svc.RegisterInstall(dir3, alias: "next", setAsDefault: false);
        Assert.Equal("1.22.7", svc.ResolveInstall().VersionId);

        // version-.txt (exact prefix length) falls back to API file version
        var dirPrefix = CreateFakeInstall("vs_prefix", "1.99.0", "net10.0");
        File.Delete(Path.Combine(dirPrefix, "assets", "version-1.99.0.txt"));
        File.WriteAllText(Path.Combine(dirPrefix, "assets", "version-.txt"), "");
        var pPrefix = svc.RegisterInstall(dirPrefix);
        Assert.NotEqual("", pPrefix.VersionId);
        Assert.NotEqual("version-", pPrefix.VersionId);

        // Valid JSON "null" triggers backup and empty registry recovery
        var nullHome = Path.Combine(_tempRoot, "home_null");
        var nullPaths = new ToolkitPaths(nullHome);
        Directory.CreateDirectory(nullHome);
        File.WriteAllText(nullPaths.InstallsFilePath, "null");
        var nullSvc = new InstallRegistryService(nullPaths, envLookup: _ => null);
        Assert.Empty(nullSvc.ListInstalls());
        Assert.True(File.Exists(nullPaths.InstallsFilePath + ".corrupt"));
    }
}
