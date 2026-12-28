using System.IO.Compression;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Validation;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Packaging;

public sealed record ModPackageRequest(
    string ModPath,
    string? OutputPath = null,
    string? Version = null,
    bool BuildCode = true,
    bool ValidateFirst = true,
    bool IncludePdb = false,
    bool Overwrite = false);

public sealed record ModPackageReport(
    bool IsSuccess,
    string ModId,
    string ModVersion,
    string OutputZipPath,
    long SizeBytes,
    string Sha256,
    int IncludedFileCount,
    int ExcludedFileCount,
    int ValidationErrorCount,
    int ValidationWarningCount,
    string SummaryMessage);

public sealed class ModPackagerService(InstallRegistryService _registry, ModValidatorService _validator)
{
    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".sln", ".slnx", ".cs", ".user", ".suo",
        ".py", ".pyc", ".ps1", ".sh", ".bat", ".cmd"
    };

    private static readonly HashSet<string> AllowedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "modinfo.json", "modicon.png"
    };

    public ModPackageReport PackageMod(ModPackageRequest request)
    {
        var (fullModDir, modId, modVersion, profile, outputZipPath) = ValidatePackageRequest(request);
        int validationErrors = 0;
        int validationWarnings = 0;
        if (request.ValidateFirst)
        {
            var valReport = _validator.ValidateMod(fullModDir, request.Version, buildCode: request.BuildCode);
            validationErrors = valReport.ErrorCount;
            validationWarnings = valReport.WarningCount;
            if (validationErrors > 0)
            {
                return BuildAbortedReport(modId, modVersion, outputZipPath, 0, validationErrors, validationWarnings,
                    $"Packaging aborted: validation reported {validationErrors} error(s) and {validationWarnings} warning(s). Run vs_validate_mod for details.");
            }
        }

        return ExecutePackaging(request, fullModDir, modId, modVersion, profile, outputZipPath, validationErrors, validationWarnings);
    }

    private (string FullModDir, string ModId, string ModVersion, VsInstallProfile? Profile, string OutputZipPath) ValidatePackageRequest(ModPackageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModPath))
            throw new InvalidOperationException("modPath must not be empty.");

        var fullModDir = Path.GetFullPath(request.ModPath);
        if (!Directory.Exists(fullModDir))
            throw new InvalidOperationException($"Mod directory '{fullModDir}' does not exist.");

        var modInfoPath = Path.Combine(fullModDir, "modinfo.json");
        if (!File.Exists(modInfoPath))
            throw new InvalidOperationException($"Missing root 'modinfo.json' in '{fullModDir}'.");

        var (modId, modVersion) = ReadModIdentity(modInfoPath);
        var profile = TryResolveInstall(request.Version);
        var outputZipPath = ResolveAndValidateOutputZipPath(request.OutputPath, fullModDir, modId, modVersion, profile);
        if (File.Exists(outputZipPath) && !request.Overwrite)
            throw new InvalidOperationException($"Output archive '{outputZipPath}' already exists. Pass overwrite=true to replace it.");

        return (fullModDir, modId, modVersion, profile, outputZipPath);
    }

    private static ModPackageReport ExecutePackaging(
        ModPackageRequest request,
        string fullModDir,
        string modId,
        string modVersion,
        VsInstallProfile? profile,
        string outputZipPath,
        int validationErrors,
        int validationWarnings)
    {
        var (entries, excludedCount) = CollectSourceEntries(fullModDir, request.IncludePdb);
        var tempDirs = new List<string>();
        try
        {
            if (request.BuildCode)
            {
                var buildErrors = AddBuiltCodeEntries(fullModDir, profile, request.IncludePdb, entries, tempDirs);
                if (buildErrors.Count > 0)
                {
                    return BuildAbortedReport(modId, modVersion, outputZipPath, excludedCount, validationErrors + buildErrors.Count, validationWarnings,
                        $"Packaging aborted: {string.Join(" | ", buildErrors)}");
                }
            }

            if (!entries.ContainsKey("modinfo.json"))
                throw new InvalidOperationException("Archive is missing root 'modinfo.json'.");

            var (sizeBytes, sha256) = WriteZipAtomically(outputZipPath, entries, request.Overwrite);
            return new ModPackageReport(true, modId, modVersion, outputZipPath, sizeBytes, sha256, entries.Count, excludedCount, validationErrors, validationWarnings,
                $"Packaged '{modId}' v{modVersion} ({entries.Count} included, {excludedCount} excluded, {sizeBytes} bytes, SHA-256: {sha256}).");
        }
        finally
        {
            foreach (var dir in tempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private static ModPackageReport BuildAbortedReport(
        string modId, string modVersion, string outputZipPath, int excludedCount, int validationErrors, int validationWarnings, string summary) =>
        new(false, modId, modVersion, outputZipPath, 0, "", 0, excludedCount, validationErrors, validationWarnings, summary);

    private static (string ModId, string ModVersion) ReadModIdentity(string modInfoPath)
    {
        var raw = File.ReadAllText(modInfoPath);
        var obj = RelaxedJsonParser.Parse(raw) as JObject
            ?? throw new InvalidOperationException("Root 'modinfo.json' must be a JSON object.");

        var modId = GetStringIgnoreCase(obj, "modid");
        var version = GetStringIgnoreCase(obj, "version");
        if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("Root 'modinfo.json' must define non-empty 'modid' and 'version'.");
        }

        return (modId.Trim(), version.Trim());
    }

    private static string? GetStringIgnoreCase(JObject obj, string key) =>
        obj.Properties()
            .FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
            ?.Value?.ToString();

    private VsInstallProfile? TryResolveInstall(string? version) =>
        _registry.TryResolveInstall(version);

    private static string ResolveAndValidateOutputZipPath(
        string? outputPath,
        string fullModDir,
        string modId,
        string modVersion,
        VsInstallProfile? profile)
    {
        var defaultFileName = $"{SanitizeFileName(modId)}-{SanitizeFileName(modVersion)}.zip";
        string target;
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            var parent = Path.GetDirectoryName(fullModDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                ?? Directory.GetCurrentDirectory();
            target = Path.Combine(parent, defaultFileName);
        }
        else
        {
            var trimmed = Path.GetFullPath(outputPath.Trim());
            target = trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : Path.Combine(trimmed, defaultFileName);
        }

        if (IsInsideDirectory(target, fullModDir))
            throw new InvalidOperationException($"Refusing to write package '{target}' inside source mod directory '{fullModDir}'.");

        ValidateNotInProtectedVsRoots(target, profile);
        return target;
    }

    private static void ValidateNotInProtectedVsRoots(string target, VsInstallProfile? profile)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var forbiddenRoots = new[] { profile?.GamePath, profile?.DefaultDataPath, string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "VintagestoryData") };
        foreach (var root in forbiddenRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            if (IsInsideDirectory(target, Path.GetFullPath(root!)))
                throw new InvalidOperationException($"Refusing to write package '{target}' inside protected Vintage Story directory '{root}'.");
        }

        var targetDir = NormalizeDir(Path.GetDirectoryName(target) ?? target);
        var exactForbidden = new[] { appData, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        foreach (var f in exactForbidden.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            if (string.Equals(targetDir, NormalizeDir(f), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to write package directly into '{f}'.");
        }
    }

    private static (Dictionary<string, string> Entries, int ExcludedCount) CollectSourceEntries(string fullModDir, bool includePdb)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int excluded = 0;

        foreach (var file in Directory.EnumerateFiles(fullModDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(fullModDir, file).Replace('\\', '/');
            if (ShouldExclude(rel, includePdb))
            {
                excluded++;
                continue;
            }
            entries[rel] = file;
        }

        return (entries, excluded);
    }

    private static bool ShouldExclude(string relPath, bool includePdb)
    {
        var segments = relPath.Split('/');
        var fileName = segments[^1];
        var ext = Path.GetExtension(fileName);

        if (ExcludedExtensions.Contains(ext))
            return true;
        if (!includePdb && ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            return true;
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            ModValidatorService.GameProvidedDlls.Contains(fileName))
            return true;

        return !IsAllowedPackageEntry(segments, fileName, ext);
    }

    private static bool IsAllowedPackageEntry(string[] segments, string fileName, string ext)
    {
        if (segments.Length > 1)
            return segments[0].Equals("assets", StringComparison.OrdinalIgnoreCase);

        if (AllowedRootFiles.Contains(fileName))
            return true;
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            return true;

        return MatchesDocPrefix(fileName, "LICENSE") || MatchesDocPrefix(fileName, "README");
    }

    private static bool MatchesDocPrefix(string fileName, string prefix) =>
        fileName.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        (fileName.Length > prefix.Length &&
         fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
         fileName[prefix.Length] is '.' or '-' or '_');

    private static List<string> AddBuiltCodeEntries(
        string fullModDir,
        VsInstallProfile? profile,
        bool includePdb,
        Dictionary<string, string> entries,
        List<string> tempDirs)
    {
        var errors = new List<string>();
        var csprojs = Directory.EnumerateFiles(fullModDir, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        if (csprojs.Count == 0)
        {
            return errors;
        }

        var gamePath = profile?.GamePath ?? Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(gamePath) || !File.Exists(Path.Combine(gamePath, "VintagestoryAPI.dll")))
        {
            errors.Add("Found .csproj but no Vintage Story install is registered (and VINTAGE_STORY env var is unset) to build it.");
            return errors;
        }

        foreach (var csproj in csprojs)
            BuildAndCollectCsprojEntries(csproj, gamePath, fullModDir, includePdb, entries, tempDirs, errors);

        return errors;
    }

    private static void BuildAndCollectCsprojEntries(
        string csproj,
        string gamePath,
        string fullModDir,
        bool includePdb,
        Dictionary<string, string> entries,
        List<string> tempDirs,
        List<string> errors)
    {
        var buildOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_pkg_" + Guid.NewGuid().ToString("N"));
        tempDirs.Add(buildOut);

        var builtDlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
        var diags = new List<ValidationDiagnostic>();
        ModValidatorService.TryBuildCsproj(csproj, gamePath, buildOut, fullModDir, builtDlls, diags);
        foreach (var d in diags.Where(d => d.Severity == ValidationSeverity.Error))
            errors.Add(d.Message);

        foreach (var (_, diskPath, _) in builtDlls)
        {
            var fileName = Path.GetFileName(diskPath);
            if (!ModValidatorService.GameProvidedDlls.Contains(fileName))
                entries[fileName] = diskPath;
        }

        if (!includePdb || !Directory.Exists(buildOut)) return;
        foreach (var pdb in Directory.EnumerateFiles(buildOut, "*.pdb", SearchOption.TopDirectoryOnly))
            entries[Path.GetFileName(pdb)] = pdb;
    }

    private static (long SizeBytes, string Sha256) WriteZipAtomically(
        string outputZipPath,
        Dictionary<string, string> entries,
        bool overwrite)
    {
        var outDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var tempZip = outputZipPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var (entryName, diskPath) in entries.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    zip.CreateEntryFromFile(diskPath, entryName, CompressionLevel.Optimal);
                }
            }

            File.Move(tempZip, outputZipPath, overwrite: overwrite);
        }
        catch
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            throw;
        }

        var info = new FileInfo(outputZipPath);
        using var stream = File.OpenRead(outputZipPath);
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        return (info.Length, hash);
    }

    private static bool IsInsideDirectory(string candidatePath, string dirPath)
    {
        var normDir = NormalizeDir(dirPath);
        var normCandidate = Path.GetFullPath(candidatePath);
        return normCandidate.StartsWith(normDir, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(NormalizeDir(normCandidate), normDir, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(ch => invalid.Contains(ch) ? '_' : ch));
    }
}
