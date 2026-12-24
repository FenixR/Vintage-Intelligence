using Newtonsoft.Json.Linq;
using VSModToolkit.Core.DebugBridge;

namespace VSModToolkit.Core.InstallRegistry;

public sealed record StoragePruneResult(
    long BytesBefore,
    long BytesAfter,
    int DeletedCount,
    IReadOnlyList<string> DeletedPaths);

public sealed class StorageHygieneService
{
    private readonly ToolkitPaths _paths;

    public StorageHygieneService(ToolkitPaths paths)
    {
        _paths = paths;
    }

    public long MeasureHomeDirectoryBytes() => GetDirectorySizeSafe(_paths.HomeDirectory);

    public StoragePruneResult PruneIfNeeded(
        IEnumerable<string>? protectedPaths = null,
        long? maxBytesOverride = null)
    {
        var maxBytes = maxBytesOverride ?? ToolkitPaths.MaxTotalStorageBytes;
        var deleted = new List<string>();
        var totalBefore = MeasureHomeDirectoryBytes();

        if (totalBefore <= maxBytes || !Directory.Exists(_paths.HomeDirectory))
        {
            return new StoragePruneResult(totalBefore, totalBefore, 0, deleted);
        }

        var protectedNormalized = BuildProtectedSet(protectedPaths);
        var currentBytes = totalBefore;

        // Tier 1: old smoke-test run folders (logs/worlds/staged mods)
        currentBytes = PruneDirectories(_paths.SandboxRunsDirectory, protectedNormalized, maxBytes, currentBytes, deleted);
        if (currentBytes <= maxBytes)
        {
            return new StoragePruneResult(totalBefore, currentBytes, deleted.Count, deleted);
        }

        // Tier 2: cached compiled runtime dumper mods (rebuildable)
        currentBytes = PruneDirectories(_paths.SandboxDumperCacheDirectory, protectedNormalized, maxBytes, currentBytes, deleted);
        if (currentBytes <= maxBytes)
        {
            return new StoragePruneResult(totalBefore, currentBytes, deleted.Count, deleted);
        }

        // Tier 2b: cached compiled debug bridge mods (rebuildable)
        currentBytes = PruneDirectories(_paths.SandboxDebugBridgeCacheDirectory, protectedNormalized, maxBytes, currentBytes, deleted);
        if (currentBytes <= maxBytes)
        {
            return new StoragePruneResult(totalBefore, currentBytes, deleted.Count, deleted);
        }

        // Tier 3: oldest unused SQLite cache databases (rebuildable on demand)
        currentBytes = PruneFiles(_paths.CacheDirectory, "*.db", protectedNormalized, maxBytes, currentBytes, deleted);

        return new StoragePruneResult(totalBefore, currentBytes, deleted.Count, deleted);
    }

    private static long PruneDirectories(
        string parentDir,
        HashSet<string> protectedPaths,
        long maxBytes,
        long currentBytes,
        List<string> deleted)
    {
        if (!Directory.Exists(parentDir))
        {
            return currentBytes;
        }

        var candidates = SafeEnumerateDirectories(parentDir)
            .Select(dir => new { Path = dir, Full = NormalizePath(dir), Modified = GetLastWriteUtcSafe(dir) })
            .OrderBy(x => x.Modified)
            .ToList();

        foreach (var item in candidates)
        {
            if (currentBytes <= maxBytes) break;
            if (IsProtected(item.Full, protectedPaths)) continue;

            var size = GetDirectorySizeSafe(item.Path);
            if (TryDeleteDirectory(item.Path))
            {
                deleted.Add(item.Path);
                currentBytes = Math.Max(0, currentBytes - size);
            }
        }

        return currentBytes;
    }

    private static long PruneFiles(
        string parentDir,
        string searchPattern,
        HashSet<string> protectedPaths,
        long maxBytes,
        long currentBytes,
        List<string> deleted)
    {
        if (!Directory.Exists(parentDir))
        {
            return currentBytes;
        }

        var candidates = SafeEnumerateFiles(parentDir, searchPattern)
            .Where(f => !f.EndsWith(".building.db", StringComparison.OrdinalIgnoreCase))
            .Select(file => new { Path = file, Full = NormalizePath(file), Modified = GetFileLastWriteUtcSafe(file) })
            .OrderBy(x => x.Modified)
            .ToList();

        foreach (var item in candidates)
        {
            if (currentBytes <= maxBytes) break;
            if (IsProtected(item.Full, protectedPaths)) continue;

            var size = GetFileSizeSafe(item.Path);
            if (TryDeleteFile(item.Path))
            {
                deleted.Add(item.Path);
                currentBytes = Math.Max(0, currentBytes - size);
            }
        }

        return currentBytes;
    }

    private HashSet<string> BuildProtectedSet(IEnumerable<string>? extraProtected)
    {
        var set = new HashSet<string>(PathComparer)
        {
            NormalizePath(_paths.InstallsFilePath),
            NormalizePath(_paths.InstallsFilePath + ".corrupt"),
            NormalizePath(_paths.InstallsFilePath + ".tmp"),
            NormalizePath(Path.Combine(_paths.SandboxClientDataDirectory, "clientsettings.json"))
        };

        foreach (var file in SafeEnumerateFiles(_paths.SandboxDebugSessionsDirectory, "*.json"))
        {
            AddActiveDebugSessionProtections(file, set);
        }

        if (extraProtected is not null)
        {
            foreach (var path in extraProtected)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    set.Add(NormalizePath(path));
                }
            }
        }

        return set;
    }

    private static void AddActiveDebugSessionProtections(string descriptorPath, HashSet<string> set)
    {
        try
        {
            var json = JObject.Parse(File.ReadAllText(descriptorPath));
            var pid = json.Value<int?>("pid") ?? json.Value<int?>("Pid") ?? 0;
            var companionPid = json.Value<int?>("companionPid") ?? json.Value<int?>("CompanionPid") ?? 0;
            if (!SystemDebugProcessLauncher.IsProcessAliveById(pid) && !SystemDebugProcessLauncher.IsProcessAliveById(companionPid))
            {
                return;
            }

            set.Add(NormalizePath(descriptorPath));
            var runDir = json.Value<string>("runDir") ?? json.Value<string>("RunDir");
            if (!string.IsNullOrWhiteSpace(runDir))
            {
                set.Add(NormalizePath(runDir));
            }
        }
        catch
        {
            // Ignore unreadable or malformed session descriptors.
        }
    }

    private static bool IsProtected(string normalizedCandidate, HashSet<string> protectedPaths)
    {
        foreach (var p in protectedPaths)
        {
            if (string.Equals(normalizedCandidate, p, PathComparison))
            {
                return true;
            }

            // Protect a directory if a protected file lives inside it (e.g. clientsettings.json).
            var dirPrefix = normalizedCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (p.StartsWith(dirPrefix, PathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private static StringComparer PathComparer =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).ToList(); }
        catch { return []; }
    }

    private static long GetDirectorySizeSafe(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                total += GetFileSizeSafe(file);
            }
        }
        catch { }
        return total;
    }

    private static long GetFileSizeSafe(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static DateTime GetLastWriteUtcSafe(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir); }
        catch { return DateTime.MaxValue; }
    }

    private static DateTime GetFileLastWriteUtcSafe(string file)
    {
        try { return File.GetLastWriteTimeUtc(file); }
        catch { return DateTime.MaxValue; }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
