using System.IO.Compression;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Validation;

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

public sealed class ModPackagerService
{
    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "src", "obj", "bin", ".git", ".vs", "node_modules", "merged-assets", "_notes", "temp", "logs", "reports"
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".sln", ".slnx", ".cs", ".user", ".suo"
    };

    private readonly InstallRegistryService _registry;
    private readonly ModValidatorService _validator;

    public ModPackagerService(InstallRegistryService registry, ModValidatorService validator)
    {
        _registry = registry;
        _validator = validator;
    }

    public ModPackageReport PackageMod(ModPackageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModPath))
        {
            throw new InvalidOperationException("modPath must not be empty.");
        }

        var fullModDir = Path.GetFullPath(request.ModPath);
        if (!Directory.Exists(fullModDir))
        {
            throw new InvalidOperationException($"Mod directory '{fullModDir}' does not exist.");
        }

        var modInfoPath = Path.Combine(fullModDir, "modinfo.json");
        if (!File.Exists(modInfoPath))
        {
            throw new InvalidOperationException($"Missing root 'modinfo.json' in '{fullModDir}'.");
        }

        var (modId, modVersion) = ReadModIdentity(modInfoPath);
        var profile = TryResolveInstall(request.Version);
        var outputZipPath = ResolveAndValidateOutputZipPath(request.OutputPath, fullModDir, modId, modVersion, profile);

        if (File.Exists(outputZipPath) && !request.Overwrite)
        {
            throw new InvalidOperationException($"Output archive '{outputZipPath}' already exists. Pass overwrite=true to replace it.");
        }

        int validationErrors = 0;
        int validationWarnings = 0;
        if (request.ValidateFirst)
        {
            var valReport = _validator.ValidateMod(fullModDir, request.Version, buildCode: request.BuildCode);
            validationErrors = valReport.ErrorCount;
            validationWarnings = valReport.WarningCount;
            if (validationErrors > 0)
            {
                return new ModPackageReport(
                    IsSuccess: false,
                    ModId: modId,
                    ModVersion: modVersion,
                    OutputZipPath: outputZipPath,
                    SizeBytes: 0,
                    Sha256: "",
                    IncludedFileCount: 0,
                    ExcludedFileCount: 0,
                    ValidationErrorCount: validationErrors,
                    ValidationWarningCount: validationWarnings,
                    SummaryMessage: $"Packaging aborted: validation reported {validationErrors} error(s) and {validationWarnings} warning(s). Run vs_validate_mod for details.");
            }
        }

        var (entries, excludedCount) = CollectSourceEntries(fullModDir, request.IncludePdb);
        var tempDirs = new List<string>();
        try
        {
            if (request.BuildCode)
            {
                var buildErrors = AddBuiltCodeEntries(fullModDir, profile, request.IncludePdb, entries, tempDirs);
                if (buildErrors.Count > 0)
                {
                    return new ModPackageReport(
                        IsSuccess: false,
                        ModId: modId,
                        ModVersion: modVersion,
                        OutputZipPath: outputZipPath,
                        SizeBytes: 0,
                        Sha256: "",
                        IncludedFileCount: 0,
                        ExcludedFileCount: excludedCount,
                        ValidationErrorCount: validationErrors + buildErrors.Count,
                        ValidationWarningCount: validationWarnings,
                        SummaryMessage: $"Packaging aborted: {string.Join(" | ", buildErrors)}");
                }
            }

            if (!entries.ContainsKey("modinfo.json"))
            {
                throw new InvalidOperationException("Archive is missing root 'modinfo.json'.");
            }

            var (sizeBytes, sha256) = WriteZipAtomically(outputZipPath, entries, request.Overwrite);
            return new ModPackageReport(
                IsSuccess: true,
                ModId: modId,
                ModVersion: modVersion,
                OutputZipPath: outputZipPath,
                SizeBytes: sizeBytes,
                Sha256: sha256,
                IncludedFileCount: entries.Count,
                ExcludedFileCount: excludedCount,
                ValidationErrorCount: validationErrors,
                ValidationWarningCount: validationWarnings,
                SummaryMessage: $"Packaged '{modId}' v{modVersion} ({entries.Count} included, {excludedCount} excluded, {sizeBytes} bytes, SHA-256: {sha256}).");
        }
        finally
        {
            foreach (var dir in tempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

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

    private VsInstallProfile? TryResolveInstall(string? version)
    {
        try
        {
            return _registry.ResolveInstall(version);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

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
        {
            throw new InvalidOperationException($"Refusing to write package '{target}' inside source mod directory '{fullModDir}'.");
        }

        var forbiddenRoots = new List<string?>
        {
            profile?.GamePath,
            profile?.DefaultDataPath,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } appData
                ? Path.Combine(appData, "VintagestoryData")
                : null
        };

        foreach (var root in forbiddenRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) && IsInsideDirectory(target, Path.GetFullPath(root)))
            {
                throw new InvalidOperationException($"Refusing to write package '{target}' inside protected Vintage Story directory '{root}'.");
            }
        }

        var exactForbidden = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        var targetDir = Path.GetDirectoryName(target) ?? target;
        foreach (var f in exactForbidden)
        {
            if (!string.IsNullOrWhiteSpace(f) &&
                string.Equals(NormalizeDir(targetDir), NormalizeDir(f), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing to write package directly into '{f}'.");
            }
        }

        return target;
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
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedDirNames.Contains(segments[i]))
            {
                return true;
            }
        }

        var fileName = segments[^1];
        var ext = Path.GetExtension(fileName);
        if (ExcludedExtensions.Contains(ext))
        {
            return true;
        }

        if (!includePdb && ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            ModValidatorService.GameProvidedDlls.Contains(fileName))
        {
            return true;
        }

        return false;
    }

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
        {
            var buildOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_pkg_" + Guid.NewGuid().ToString("N"));
            tempDirs.Add(buildOut);

            var builtDlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
            var diags = new List<ValidationDiagnostic>();
            ModValidatorService.TryBuildCsproj(csproj, gamePath, buildOut, fullModDir, builtDlls, diags);
            foreach (var d in diags.Where(d => d.Severity == ValidationSeverity.Error))
            {
                errors.Add(d.Message);
            }

            foreach (var (_, diskPath, _) in builtDlls)
            {
                var fileName = Path.GetFileName(diskPath);
                if (ModValidatorService.GameProvidedDlls.Contains(fileName))
                {
                    continue;
                }
                entries[fileName] = diskPath;
            }

            if (includePdb && Directory.Exists(buildOut))
            {
                foreach (var pdb in Directory.EnumerateFiles(buildOut, "*.pdb", SearchOption.TopDirectoryOnly))
                {
                    entries[Path.GetFileName(pdb)] = pdb;
                }
            }
        }

        return errors;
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
