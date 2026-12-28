using System.Text;

namespace VSModToolkit.Core.InstallRegistry;

public sealed class ToolkitPaths
{
    public const long MaxTotalStorageBytes = 500L * 1024 * 1024;

    public string HomeDirectory { get; }
    public string InstallsFilePath => Path.Combine(HomeDirectory, "installs.json");
    public string CacheDirectory => Path.Combine(HomeDirectory, "cache");
    public string SandboxDirectory => Path.Combine(HomeDirectory, "sandbox");
    public string SandboxRunsDirectory => Path.Combine(SandboxDirectory, "runs");
    public string SandboxClientDataDirectory => Path.Combine(SandboxDirectory, "client-data");
    public string SandboxClientLocksDirectory => Path.Combine(SandboxDirectory, "client-locks");
    public string SandboxWorldsDirectory => Path.Combine(SandboxDirectory, "worlds");
    public string SandboxDumperCacheDirectory => Path.Combine(SandboxDirectory, "dumper-cache");
    public string SandboxDebugSessionsDirectory => Path.Combine(SandboxDirectory, "debug-sessions");
    public string SandboxDebugBridgeCacheDirectory => Path.Combine(SandboxDirectory, "debug-bridge-cache");

    public ToolkitPaths(string? homeDirectoryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(homeDirectoryOverride))
        {
            HomeDirectory = Path.GetFullPath(homeDirectoryOverride);
            return;
        }

        var envHome = Environment.GetEnvironmentVariable("VSMODTOOLKIT_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            HomeDirectory = Path.GetFullPath(envHome);
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        HomeDirectory = Path.Combine(localAppData, "VSModToolkit");
    }

    public string GetAssetsCachePath(string versionId) =>
        Path.Combine(CacheDirectory, $"assets_{SanitizeVersionId(versionId)}.db");

    public string GetApiCachePath(string versionId) =>
        Path.Combine(CacheDirectory, $"api_{SanitizeVersionId(versionId)}.db");

    public static string SanitizeVersionId(string versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            return "unknown";
        }

        var sb = new StringBuilder(versionId.Length);
        foreach (var ch in versionId.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        var result = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(result) ? "unknown" : result;
    }
}
