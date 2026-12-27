using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.InstallRegistry;

public sealed class InstallRegistryService
{
    private readonly ToolkitPaths _paths;
    private readonly Func<string, string?> _envLookup;

    public InstallRegistryService(ToolkitPaths paths, Func<string, string?>? envLookup = null)
    {
        _paths = paths;
        _envLookup = envLookup ?? Environment.GetEnvironmentVariable;
    }

    public ToolkitPaths Paths => _paths;

    public VsInstallProfile RegisterInstall(
        string gamePath,
        string? alias = null,
        string? defaultDataPath = null,
        IEnumerable<string>? modPaths = null,
        bool setAsDefault = false)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            throw new InvalidOperationException("Game path must not be empty.");
        }

        var fullGamePath = Path.GetFullPath(gamePath.Trim());
        var apiDllPath = Path.Combine(fullGamePath, "VintagestoryAPI.dll");
        if (!File.Exists(apiDllPath))
        {
            throw new InvalidOperationException(
                $"Invalid Vintage Story install at '{fullGamePath}': VintagestoryAPI.dll not found.");
        }

        var profile = ProbeInstall(fullGamePath, alias, defaultDataPath, modPaths);

        var doc = LoadDocument();
        var replacedDefaultByPath = !string.IsNullOrWhiteSpace(doc.DefaultVersionId) &&
            doc.Installs.Any(i =>
                string.Equals(i.GamePath, profile.GamePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(i.VersionId, doc.DefaultVersionId, StringComparison.OrdinalIgnoreCase));
        doc.Installs.RemoveAll(i =>
            string.Equals(i.VersionId, profile.VersionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(i.GamePath, profile.GamePath, StringComparison.OrdinalIgnoreCase));
        doc.Installs.Add(profile);

        if (ShouldSetAsDefault(doc, profile, setAsDefault, replacedDefaultByPath))
        {
            doc.DefaultVersionId = profile.VersionId;
        }

        SaveDocumentAtomically(doc);
        return profile;
    }

    private static bool ShouldSetAsDefault(
        InstallRegistryDocument doc,
        VsInstallProfile profile,
        bool setAsDefault,
        bool replacedDefaultByPath) =>
        setAsDefault ||
        replacedDefaultByPath ||
        string.IsNullOrWhiteSpace(doc.DefaultVersionId) ||
        !doc.Installs.Any(i => string.Equals(i.VersionId, doc.DefaultVersionId, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<VsInstallProfile> ListInstalls()
    {
        var doc = LoadDocument();
        return doc.Installs
            .OrderByDescending(i => string.Equals(i.VersionId, doc.DefaultVersionId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => i.VersionId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string? GetDefaultVersionId() => LoadDocument().DefaultVersionId;

    public VsInstallProfile ResolveInstall(string? versionOrAlias = null)
    {
        var doc = LoadDocument();

        if (!string.IsNullOrWhiteSpace(versionOrAlias))
        {
            var key = versionOrAlias.Trim();
            var match = doc.Installs.FirstOrDefault(i =>
                string.Equals(i.VersionId, key, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(i.Alias) && string.Equals(i.Alias, key, StringComparison.OrdinalIgnoreCase)));

            if (match is not null)
            {
                return match;
            }

            var available = doc.Installs.Count == 0
                ? "none registered"
                : string.Join(", ", doc.Installs.Select(i => i.Alias is null ? i.VersionId : $"{i.VersionId} ({i.Alias})"));
            throw new InvalidOperationException(
                $"Vintage Story install '{key}' is not registered. Available: {available}. Run vs_register_install first.");
        }

        if (doc.Installs.Count > 0)
        {
            var def = doc.Installs.FirstOrDefault(i =>
                string.Equals(i.VersionId, doc.DefaultVersionId, StringComparison.OrdinalIgnoreCase));
            return def ?? doc.Installs[0];
        }

        var envProfile = TryGetEnvironmentInstall();
        if (envProfile is not null)
        {
            return envProfile;
        }

        throw new InvalidOperationException(
            $"No Vintage Story installs registered in '{_paths.InstallsFilePath}' and VINTAGE_STORY env var is unset. " +
            "Call vs_register_install with your local game folder path (containing VintagestoryAPI.dll).");
    }

    public VsInstallProfile? TryGetEnvironmentInstall()
    {
        var envPath = _envLookup("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(envPath))
        {
            return null;
        }

        var trimmed = envPath.Trim();
        if (!File.Exists(Path.Combine(trimmed, "VintagestoryAPI.dll")))
        {
            return null;
        }

        return ProbeInstall(Path.GetFullPath(trimmed), alias: "env", defaultDataPath: null, modPaths: null);
    }

    public void UpdateIndexedTimestamp(string versionId, DateTimeOffset indexedAtUtc)
    {
        var doc = LoadDocument();
        var idx = doc.Installs.FindIndex(i => string.Equals(i.VersionId, versionId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return;
        }

        doc.Installs[idx] = doc.Installs[idx] with { IndexedAtUtc = indexedAtUtc };
        SaveDocumentAtomically(doc);
    }

    private static VsInstallProfile ProbeInstall(
        string fullGamePath,
        string? alias,
        string? defaultDataPath,
        IEnumerable<string>? modPaths)
    {
        var apiDllPath = Path.Combine(fullGamePath, "VintagestoryAPI.dll");
        var apiVersion = ReadApiVersion(apiDllPath);
        var versionId = DetectVersionMarker(fullGamePath) ?? apiVersion;
        var tfm = ReadRuntimeTfm(fullGamePath) ?? "unknown";

        var resolvedDataPath = ResolveDefaultDataPath(fullGamePath, defaultDataPath);
        var resolvedModPaths = ResolveModPaths(modPaths, resolvedDataPath);

        return new VsInstallProfile(
            VersionId: versionId,
            GamePath: fullGamePath,
            Tfm: tfm,
            ApiFileVersion: apiVersion,
            Alias: string.IsNullOrWhiteSpace(alias) ? null : alias.Trim(),
            DefaultDataPath: resolvedDataPath,
            ModPaths: resolvedModPaths,
            IndexedAtUtc: null);
    }

    private static string? ResolveDefaultDataPath(string fullGamePath, string? defaultDataPath) =>
        !string.IsNullOrWhiteSpace(defaultDataPath)
            ? Path.GetFullPath(defaultDataPath.Trim())
            : Directory.Exists(Path.Combine(fullGamePath, "Data"))
                ? Path.Combine(fullGamePath, "Data")
                : null;

    private static List<string> ResolveModPaths(IEnumerable<string>? modPaths, string? resolvedDataPath)
    {
        if (modPaths is not null)
            return modPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p.Trim())).ToList();
        if (resolvedDataPath is not null && Directory.Exists(Path.Combine(resolvedDataPath, "Mods")))
            return [Path.Combine(resolvedDataPath, "Mods")];
        return [];
    }

    private static string? DetectVersionMarker(string gamePath)
    {
        var assetsDir = Path.Combine(gamePath, "assets");
        if (!Directory.Exists(assetsDir))
        {
            return null;
        }

        var marker = Directory.EnumerateFiles(assetsDir, "version-*.txt", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (marker is null)
        {
            return null;
        }

        var fileName = Path.GetFileNameWithoutExtension(marker);
        const string prefix = "version-";
        return fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && fileName.Length > prefix.Length
            ? fileName[prefix.Length..]
            : null;
    }

    private static string ReadApiVersion(string apiDllPath)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(apiDllPath);
            if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
            {
                return fvi.FileVersion.Trim();
            }
        }
        catch { }

        try
        {
            using var fs = File.OpenRead(apiDllPath);
            using var pe = new PEReader(fs);
            var mr = pe.GetMetadataReader();
            return mr.GetAssemblyDefinition().Version.ToString();
        }
        catch
        {
            return "0.0.0";
        }
    }

    private static string? ReadRuntimeTfm(string gamePath)
    {
        var cfgPath = Path.Combine(gamePath, "Vintagestory.runtimeconfig.json");
        if (!File.Exists(cfgPath))
        {
            return null;
        }

        try
        {
            var obj = JObject.Parse(File.ReadAllText(cfgPath));
            return obj["runtimeOptions"]?["tfm"]?.Value<string>();
        }
        catch
        {
            return null;
        }
    }

    private InstallRegistryDocument LoadDocument()
    {
        if (!File.Exists(_paths.InstallsFilePath))
        {
            return new InstallRegistryDocument();
        }

        var json = File.ReadAllText(_paths.InstallsFilePath);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new InstallRegistryDocument();
        }

        try
        {
            var doc = JsonConvert.DeserializeObject<InstallRegistryDocument>(json);
            if (doc is null || doc.Installs is null)
            {
                BackupCorruptInstallsFile();
                return new InstallRegistryDocument();
            }
            return doc;
        }
        catch (JsonException)
        {
            BackupCorruptInstallsFile();
            return new InstallRegistryDocument();
        }
    }

    private void BackupCorruptInstallsFile()
    {
        try
        {
            File.Copy(_paths.InstallsFilePath, _paths.InstallsFilePath + ".corrupt", overwrite: true);
        }
        catch
        {
            // Best-effort backup of malformed registry file
        }
    }

    private void SaveDocumentAtomically(InstallRegistryDocument doc)
    {
        Directory.CreateDirectory(_paths.HomeDirectory);
        var tmpPath = _paths.InstallsFilePath + ".tmp";
        var json = JsonConvert.SerializeObject(doc, Formatting.Indented);
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, _paths.InstallsFilePath, overwrite: true);
    }
}
