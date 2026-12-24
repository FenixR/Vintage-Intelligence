using VSModToolkit.Core.InstallRegistry;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class StorageHygieneTests : IDisposable
{
    private readonly string _tempHome;
    private readonly ToolkitPaths _paths;
    private readonly StorageHygieneService _hygiene;

    public StorageHygieneTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"vsmod_hygiene_{Guid.NewGuid():N}");
        _paths = new ToolkitPaths(_tempHome);
        _hygiene = new StorageHygieneService(_paths);
        Directory.CreateDirectory(_paths.CacheDirectory);
        Directory.CreateDirectory(_paths.SandboxRunsDirectory);
        Directory.CreateDirectory(_paths.SandboxClientDataDirectory);
        Directory.CreateDirectory(_paths.SandboxDumperCacheDirectory);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    [Fact]
    public void PruneIfNeeded_NoOpWhenUnderLimit()
    {
        var run = Path.Combine(_paths.SandboxRunsDirectory, "run1");
        Directory.CreateDirectory(run);
        File.WriteAllBytes(Path.Combine(run, "a.log"), new byte[100]);

        var result = _hygiene.PruneIfNeeded(maxBytesOverride: 1024);

        Assert.Equal(0, result.DeletedCount);
        Assert.True(Directory.Exists(run));

        // Exact boundary (totalBefore == maxBytes) must also be a no-op.
        var exactResult = _hygiene.PruneIfNeeded(maxBytesOverride: 100);
        Assert.Equal(0, exactResult.DeletedCount);
        Assert.Equal(100, exactResult.BytesBefore);
        Assert.True(Directory.Exists(run));
    }

    [Fact]
    public void MeasureHomeDirectoryBytes_AndPruneIfNeeded_HandleMissingHomeDirectory()
    {
        var missingPaths = new ToolkitPaths(Path.Combine(_tempHome, "does_not_exist"));
        var missingHygiene = new StorageHygieneService(missingPaths);

        Assert.Equal(0, missingHygiene.MeasureHomeDirectoryBytes());
        var result = missingHygiene.PruneIfNeeded(maxBytesOverride: 0);
        Assert.Equal(0, result.BytesBefore);
        Assert.Equal(0, result.BytesAfter);
        Assert.Equal(0, result.DeletedCount);
    }

    [Fact]
    public void PruneIfNeeded_StopsAtExactBoundary_AndReachesZeroWhenAllDeleted()
    {
        var oldRun = Path.Combine(_paths.SandboxRunsDirectory, "run_old");
        var newRun = Path.Combine(_paths.SandboxRunsDirectory, "run_new");
        Directory.CreateDirectory(oldRun);
        Directory.CreateDirectory(newRun);
        File.WriteAllBytes(Path.Combine(oldRun, "old.bin"), new byte[500]);
        File.WriteAllBytes(Path.Combine(newRun, "new.bin"), new byte[500]);
        Directory.SetLastWriteTimeUtc(oldRun, DateTime.UtcNow.AddHours(-2));
        Directory.SetLastWriteTimeUtc(newRun, DateTime.UtcNow.AddMinutes(-5));

        var dumper = Path.Combine(_paths.SandboxDumperCacheDirectory, "d1");
        Directory.CreateDirectory(dumper);
        File.WriteAllBytes(Path.Combine(dumper, "d.dll"), new byte[500]);

        // Deleting oldRun (500) brings 1500 -> exactly 1000, so newRun and dumper stay.
        var exact = _hygiene.PruneIfNeeded(maxBytesOverride: 1000);
        Assert.Equal(1, exact.DeletedCount);
        Assert.Equal(1000, exact.BytesAfter);
        Assert.False(Directory.Exists(oldRun));
        Assert.True(Directory.Exists(newRun));
        Assert.True(Directory.Exists(dumper));

        // Deleting everything brings BytesAfter to exactly 0 (not 1).
        var zero = _hygiene.PruneIfNeeded(maxBytesOverride: 0);
        Assert.Equal(0, zero.BytesAfter);
        Assert.Equal(2, zero.DeletedCount);

        // File-tier exact boundary and zero result.
        var oldDb = Path.Combine(_paths.CacheDirectory, "a.db");
        var newDb = Path.Combine(_paths.CacheDirectory, "b.db");
        File.WriteAllBytes(oldDb, new byte[400]);
        File.WriteAllBytes(newDb, new byte[400]);
        File.SetLastWriteTimeUtc(oldDb, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(newDb, DateTime.UtcNow.AddMinutes(-5));

        var exactFile = _hygiene.PruneIfNeeded(maxBytesOverride: 400);
        Assert.Equal(1, exactFile.DeletedCount);
        Assert.Equal(400, exactFile.BytesAfter);
        Assert.False(File.Exists(oldDb));
        Assert.True(File.Exists(newDb));

        var zeroFile = _hygiene.PruneIfNeeded(maxBytesOverride: 0);
        Assert.Equal(0, zeroFile.BytesAfter);
        Assert.False(File.Exists(newDb));
    }

    [Fact]
    public void PruneIfNeeded_StopsAfterBridgeCacheTierWithoutDeletingCacheDbs()
    {
        var bridge = Path.Combine(_paths.SandboxDebugBridgeCacheDirectory, "b1");
        Directory.CreateDirectory(bridge);
        File.WriteAllBytes(Path.Combine(bridge, "b.dll"), new byte[600]);

        var db = Path.Combine(_paths.CacheDirectory, "keep.db");
        File.WriteAllBytes(db, new byte[400]);

        var result = _hygiene.PruneIfNeeded(maxBytesOverride: 400);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(400, result.BytesAfter);
        Assert.False(Directory.Exists(bridge));
        Assert.True(File.Exists(db));
    }

    [Fact]
    public void PruneIfNeeded_DeletesOldestSandboxRunsFirst_ProtectsInstallsAndClientSettings()
    {
        var installs = _paths.InstallsFilePath;
        File.WriteAllText(installs, "{}");
        var clientSettings = Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json");
        File.WriteAllText(clientSettings, "{\"secret\":true}");

        var oldRun = Path.Combine(_paths.SandboxRunsDirectory, "run_old");
        var newRun = Path.Combine(_paths.SandboxRunsDirectory, "run_new");
        Directory.CreateDirectory(oldRun);
        Directory.CreateDirectory(newRun);
        File.WriteAllBytes(Path.Combine(oldRun, "old.bin"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(newRun, "new.bin"), new byte[1000]);
        Directory.SetLastWriteTimeUtc(oldRun, DateTime.UtcNow.AddHours(-2));
        Directory.SetLastWriteTimeUtc(newRun, DateTime.UtcNow.AddMinutes(-5));

        var result = _hygiene.PruneIfNeeded(maxBytesOverride: 1500);

        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(oldRun));
        Assert.True(Directory.Exists(newRun));
        Assert.True(File.Exists(installs));
        Assert.True(File.Exists(clientSettings));
    }

    [Fact]
    public void PruneIfNeeded_FallsBackToDumperCacheThenUnusedCacheDbs_ProtectsActiveDb()
    {
        var dumperOld = Path.Combine(_paths.SandboxDumperCacheDirectory, "1.21.6_net8.0");
        Directory.CreateDirectory(dumperOld);
        File.WriteAllBytes(Path.Combine(dumperOld, "d.dll"), new byte[1000]);

        var oldDb = Path.Combine(_paths.CacheDirectory, "assets_1.21.6.db");
        var activeDb = Path.Combine(_paths.CacheDirectory, "assets_1.23.0.db");
        File.WriteAllBytes(oldDb, new byte[1000]);
        File.WriteAllBytes(activeDb, new byte[500]);
        File.SetLastWriteTimeUtc(activeDb, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(oldDb, DateTime.UtcNow.AddDays(-5));

        var result = _hygiene.PruneIfNeeded(protectedPaths: [activeDb], maxBytesOverride: 600);

        Assert.False(Directory.Exists(dumperOld));
        Assert.False(File.Exists(oldDb));
        Assert.True(File.Exists(activeDb));
        Assert.True(result.BytesAfter <= 600);
    }
}
