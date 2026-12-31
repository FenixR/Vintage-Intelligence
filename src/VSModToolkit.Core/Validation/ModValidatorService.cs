using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Scaffolding;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Validation;

public sealed partial class ModValidatorService(
    InstallRegistryService _registry,
    AssetIndexService _assetIndex,
    ApiIndexService _apiIndex)
{
    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules"
    };

    private static readonly HashSet<string> ValidModTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Theme", "Content", "Code"
    };

    private static readonly HashSet<string> ValidSides = new(StringComparer.OrdinalIgnoreCase)
    {
        "Universal", "Client", "Server"
    };

    internal static readonly HashSet<string> StrayScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py", ".pyc", ".ps1", ".sh", ".bat", ".cmd"
    };

    internal static readonly HashSet<string> GameProvidedDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "VintagestoryAPI.dll",
        "VintagestoryLib.dll",
        "VSEssentials.dll",
        "VSSurvivalMod.dll",
        "VSCreativeMod.dll",
        "0Harmony.dll",
        "protobuf-net.dll",
        "cairo-sharp.dll",
        "Tavis.JsonPatch.dll",
        "Newtonsoft.Json.dll"
    };

    public ModValidationReport ValidateMod(string modPath, string? version = null, bool buildCode = true)
    {
        if (string.IsNullOrWhiteSpace(modPath))
        {
            throw new InvalidOperationException("modPath must not be empty.");
        }

        var fullPath = Path.GetFullPath(modPath);
        var isZip = File.Exists(fullPath) && fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var isDir = Directory.Exists(fullPath);

        if (!isZip && !isDir)
        {
            throw new InvalidOperationException($"Mod path '{fullPath}' does not exist as a directory or .zip archive.");
        }

        var diagnostics = new List<ValidationDiagnostic>();
        VsInstallProfile? profile = TryResolveProfile(version, diagnostics);

        var modAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jsonEntries = new List<(string RelPath, string Content)>();
        var dllFiles = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
        var strayScripts = new List<string>();
        string? modInfoContent = null;
        var tempFiles = new List<string>();
        var tempDirs = new List<string>();

        try
        {
            if (isZip)
                LoadFromZip(fullPath, modAssets, jsonEntries, dllFiles, strayScripts, tempFiles, ref modInfoContent);
            else
                LoadFromDirectory(fullPath, modAssets, jsonEntries, dllFiles, strayScripts, ref modInfoContent);

            var (modId, modType, modSide, requiredOnClient, requiredOnServer) = ValidateModInfo(modInfoContent, diagnostics);
            var builtDlls = BuildModProjectsIfRequested(fullPath, isDir, buildCode, profile, tempDirs, diagnostics);
            ValidateJsonAssets(jsonEntries, modId, modAssets, profile, builtDlls.Concat(dllFiles), diagnostics);
            CheckLangAssets(modId, jsonEntries, diagnostics);
            CheckStrayScripts(strayScripts, diagnostics);
            InspectModDlls(builtDlls.Concat(dllFiles), modSide, requiredOnClient, requiredOnServer, diagnostics);

            return new ModValidationReport(
                fullPath, modId, modType, modSide, profile?.VersionId,
                jsonEntries.Count + dllFiles.Count + (modInfoContent is not null ? 1 : 0),
                diagnostics);
        }
        finally
        {
            foreach (var f in tempFiles) FileSystemHelpers.TryDeleteFile(f);
            foreach (var d in tempDirs) FileSystemHelpers.TryDeleteDirectory(d);
        }
    }

    internal static List<(string DisplayPath, string DiskPath, bool IsTemp)> BuildModProjectsIfRequested(
        string fullPath,
        bool isDir,
        bool buildCode,
        VsInstallProfile? profile,
        List<string> tempDirs,
        List<ValidationDiagnostic> diagnostics)
    {
        var builtDlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
        if (!isDir || !buildCode) return builtDlls;

        var csprojs = Directory.EnumerateFiles(fullPath, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        if (csprojs.Count == 0) return builtDlls;

        var gamePath = profile?.GamePath ?? Environment.GetEnvironmentVariable("VINTAGE_STORY");
        if (string.IsNullOrWhiteSpace(gamePath) || !File.Exists(Path.Combine(gamePath, "VintagestoryAPI.dll")))
            return builtDlls;

        foreach (var csproj in csprojs)
        {
            var buildOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_build_" + Guid.NewGuid().ToString("N"));
            tempDirs.Add(buildOut);
            TryBuildCsproj(csproj, gamePath, buildOut, fullPath, builtDlls, diagnostics);
        }
        return builtDlls;
    }

    private void ValidateJsonAssets(
        List<(string RelPath, string Content)> jsonEntries,
        string? modId,
        HashSet<string> modAssets,
        VsInstallProfile? profile,
        IEnumerable<(string DisplayPath, string DiskPath, bool IsTemp)> allDlls,
        List<ValidationDiagnostic> diagnostics)
    {
        var modDefinedTypes = CollectModDefinedTypes(allDlls);
        var worldPropCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var modWorldProps = BuildModWorldPropertyMap(jsonEntries);

        foreach (var (relPath, content) in jsonEntries)
            ValidateSingleJsonAsset(relPath, content, modId, modAssets, profile, modDefinedTypes, modWorldProps, worldPropCache, diagnostics);
    }

    private void ValidateSingleJsonAsset(
        string relPath,
        string content,
        string? modId,
        HashSet<string> modAssets,
        VsInstallProfile? profile,
        HashSet<string> modDefinedTypes,
        Dictionary<string, int> modWorldProps,
        Dictionary<string, int> worldPropCache,
        List<ValidationDiagnostic> diagnostics)
    {
        var syntax = RelaxedJsonParser.ValidateSyntax(content);
        if (!syntax.IsValid)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "JSON-SYNTAX", ValidationSeverity.Error, relPath, syntax.LineNumber,
                $"Invalid relaxed JSON at line {syntax.LineNumber}, col {syntax.LinePosition}: {syntax.ErrorMessage}"));
            return;
        }

        JToken root;
        try { root = RelaxedJsonParser.Parse(content); }
        catch { return; }

        var norm = relPath.Replace('\\', '/');
        if (IsWildcardCheckedCategory(norm))
        {
            var assetDomain = ExtractAssetDomain(norm) ?? modId;
            WildcardReachabilityAnalyzer.AnalyzeAsset(
                norm, root, diagnostics,
                propRef => ResolveWorldPropertyVariantCount(propRef, assetDomain, modId, modWorldProps, profile, worldPropCache));
            CheckMissingAssetReferences(norm, root, modId, modAssets, profile, diagnostics);
            CheckUnrewrittenCloneTargets(norm, root, assetDomain, diagnostics);
            CheckInPieProperties(norm, root, diagnostics);
        }

        if (IsAssetCategory(norm, "entities"))
            CheckEntityMultiplyDomains(norm, root, diagnostics);

        if (IsAssetCategory(norm, "abilities") || IsAssetCategory(norm, "statetrees"))
            CheckDollarTypes(norm, root, profile, modDefinedTypes, diagnostics);
    }

    private static readonly Regex CloneCodeRegex = new(
        @"^(?<kind>[a-z]+)-(?<tier>wild|superb)-(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static void CheckInPieProperties(
        string relPath,
        JToken root,
        List<ValidationDiagnostic> diagnostics)
    {
        if (root is not JObject obj) return;
        var pieTex = obj["attributes"]?["inPieProperties"]?["texture"];
        if (pieTex is JObject)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "PIE-TEXTURE-OBJECT",
                ValidationSeverity.Warning,
                relPath,
                null,
                "attributes.inPieProperties.texture must be a plain string path, not a JSON object (e.g. {\"base\": ...}).",
                "Replace with a string such as \"domain:block/food/pie/filling{bakeLevel}\" (where {bakeLevel} expands to 1..4)."));
        }
    }

    internal static void CheckUnrewrittenCloneTargets(
        string relPath,
        JToken root,
        string? assetDomain,
        List<ValidationDiagnostic> diagnostics)
    {
        if (root is not JObject obj) return;
        var code = obj.Value<string>("code");
        if (string.IsNullOrWhiteSpace(code)) return;

        var m = CloneCodeRegex.Match(code);
        if (!m.Success) return;

        var expectedBase = BuildCloneBaseCandidate(m.Groups["kind"].Value, m.Groups["rest"].Value);
        if (obj["attributes"] is not JObject attrs) return;

        CheckStaticCloneTarget(relPath, assetDomain, expectedBase,
            "waterTightContainerProps.whenSpilled.stack.code",
            attrs["waterTightContainerProps"]?["whenSpilled"]?["stack"]?.Value<string>("code"),
            diagnostics);
        CheckStaticCloneTarget(relPath, assetDomain, expectedBase,
            "juiceableProperties.pressedStack.code",
            attrs["juiceableProperties"]?["pressedStack"]?.Value<string>("code"),
            diagnostics);
        CheckStaticCloneTarget(relPath, assetDomain, expectedBase,
            "juiceableProperties.liquidStack.code",
            attrs["juiceableProperties"]?["liquidStack"]?.Value<string>("code"),
            diagnostics);
    }

    private static string BuildCloneBaseCandidate(string kind, string rest)
    {
        var dunderIdx = rest.IndexOf("__", StringComparison.Ordinal);
        return dunderIdx > 0
            ? $"{rest[..dunderIdx]}:{rest[(dunderIdx + 2)..]}"
            : $"{kind}-{rest}";
    }

    private static void CheckStaticCloneTarget(
        string relPath,
        string? assetDomain,
        string expectedBase,
        string fieldPath,
        string? targetCode,
        List<ValidationDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(targetCode)) return;
        var normTarget = targetCode.Trim();
        var isForeignBase = expectedBase.Contains(':') && string.Equals(normTarget, expectedBase, StringComparison.OrdinalIgnoreCase);
        var isSameDomainBase = !expectedBase.Contains(':') &&
            (string.Equals(normTarget, expectedBase, StringComparison.OrdinalIgnoreCase) ||
             (assetDomain is not null && string.Equals(normTarget, $"{assetDomain}:{expectedBase}", StringComparison.OrdinalIgnoreCase)) ||
             string.Equals(normTarget, $"game:{expectedBase}", StringComparison.OrdinalIgnoreCase));

        if (!isForeignBase && !isSameDomainBase) return;

        diagnostics.Add(new ValidationDiagnostic(
            "CLONE-TARGET-STATIC",
            ValidationSeverity.Warning,
            relPath,
            null,
            $"Cloned variant field '{fieldPath}' still points to base code '{normTarget}'.",
            "Rewrite it to the clone's own code or verify with vs_audit_clone_parity at client runtime."));
    }

    private static bool IsWildcardCheckedCategory(string normPath) =>
        IsAssetCategory(normPath, "blocktypes") || IsAssetCategory(normPath, "itemtypes") || IsAssetCategory(normPath, "entities");

    private static void InspectModDlls(
        IEnumerable<(string DisplayPath, string DiskPath, bool IsTemp)> allDlls,
        string modSide,
        bool? requiredOnClient,
        bool? requiredOnServer,
        List<ValidationDiagnostic> diagnostics)
    {
        var scannedDllNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (displayPath, diskPath, _) in allDlls)
        {
            var fileName = Path.GetFileName(displayPath);
            if (GameProvidedDlls.Contains(fileName))
            {
                diagnostics.Add(new ValidationDiagnostic(
                    "PACKAGED-GAME-DLL", ValidationSeverity.Warning, displayPath, null,
                    $"Game-provided assembly '{fileName}' should not be bundled inside the mod.",
                    "Set <Private>false</Private> on the <Reference> in your .csproj and remove the DLL from the mod package."));
                continue;
            }
            if (!scannedDllNames.Add(fileName)) continue;

            try
            {
                diagnostics.AddRange(CilSideIsolationScanner.ScanAssembly(diskPath, displayPath, modSide));
                diagnostics.AddRange(NetworkContractScanner.ScanAssembly(diskPath, displayPath, modSide, requiredOnClient, requiredOnServer));
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ValidationDiagnostic(
                    "DLL-INSPECT-ERROR", ValidationSeverity.Warning, displayPath, null,
                    $"Could not inspect assembly metadata: {ex.Message}"));
            }
        }
    }

    private VsInstallProfile? TryResolveProfile(string? version, List<ValidationDiagnostic> diagnostics)
    {
        try
        {
            return _registry.ResolveInstall(version);
        }
        catch (InvalidOperationException)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "INSTALL-UNREGISTERED",
                ValidationSeverity.Info,
                "modinfo.json",
                null,
                $"No registered Vintage Story install matched '{version ?? "default"}'. Offline static checks ran; live vanilla asset, 1.23 $type, and dotnet build checks await vs_register_install."));
            return null;
        }
    }

    private static void CheckStrayScripts(List<string> strayScripts, List<ValidationDiagnostic> diagnostics)
    {
        foreach (var relPath in strayScripts)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MOD-STRAY-SCRIPT",
                ValidationSeverity.Warning,
                relPath,
                null,
                $"Stray script file '{relPath}' should not be bundled in a mod package.",
                "Remove it from the mod folder or keep dev scripts outside the packaged directory (vs_package_mod excludes script extensions automatically)."));
        }
    }

    private static void LoadFromDirectory(
        string rootDir,
        HashSet<string> modAssets,
        List<(string RelPath, string Content)> jsonEntries,
        List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles,
        List<string> strayScripts,
        ref string? modInfoContent)
    {
        var modInfoPath = Path.Combine(rootDir, "modinfo.json");
        if (File.Exists(modInfoPath))
        {
            modInfoContent = File.ReadAllText(modInfoPath, Encoding.UTF8);
        }

        var assetsRoot = Path.Combine(rootDir, "assets");
        if (Directory.Exists(assetsRoot))
        {
            foreach (var domainDir in Directory.EnumerateDirectories(assetsRoot))
            {
                var domain = Path.GetFileName(domainDir).ToLowerInvariant();
                foreach (var file in Directory.EnumerateFiles(domainDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(domainDir, file).Replace('\\', '/');
                    modAssets.Add($"{domain}:{rel}");
                }
            }
        }

        foreach (var file in EnumerateModFiles(rootDir))
        {
            var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            if (rel.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                jsonEntries.Add((rel, File.ReadAllText(file, Encoding.UTF8)));
            }
            else if (rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                dllFiles.Add((rel, file, false));
            }
            else if (StrayScriptExtensions.Contains(Path.GetExtension(rel)))
            {
                strayScripts.Add(rel);
            }
        }
    }

    private static IEnumerable<string> EnumerateModFiles(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            yield return file;
        }

        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (IgnoredDirNames.Contains(name))
            {
                continue;
            }

            foreach (var nested in EnumerateModFiles(sub))
            {
                yield return nested;
            }
        }
    }

    private static void LoadFromZip(
        string zipPath,
        HashSet<string> modAssets,
        List<(string RelPath, string Content)> jsonEntries,
        List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles,
        List<string> strayScripts,
        List<string> tempFiles,
        ref string? modInfoContent)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            var segments = norm.Split('/');
            if (segments.Length > 1 && segments.Take(segments.Length - 1).Any(s => IgnoredDirNames.Contains(s)))
            {
                continue;
            }

            if (norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                AddZipAssetKey(norm, modAssets);

            if (norm.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
                modInfoContent = sr.ReadToEnd();
                continue;
            }

            if (norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
                jsonEntries.Add((norm, sr.ReadToEnd()));
            }
            else if (norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                LoadZipDllEntry(entry, norm, dllFiles, tempFiles);
            }
            else if (StrayScriptExtensions.Contains(Path.GetExtension(norm)))
            {
                strayScripts.Add(norm);
            }
        }
    }

    private static void LoadZipDllEntry(
        ZipArchiveEntry entry,
        string norm,
        List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles,
        List<string> tempFiles)
    {
        if (GameProvidedDlls.Contains(Path.GetFileName(norm)))
        {
            dllFiles.Add((norm, "", false));
            return;
        }

        var tmp = Path.Combine(Path.GetTempPath(), $"vsmod_dll_{Guid.NewGuid():N}_{Path.GetFileName(norm)}");
        entry.ExtractToFile(tmp, overwrite: true);
        tempFiles.Add(tmp);
        dllFiles.Add((norm, tmp, true));
    }

    private static void AddZipAssetKey(string norm, HashSet<string> modAssets)
    {
        var after = norm["assets/".Length..];
        var slash = after.IndexOf('/');
        if (slash <= 0) return;
        var domain = after[..slash].ToLowerInvariant();
        var rel = after[(slash + 1)..];
        if (!string.IsNullOrEmpty(rel))
            modAssets.Add($"{domain}:{rel}");
    }

    private static (string? ModId, string? ModType, string Side, bool? RequiredOnClient, bool? RequiredOnServer) ValidateModInfo(
        string? modInfoContent,
        List<ValidationDiagnostic> diagnostics)
    {
        var obj = ParseModInfoObject(modInfoContent, diagnostics);
        if (obj is null) return (null, null, "Universal", null, null);

        string? GetProp(string name) =>
            obj.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

        var modId = GetProp("modid");
        var name = GetProp("name");
        var type = GetProp("type");
        var side = ValidateModInfoCoreFields(obj, modId, name, type, GetProp("side") ?? "Universal", GetProp("version"), diagnostics);
        ValidateModInfoDependencies(obj, diagnostics);

        var requiredOnClient = GetBoolProp(obj, "requiredOnClient");
        var requiredOnServer = GetBoolProp(obj, "requiredOnServer");
        ValidateModInfoSideFlags(side, requiredOnClient, requiredOnServer, diagnostics);

        return (modId, type, side, requiredOnClient, requiredOnServer);
    }

    private static JObject? ParseModInfoObject(string? modInfoContent, List<ValidationDiagnostic> diagnostics)
    {
        if (modInfoContent is null)
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-MISSING", ValidationSeverity.Error, "modinfo.json", null,
                "Missing required 'modinfo.json' at mod root.",
                "Run vs_scaffold_mod or add a valid modinfo.json with type, modid, name, version, and side."));
            return null;
        }

        var syntax = RelaxedJsonParser.ValidateSyntax(modInfoContent);
        if (!syntax.IsValid)
        {
            diagnostics.Add(new ValidationDiagnostic("JSON-SYNTAX", ValidationSeverity.Error, "modinfo.json", syntax.LineNumber,
                $"Invalid JSON in modinfo.json at line {syntax.LineNumber}: {syntax.ErrorMessage}"));
            return null;
        }

        if (RelaxedJsonParser.Parse(modInfoContent) is not JObject obj)
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", 1,
                "modinfo.json root must be a JSON object."));
            return null;
        }

        return obj;
    }

    private static string ValidateModInfoCoreFields(
        JObject obj,
        string? modId,
        string? name,
        string? type,
        string side,
        string? version,
        List<ValidationDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(name))
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, "Required property 'name' is missing or empty."));

        if (string.IsNullOrWhiteSpace(type) || !ValidModTypes.Contains(type))
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, $"Invalid or missing 'type': '{type ?? ""}'. Expected 'Theme', 'Content', or 'Code'."));

        if (!ValidSides.Contains(side))
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, $"Invalid 'side': '{side}'. Expected 'Universal', 'Client', or 'Server'."));
            side = "Universal";
        }

        ValidateModIdAndVersion(modId, name, version, diagnostics);
        return side;
    }

    private static void ValidateModIdAndVersion(string? modId, string? name, string? version, List<ValidationDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(modId) || !ModScaffolderService.IsValidModId(modId))
        {
            var suggested = ModScaffolderService.SuggestValidModId(modId ?? name);
            diagnostics.Add(new ValidationDiagnostic("MODINFO-INVALID-ID", ValidationSeverity.Error, "modinfo.json", null,
                $"Invalid modid '{modId ?? ""}'. Must match ^[a-z][a-z0-9]*$ (lowercase ASCII letters/digits, starting with a letter).",
                $"Change modid to '{suggested}'."));
        }

        if (!string.IsNullOrEmpty(version) && !IsValidSemVer(version))
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SEMVER", ValidationSeverity.Warning, "modinfo.json", null,
                $"Mod version '{version}' is not valid SemVer (expected e.g. '1.0.0' or '1.0.0-rc.1')."));
    }

    private static void ValidateModInfoDependencies(JObject obj, List<ValidationDiagnostic> diagnostics)
    {
        var depsProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase));
        if (depsProp?.Value is not JObject depsObj) return;

        foreach (var dep in depsObj.Properties())
        {
            var depVer = dep.Value?.ToString() ?? "";
            if (!string.IsNullOrEmpty(depVer) && depVer != "*" && !IsValidSemVer(depVer))
            {
                diagnostics.Add(new ValidationDiagnostic("MODINFO-SEMVER", ValidationSeverity.Warning, "modinfo.json", null,
                    $"Dependency '{dep.Name}' version '{depVer}' is not valid SemVer (use '', '*', or 'major.minor.patch')."));
            }
        }
    }

    private static bool? GetBoolProp(JObject obj, string propName)
    {
        var token = obj.Properties().FirstOrDefault(p => p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase))?.Value;
        return token?.Type == JTokenType.Boolean ? token.Value<bool>() : null;
    }

    private static void ValidateModInfoSideFlags(string side, bool? requiredOnClient, bool? requiredOnServer, List<ValidationDiagnostic> diagnostics)
    {
        if (string.Equals(side, "Server", StringComparison.OrdinalIgnoreCase) && requiredOnClient == true)
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-REQUIRED-SIDE", ValidationSeverity.Warning, "modinfo.json", null,
                "Contradictory side flags: 'side' is 'Server' but 'requiredOnClient' is true.",
                "Set 'requiredOnClient' to false for Server-only mods, or change 'side' to 'Universal'."));
        }
        else if (string.Equals(side, "Client", StringComparison.OrdinalIgnoreCase) && requiredOnServer == true)
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-REQUIRED-SIDE", ValidationSeverity.Warning, "modinfo.json", null,
                "Contradictory side flags: 'side' is 'Client' but 'requiredOnServer' is true.",
                "Set 'requiredOnServer' to false for Client-only mods, or change 'side' to 'Universal'."));
        }
    }

    private static void CheckEntityMultiplyDomains(string relPath, JToken token, List<ValidationDiagnostic> diagnostics) =>
        EntityMultiplyWalker.Walk(token, (obj, field) => CheckEntityCodeField(relPath, obj, field, diagnostics));

    private static void CheckEntityCodeField(string relPath, JObject multiplyObj, string fieldName, List<ValidationDiagnostic> diagnostics)
    {
        var prop = multiplyObj.Properties().FirstOrDefault(p => p.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        if (prop is null) return;

        var values = ExtractStringOrArrayValues(prop.Value);
        var line = (prop as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)prop).LineNumber : (int?)null;
        foreach (var val in values)
        {
            if (string.IsNullOrWhiteSpace(val) || val.Contains(':') || val.Contains('{')) continue;
            diagnostics.Add(new ValidationDiagnostic(
                "1.23-ENTITY-MULTIPLY-DOMAIN",
                ValidationSeverity.Warning,
                relPath,
                line,
                $"Entity multiply '{fieldName}' entry '{val}' omits an explicit '<domain>:' prefix. Vintage Story 1.23 defaults unprefixed codes to the entity's own domain instead of 'game:'.",
                $"Prefix explicitly with 'game:{val}' (or '<modid>:{val}')."));
        }
    }

    private static string[] ExtractStringOrArrayValues(JToken token) => token switch
    {
        JValue { Type: JTokenType.String } v => [v.Value<string>()!],
        JArray arr => arr.Where(x => x.Type == JTokenType.String).Select(x => x.Value<string>()!).ToArray(),
        _ => []
    };

    private static HashSet<string> CollectModDefinedTypes(IEnumerable<(string DisplayPath, string DiskPath, bool IsTemp)> dlls)
    {
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (displayPath, diskPath, _) in dlls)
        {
            var fileName = Path.GetFileName(displayPath);
            if (GameProvidedDlls.Contains(fileName) || !seenFiles.Add(fileName) || string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath))
            {
                continue;
            }

            try
            {
                CollectTypeNamesFromAssembly(diskPath, types);
            }
            catch
            {
                // Corrupt/unreadable DLLs are reported in Step 4 (DLL-INSPECT-ERROR).
            }
        }

        return types;
    }

    private static void CollectTypeNamesFromAssembly(string diskPath, HashSet<string> types)
    {
        using var fs = File.OpenRead(diskPath);
        using var peReader = new PEReader(fs);
        if (!peReader.HasMetadata) return;
        var reader = peReader.GetMetadataReader();
        foreach (var handle in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(handle);
            var shortName = reader.GetString(td.Name);
            if (string.IsNullOrEmpty(shortName) || shortName == "<Module>") continue;

            types.Add(shortName);
            var fullPlus = ResolveTypeDefFullName(reader, td, "+");
            types.Add(fullPlus);
            if (fullPlus.Contains('+'))
                types.Add(fullPlus.Replace('+', '.'));
        }
    }

    private static string ResolveTypeDefFullName(MetadataReader reader, TypeDefinition td, string nestedSep)
    {
        var name = reader.GetString(td.Name);
        if (td.IsNested)
        {
            var declaring = reader.GetTypeDefinition(td.GetDeclaringType());
            return ResolveTypeDefFullName(reader, declaring, nestedSep) + nestedSep + name;
        }

        var ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private void CheckDollarTypes(
        string relPath,
        JToken token,
        VsInstallProfile? profile,
        HashSet<string> modDefinedTypes,
        List<ValidationDiagnostic> diagnostics)
    {
        if (profile is null) return;

        if (token is JObject obj)
        {
            var typeProp = obj.Properties().FirstOrDefault(p => p.Name == "$type");
            if (typeProp is not null)
                ValidateDollarTypeProperty(relPath, typeProp, profile, modDefinedTypes, diagnostics);

            foreach (var prop in obj.Properties())
                CheckDollarTypes(relPath, prop.Value, profile, modDefinedTypes, diagnostics);
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
                CheckDollarTypes(relPath, item, profile, modDefinedTypes, diagnostics);
        }
    }

    private void ValidateDollarTypeProperty(
        string relPath,
        JProperty typeProp,
        VsInstallProfile profile,
        HashSet<string> modDefinedTypes,
        List<ValidationDiagnostic> diagnostics)
    {
        if (typeProp.Value is not JValue { Type: JTokenType.String } val) return;
        var rawType = val.Value<string>()?.Trim();
        if (string.IsNullOrEmpty(rawType)) return;

        var typeName = rawType.Contains(',') ? rawType[..rawType.IndexOf(',')].Trim() : rawType;
        if (modDefinedTypes.Contains(typeName) || _apiIndex.FindTypeLocation(profile, typeName) is not null) return;

        var search = _apiIndex.SearchApi(profile, query: typeName, limit: 3);
        var suggestion = search.Suggestions.Count > 0
            ? $"Did you mean: {string.Join(", ", search.Suggestions)}"
            : "Run vs_search_api to inspect valid 1.23 *Definition types.";
        var line = (typeProp as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)typeProp).LineNumber : (int?)null;
        diagnostics.Add(new ValidationDiagnostic(
            "1.23-INVALID-DOLLAR-TYPE", ValidationSeverity.Error, relPath, line,
            $"Polymorphic $type '{rawType}' was not found in VS {profile.VersionId} assemblies.", suggestion));
    }

    private void CheckMissingAssetReferences(
        string relPath,
        JToken root,
        string? modId,
        HashSet<string> modAssets,
        VsInstallProfile? profile,
        List<ValidationDiagnostic> diagnostics)
    {
        var vanillaLookupCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var assetDomain = ResolveAssetDomain(relPath, root, modId);
        VisitRefs(root);

        void VisitRefs(JToken token)
        {
            if (token is JObject obj)
            {
                foreach (var prop in obj.Properties())
                {
                    if (!TryHandleAssetRefProperty(prop))
                    {
                        VisitRefs(prop.Value);
                    }
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    VisitRefs(item);
                }
            }
        }

        bool TryHandleAssetRefProperty(JProperty prop)
        {
            var pName = prop.Name;
            if (pName.Equals("shape", StringComparison.OrdinalIgnoreCase) || pName.Equals("shapeInventory", StringComparison.OrdinalIgnoreCase))
            {
                CheckBaseRef(prop.Value, "shapes", ".json");
                return true;
            }
            if (pName.Equals("shapeByType", StringComparison.OrdinalIgnoreCase) || pName.Equals("shapeInventoryByType", StringComparison.OrdinalIgnoreCase))
            {
                CheckByTypeBaseRefs(prop.Value, "shapes", ".json");
                return true;
            }
            return TryHandleMediaRefProperty(prop);
        }

        bool TryHandleMediaRefProperty(JProperty prop)
        {
            var pName = prop.Name;
            if (pName.Equals("textures", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject texObj)
            {
                CheckTexturesObject(texObj);
                return true;
            }
            if (pName.Equals("texturesByType", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject texByTypeObj)
            {
                CheckNestedObjectBranches(texByTypeObj, CheckTexturesObject);
                return true;
            }
            if (pName.Equals("sounds", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject sndObj)
            {
                CheckSoundsObject(sndObj);
                return true;
            }
            if (pName.Equals("soundsByType", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject sndByTypeObj)
            {
                CheckNestedObjectBranches(sndByTypeObj, CheckSoundsObject);
                return true;
            }
            return false;
        }

        void CheckNestedObjectBranches(JObject byTypeObj, Action<JObject> handler)
        {
            foreach (var branch in byTypeObj.Properties())
                if (branch.Value is JObject branchObj) handler(branchObj);
        }

        void CheckByTypeBaseRefs(JToken value, string category, string ext)
        {
            if (value is not JObject byTypeObj) return;
            foreach (var branch in byTypeObj.Properties())
                CheckBaseRef(branch.Value, category, ext);
        }

        void CheckTexturesObject(JObject texObj)
        {
            foreach (var texProp in texObj.Properties())
                CheckBaseRef(texProp.Value, "textures", ".png");
        }

        void CheckSoundsObject(JObject sndObj)
        {
            foreach (var sndProp in sndObj.Properties())
            {
                if (sndProp.Value is JValue { Type: JTokenType.String } sv)
                {
                    VerifyAssetRef(sv.Value<string>()!, "sounds", ".ogg", sndProp);
                }
                else if (sndProp.Value is JObject nestedObj)
                {
                    var pathProp = nestedObj.Properties().FirstOrDefault(p => p.Name.Equals("path", StringComparison.OrdinalIgnoreCase));
                    if (pathProp?.Value is JValue { Type: JTokenType.String } pv)
                    {
                        VerifyAssetRef(pv.Value<string>()!, "sounds", ".ogg", pathProp);
                    }
                    else if (sndProp.Name.Equals("byTool", StringComparison.OrdinalIgnoreCase))
                    {
                        CheckSoundsObject(nestedObj);
                    }
                }
            }
        }

        void CheckBaseRef(JToken target, string category, string ext)
        {
            if (target is JObject o)
            {
                var baseProp = o.Properties().FirstOrDefault(p => p.Name.Equals("base", StringComparison.OrdinalIgnoreCase));
                if (baseProp?.Value is JValue { Type: JTokenType.String } v)
                {
                    VerifyAssetRef(v.Value<string>()!, category, ext, baseProp);
                }
            }
        }

        void VerifyAssetRef(string rawRef, string category, string ext, JProperty prop)
        {
            if (ShouldSkipAssetRef(rawRef)) return;

            var hasDomain = rawRef.Contains(':');
            var domain = hasDomain ? rawRef[..rawRef.IndexOf(':')].ToLowerInvariant() : assetDomain;
            var (normalizedRelNoExt, normalizedRel) = NormalizeAssetRefPath(rawRef, hasDomain, category, ext);
            var fullAsset = $"{domain}:{normalizedRel}";

            if (AssetExistsAnywhere(domain, normalizedRelNoExt, fullAsset, category, ext)) return;

            var suggestion = FindVanillaGameDomainSuggestion(hasDomain, domain, normalizedRel);
            var line = (prop as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)prop).LineNumber : (int?)null;
            diagnostics.Add(new ValidationDiagnostic("MISSING-ASSET-REF", ValidationSeverity.Warning, relPath, line,
                $"Asset reference '{rawRef}' ({fullAsset}) was not found in mod assets{(profile is not null ? $" or VS {profile.VersionId} vanilla assets" : "")}.",
                suggestion));
        }

        bool AssetExistsAnywhere(string domain, string normalizedRelNoExt, string fullAsset, string category, string ext)
        {
            if (modAssets.Contains(fullAsset)) return true;

            if (category == "sounds" && SoundPrefixExists(domain, normalizedRelNoExt, ext)) return true;

            if (profile is not null) return AssetExistsInVanilla(profile, fullAsset, vanillaLookupCache);

            return domain is "game" or "survival" or "creative";
        }

        bool SoundPrefixExists(string domain, string normalizedRelNoExt, string ext)
        {
            var prefix = $"{domain}:{normalizedRelNoExt}";
            if (modAssets.Any(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && a.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                return true;

            return profile is not null && _assetIndex.AssetExistsByPrefix(profile, domain, normalizedRelNoExt, ext, "vanilla");
        }

        string? FindVanillaGameDomainSuggestion(bool hasDomain, string domain, string normalizedRel)
        {
            if (hasDomain || domain.Equals("game", StringComparison.OrdinalIgnoreCase) || profile is null) return null;
            var gameAsset = $"game:{normalizedRel}";
            return AssetExistsInVanilla(profile, gameAsset, vanillaLookupCache)
                ? $"Found '{gameAsset}' in vanilla. Prefix with 'game:' if referencing the vanilla asset."
                : null;
        }
    }

    private static bool ShouldSkipAssetRef(string rawRef) =>
        string.IsNullOrWhiteSpace(rawRef) ||
        rawRef.Equals("inherit", StringComparison.OrdinalIgnoreCase) ||
        rawRef.Contains('{') ||
        rawRef.Contains('}') ||
        rawRef.Contains('*');

    private static (string NoExt, string Full) NormalizeAssetRefPath(string rawRef, bool hasDomain, string category, string ext)
    {
        var pathPart = (hasDomain ? rawRef[(rawRef.IndexOf(':') + 1)..] : rawRef).TrimStart('/').Replace('\\', '/');
        var noExt = pathPart.StartsWith(category + "/", StringComparison.OrdinalIgnoreCase) ? pathPart : $"{category}/{pathPart}";
        var full = noExt.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? noExt : noExt + ext;
        return (noExt, full);
    }

    private static string ResolveAssetDomain(string relPath, JToken root, string? modId)
    {
        if (root is JObject obj)
        {
            var code = obj.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(code) && code.Contains(':'))
            {
                return code[..code.IndexOf(':')].Trim().ToLowerInvariant();
            }
        }

        var parts = relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase))
        {
            return parts[1].ToLowerInvariant();
        }

        return string.IsNullOrWhiteSpace(modId) ? "game" : modId.Trim().ToLowerInvariant();
    }

    private bool AssetExistsInVanilla(VsInstallProfile profile, string fullAssetPath, Dictionary<string, bool> cache)
    {
        if (cache.TryGetValue(fullAssetPath, out var cached))
        {
            return cached;
        }

        var found = _assetIndex.AssetExists(profile, fullAssetPath, sourceModId: "vanilla");
        cache[fullAssetPath] = found;
        return found;
    }

    internal static void TryBuildCsproj(
        string csprojPath,
        string gamePath,
        string buildOutDir,
        string modRootDir,
        List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles,
        List<ValidationDiagnostic> diagnostics)
    {
        var relCsproj = Path.GetRelativePath(modRootDir, csprojPath).Replace('\\', '/');
        var safeOutDir = Path.TrimEndingDirectorySeparator(buildOutDir) + "/";
        var psi = new ProcessStartInfo(
            "dotnet",
            $"build \"{csprojPath}\" --nologo -c Release -o \"{safeOutDir}\" -p:VintageStoryPath=\"{gamePath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["VINTAGE_STORY"] = gamePath;

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            diagnostics.Add(new ValidationDiagnostic("CSHARP-BUILD-FAILED", ValidationSeverity.Error, relCsproj, null, "Failed to start 'dotnet build'."));
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            diagnostics.Add(new ValidationDiagnostic("CSHARP-BUILD-FAILED", ValidationSeverity.Error, relCsproj, null, "'dotnet build' timed out after 90s."));
            return;
        }

        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";

        if (proc.ExitCode != 0)
        {
            var combined = (stdout + "\n" + stderr).Trim();
            var snippet = combined.Length > 800 ? combined[..800] + "..." : combined;
            diagnostics.Add(new ValidationDiagnostic("CSHARP-BUILD-FAILED", ValidationSeverity.Error, relCsproj, null, $"dotnet build failed (exit {proc.ExitCode}): {snippet}"));
            return;
        }

        CollectBuiltDlls(buildOutDir, dllFiles);
    }

    private static void CollectBuiltDlls(string buildOutDir, List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles)
    {
        if (!Directory.Exists(buildOutDir)) return;
        foreach (var dll in Directory.EnumerateFiles(buildOutDir, "*.dll", SearchOption.TopDirectoryOnly))
            dllFiles.Add((Path.GetFileName(dll), dll, true));
    }

    private static Dictionary<string, int> BuildModWorldPropertyMap(List<(string RelPath, string Content)> jsonEntries)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relPath, content) in jsonEntries)
        {
            var norm = relPath.Replace('\\', '/');
            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 ||
                !parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase) ||
                !parts[2].Equals("worldproperties", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var domain = parts[1].ToLowerInvariant();
            var rel = string.Join('/', parts.Skip(2));
            try
            {
                if (RelaxedJsonParser.Parse(content) is JObject obj)
                {
                    var variantsProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("variants", StringComparison.OrdinalIgnoreCase));
                    if (variantsProp?.Value is JArray arr)
                    {
                        map[$"{domain}:{rel}"] = arr.Count;
                    }
                }
            }
            catch
            {
                // Syntax errors are reported by the main JSON validation pass
            }
        }
        return map;
    }

    private int ResolveWorldPropertyVariantCount(
        string propRef,
        string? assetDomain,
        string? modId,
        Dictionary<string, int> modWorldProps,
        VsInstallProfile? profile,
        Dictionary<string, int> cache)
    {
        var trimmed = propRef.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(trimmed)) return 0;

        var cacheKey = $"{assetDomain ?? modId ?? ""}|{trimmed}";
        if (cache.TryGetValue(cacheKey, out var cached)) return cached;

        var (explicitDomain, relPath) = NormalizeWorldPropertyRef(trimmed);
        var candidateDomains = GetWorldPropertyCandidateDomains(explicitDomain, assetDomain, modId);
        int count = LookupWorldPropertyCount(candidateDomains, relPath, modWorldProps, profile);
        cache[cacheKey] = count;
        return count;
    }

    private static (string? ExplicitDomain, string RelPath) NormalizeWorldPropertyRef(string trimmed)
    {
        var hasDomain = trimmed.Contains(':');
        var explicitDomain = hasDomain ? trimmed[..trimmed.IndexOf(':')].ToLowerInvariant() : null;
        var relPath = (hasDomain ? trimmed[(trimmed.IndexOf(':') + 1)..] : trimmed).TrimStart('/');
        if (!relPath.StartsWith("worldproperties/", StringComparison.OrdinalIgnoreCase))
            relPath = "worldproperties/" + relPath;
        if (!relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            relPath += ".json";
        return (explicitDomain, relPath);
    }

    private static string[] GetWorldPropertyCandidateDomains(string? explicitDomain, string? assetDomain, string? modId) =>
        explicitDomain is not null
            ? [explicitDomain]
            : new[] { assetDomain, modId, "game", "survival", "creative" }
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d!.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private int LookupWorldPropertyCount(
        string[] candidateDomains,
        string relPath,
        Dictionary<string, int> modWorldProps,
        VsInstallProfile? profile)
    {
        foreach (var dom in candidateDomains)
        {
            var assetKey = $"{dom}:{relPath}";
            if (modWorldProps.TryGetValue(assetKey, out var modCount)) return modCount;

            if (profile is null || !_assetIndex.AssetExists(profile, assetKey, sourceModId: null)) continue;

            var vanillaCount = TryReadWorldPropertyVariantCount(profile, assetKey);
            if (vanillaCount.HasValue) return vanillaCount.Value;
        }
        return 0;
    }

    internal int? TryReadWorldPropertyVariantCount(VsInstallProfile profile, string assetKey)
    {
        try
        {
            var asset = _assetIndex.ReadAsset(profile, assetKey, sourceModId: null, startLine: 1, endLine: int.MaxValue);
            if (RelaxedJsonParser.Parse(asset.Content) is JObject obj &&
                obj.Properties().FirstOrDefault(p => p.Name.Equals("variants", StringComparison.OrdinalIgnoreCase))?.Value is JArray arr)
            {
                return arr.Count;
            }
        }
        catch
        {
            // Skip unreadable worldproperty assets gracefully
        }
        return null;
    }

    private static string? ExtractAssetDomain(string relPath)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase)
            ? parts[1]
            : null;
    }

    private static bool IsAssetCategory(string relPath, string category)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 4 &&
               parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase) &&
               parts[2].Equals(category, StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckLangAssets(
        string? modId,
        List<(string RelPath, string Content)> jsonEntries,
        List<ValidationDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(modId)) return;

        var contentEntries = jsonEntries
            .Where(e => IsContentCategory(e.RelPath.Replace('\\', '/')))
            .ToList();
        if (contentEntries.Count == 0) return;

        var enLangPath = $"assets/{modId}/lang/en.json";
        var enEntry = jsonEntries.FirstOrDefault(e =>
            e.RelPath.Replace('\\', '/').Equals(enLangPath, StringComparison.OrdinalIgnoreCase));
        if (enEntry.Content is null)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "LANG-EN-MISSING",
                ValidationSeverity.Warning,
                enLangPath,
                null,
                $"Mod defines blocks/items/entities but has no English language file at '{enLangPath}'.",
                $"Add '{enLangPath}' with names for all new items, blocks, creative tabs, and meal ingredients."));
            return;
        }

        if (contentEntries.Any(e => HasCreativeTabKey(e.Content, modId)))
        {
            CheckTabNameKey(enLangPath, enEntry.Content, modId, diagnostics);
        }

        if (contentEntries.Any(e => e.Content.Contains("\"inPieProperties\"", StringComparison.OrdinalIgnoreCase) ||
                                    e.Content.Contains("inPieProperties:", StringComparison.OrdinalIgnoreCase)))
        {
            CheckPieLangKeys(jsonEntries, diagnostics);
        }
    }

    private static void CheckPieLangKeys(
        List<(string RelPath, string Content)> jsonEntries,
        List<ValidationDiagnostic> diagnostics)
    {
        const string gameLangPath = "assets/game/lang/en.json";
        var gameLangEntry = jsonEntries.FirstOrDefault(e =>
            e.RelPath.Replace('\\', '/').Equals(gameLangPath, StringComparison.OrdinalIgnoreCase));
        if (gameLangEntry.Content is not null)
        {
            try
            {
                if (RelaxedJsonParser.Parse(gameLangEntry.Content) is JObject langObj &&
                    langObj.Properties().Any(p => p.Name.StartsWith("pie-single-", StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }
            }
            catch { return; }
        }

        diagnostics.Add(new ValidationDiagnostic(
            "LANG-PIE-MISSING",
            ValidationSeverity.Warning,
            gameLangPath,
            null,
            "Mod defines 'inPieProperties' but has no 'pie-single-*' keys in 'assets/game/lang/en.json'.",
            "Add 'pie-single-<modid>:<item>-<state>' entries to 'assets/game/lang/en.json' (Vintage Story resolves pie filling names under the 'game' domain)."));
    }

    private static bool IsContentCategory(string normPath) =>
        IsAssetCategory(normPath, "blocktypes") ||
        IsAssetCategory(normPath, "itemtypes") ||
        IsAssetCategory(normPath, "entities");

    private static void CheckTabNameKey(
        string enLangPath,
        string enLangContent,
        string modId,
        List<ValidationDiagnostic> diagnostics)
    {
        try
        {
            if (RelaxedJsonParser.Parse(enLangContent) is not JObject langObj) return;
            var tabKey = $"tabname-{modId}";
            var gameTabKey = $"game:tabname-{modId}";
            if (langObj.Properties().Any(p =>
                    p.Name.Equals(tabKey, StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Equals(gameTabKey, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            diagnostics.Add(new ValidationDiagnostic(
                "LANG-TABNAME-MISSING",
                ValidationSeverity.Warning,
                enLangPath,
                null,
                $"Mod uses creative inventory tab '{modId}' but '{enLangPath}' is missing key '{tabKey}'.",
                $"Add \"{tabKey}\": \"<Display Name>\" to '{enLangPath}'."));
        }
        catch
        {
            // JSON syntax errors are reported by the main JSON validation pass
        }
    }

    private static bool HasCreativeTabKey(string content, string modId)
    {
        try
        {
            if (RelaxedJsonParser.Parse(content) is not JObject obj) return false;
            return HasCreativeInventoryTab(obj, modId) || HasCreativeInventoryStacksTab(obj, modId);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasCreativeInventoryTab(JObject obj, string modId) =>
        obj.Properties().FirstOrDefault(p => p.Name.Equals("creativeinventory", StringComparison.OrdinalIgnoreCase))?.Value is JObject invObj
        && invObj.Properties().Any(p => p.Name.Equals(modId, StringComparison.OrdinalIgnoreCase));

    private static bool HasCreativeInventoryStacksTab(JObject obj, string modId) =>
        obj.Properties().FirstOrDefault(p => p.Name.Equals("creativeinventorystacks", StringComparison.OrdinalIgnoreCase))?.Value is JArray invArr
        && invArr.OfType<JObject>().Any(entry =>
            entry.Properties().FirstOrDefault(p => p.Name.Equals("tabs", StringComparison.OrdinalIgnoreCase))?.Value is JArray tabs
            && tabs.Any(t => string.Equals(t.ToString(), modId, StringComparison.OrdinalIgnoreCase)));

    private static bool IsValidSemVer(string value) => SemVerRegex().IsMatch(value.Trim());

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();
}
