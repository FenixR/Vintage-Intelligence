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

namespace VSModToolkit.Core.Validation;

public sealed partial class ModValidatorService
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

    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly ApiIndexService _apiIndex;

    public ModValidatorService(
        InstallRegistryService registry,
        AssetIndexService assetIndex,
        ApiIndexService apiIndex)
    {
        _registry = registry;
        _assetIndex = assetIndex;
        _apiIndex = apiIndex;
    }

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
        string? modInfoContent = null;
        var tempFiles = new List<string>();
        var tempDirs = new List<string>();

        try
        {
            if (isZip)
            {
                LoadFromZip(fullPath, modAssets, jsonEntries, dllFiles, tempFiles, ref modInfoContent);
            }
            else
            {
                LoadFromDirectory(fullPath, modAssets, jsonEntries, dllFiles, ref modInfoContent);
            }

            // 1. Validate modinfo.json
            var (modId, modType, modSide, requiredOnClient, requiredOnServer) = ValidateModInfo(modInfoContent, diagnostics);

            // 2. Optional C# build when folder has .csproj (freshly built DLLs take precedence over stale disk DLLs)
            var builtDlls = new List<(string DisplayPath, string DiskPath, bool IsTemp)>();
            if (isDir && buildCode)
            {
                var csprojs = Directory.EnumerateFiles(fullPath, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
                if (csprojs.Count > 0)
                {
                    var gamePath = profile?.GamePath ?? Environment.GetEnvironmentVariable("VINTAGE_STORY");
                    if (!string.IsNullOrWhiteSpace(gamePath) && File.Exists(Path.Combine(gamePath, "VintagestoryAPI.dll")))
                    {
                        foreach (var csproj in csprojs)
                        {
                            var buildOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_build_" + Guid.NewGuid().ToString("N"));
                            tempDirs.Add(buildOut);
                            TryBuildCsproj(csproj, gamePath, buildOut, fullPath, builtDlls, diagnostics);
                        }
                    }
                }
            }

            // Collect custom C# types defined by the mod's own DLLs so CheckDollarTypes recognizes mod-defined *Definition types
            var modDefinedTypes = CollectModDefinedTypes(builtDlls.Concat(dllFiles));
            var worldPropCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var modWorldProps = BuildModWorldPropertyMap(jsonEntries);

            // 3. Validate JSON syntax & domain-specific rules
            foreach (var (relPath, content) in jsonEntries)
            {
                var syntax = RelaxedJsonParser.ValidateSyntax(content);
                if (!syntax.IsValid)
                {
                    diagnostics.Add(new ValidationDiagnostic(
                        "JSON-SYNTAX",
                        ValidationSeverity.Error,
                        relPath,
                        syntax.LineNumber,
                        $"Invalid relaxed JSON at line {syntax.LineNumber}, col {syntax.LinePosition}: {syntax.ErrorMessage}"));
                    continue;
                }

                JToken root;
                try
                {
                    root = RelaxedJsonParser.Parse(content);
                }
                catch
                {
                    continue;
                }

                var norm = relPath.Replace('\\', '/');
                if (IsAssetCategory(norm, "blocktypes") || IsAssetCategory(norm, "itemtypes") || IsAssetCategory(norm, "entities"))
                {
                    var assetDomain = ExtractAssetDomain(norm) ?? modId;
                    WildcardReachabilityAnalyzer.AnalyzeAsset(
                        norm,
                        root,
                        diagnostics,
                        propRef => ResolveWorldPropertyVariantCount(propRef, assetDomain, modId, modWorldProps, profile, worldPropCache));
                    CheckMissingAssetReferences(norm, root, modId, modAssets, profile, diagnostics);
                }

                if (IsAssetCategory(norm, "entities"))
                {
                    CheckEntityMultiplyDomains(norm, root, diagnostics);
                }

                if (IsAssetCategory(norm, "abilities") || IsAssetCategory(norm, "statetrees"))
                {
                    CheckDollarTypes(norm, root, profile, modDefinedTypes, diagnostics);
                }
            }

            // 4. Inspect DLLs (bundled game DLL warning + BR-05 1.23 CIL side-isolation)
            var scannedDllNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (displayPath, diskPath, _) in builtDlls.Concat(dllFiles))
            {
                var fileName = Path.GetFileName(displayPath);
                if (GameProvidedDlls.Contains(fileName))
                {
                    diagnostics.Add(new ValidationDiagnostic(
                        "PACKAGED-GAME-DLL",
                        ValidationSeverity.Warning,
                        displayPath,
                        null,
                        $"Game-provided assembly '{fileName}' should not be bundled inside the mod.",
                        "Set <Private>false</Private> on the <Reference> in your .csproj and remove the DLL from the mod package."));
                    continue;
                }

                if (!scannedDllNames.Add(fileName))
                {
                    continue;
                }

                try
                {
                    diagnostics.AddRange(CilSideIsolationScanner.ScanAssembly(diskPath, displayPath, modSide));
                    diagnostics.AddRange(NetworkContractScanner.ScanAssembly(diskPath, displayPath, modSide, requiredOnClient, requiredOnServer));
                }
                catch (Exception ex)
                {
                    diagnostics.Add(new ValidationDiagnostic(
                        "DLL-INSPECT-ERROR",
                        ValidationSeverity.Warning,
                        displayPath,
                        null,
                        $"Could not inspect assembly metadata: {ex.Message}"));
                }
            }

            return new ModValidationReport(
                fullPath,
                modId,
                modType,
                modSide,
                profile?.VersionId,
                jsonEntries.Count + dllFiles.Count + (modInfoContent is not null ? 1 : 0),
                diagnostics);
        }
        finally
        {
            foreach (var f in tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            foreach (var d in tempDirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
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

    private static void LoadFromDirectory(
        string rootDir,
        HashSet<string> modAssets,
        List<(string RelPath, string Content)> jsonEntries,
        List<(string DisplayPath, string DiskPath, bool IsTemp)> dllFiles,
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
            {
                var after = norm["assets/".Length..];
                var slash = after.IndexOf('/');
                if (slash > 0)
                {
                    var domain = after[..slash].ToLowerInvariant();
                    var rel = after[(slash + 1)..];
                    if (!string.IsNullOrEmpty(rel))
                    {
                        modAssets.Add($"{domain}:{rel}");
                    }
                }
            }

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
                if (GameProvidedDlls.Contains(Path.GetFileName(norm)))
                {
                    dllFiles.Add((norm, "", false));
                    continue;
                }

                var tmp = Path.Combine(Path.GetTempPath(), $"vsmod_dll_{Guid.NewGuid():N}_{Path.GetFileName(norm)}");
                entry.ExtractToFile(tmp, overwrite: true);
                tempFiles.Add(tmp);
                dllFiles.Add((norm, tmp, true));
            }
        }
    }

    private static (string? ModId, string? ModType, string Side, bool? RequiredOnClient, bool? RequiredOnServer) ValidateModInfo(
        string? modInfoContent,
        List<ValidationDiagnostic> diagnostics)
    {
        if (modInfoContent is null)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-MISSING",
                ValidationSeverity.Error,
                "modinfo.json",
                null,
                "Missing required 'modinfo.json' at mod root.",
                "Run vs_scaffold_mod or add a valid modinfo.json with type, modid, name, version, and side."));
            return (null, null, "Universal", null, null);
        }

        var syntax = RelaxedJsonParser.ValidateSyntax(modInfoContent);
        if (!syntax.IsValid)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "JSON-SYNTAX",
                ValidationSeverity.Error,
                "modinfo.json",
                syntax.LineNumber,
                $"Invalid JSON in modinfo.json at line {syntax.LineNumber}: {syntax.ErrorMessage}"));
            return (null, null, "Universal", null, null);
        }

        if (RelaxedJsonParser.Parse(modInfoContent) is not JObject obj)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-SCHEMA",
                ValidationSeverity.Error,
                "modinfo.json",
                1,
                "modinfo.json root must be a JSON object."));
            return (null, null, "Universal", null, null);
        }

        string? GetProp(string name) =>
            obj.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

        var modId = GetProp("modid");
        var name = GetProp("name");
        var type = GetProp("type");
        var side = GetProp("side") ?? "Universal";
        var version = GetProp("version");

        if (string.IsNullOrWhiteSpace(name))
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, "Required property 'name' is missing or empty."));
        }

        if (string.IsNullOrWhiteSpace(type) || !ValidModTypes.Contains(type))
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, $"Invalid or missing 'type': '{type ?? ""}'. Expected 'Theme', 'Content', or 'Code'."));
        }

        if (!ValidSides.Contains(side))
        {
            diagnostics.Add(new ValidationDiagnostic("MODINFO-SCHEMA", ValidationSeverity.Error, "modinfo.json", null, $"Invalid 'side': '{side}'. Expected 'Universal', 'Client', or 'Server'."));
            side = "Universal";
        }

        if (string.IsNullOrWhiteSpace(modId) || !ModScaffolderService.IsValidModId(modId))
        {
            var suggested = ModScaffolderService.SuggestValidModId(modId ?? name);
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-INVALID-ID",
                ValidationSeverity.Error,
                "modinfo.json",
                null,
                $"Invalid modid '{modId ?? ""}'. Must match ^[a-z][a-z0-9]*$ (lowercase ASCII letters/digits, starting with a letter).",
                $"Change modid to '{suggested}'."));
        }

        if (!string.IsNullOrEmpty(version) && !IsValidSemVer(version))
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-SEMVER",
                ValidationSeverity.Warning,
                "modinfo.json",
                null,
                $"Mod version '{version}' is not valid SemVer (expected e.g. '1.0.0' or '1.0.0-rc.1')."));
        }

        var depsProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase));
        if (depsProp?.Value is JObject depsObj)
        {
            foreach (var dep in depsObj.Properties())
            {
                var depVer = dep.Value?.ToString() ?? "";
                if (!string.IsNullOrEmpty(depVer) && depVer != "*" && !IsValidSemVer(depVer))
                {
                    diagnostics.Add(new ValidationDiagnostic(
                        "MODINFO-SEMVER",
                        ValidationSeverity.Warning,
                        "modinfo.json",
                        null,
                        $"Dependency '{dep.Name}' version '{depVer}' is not valid SemVer (use '', '*', or 'major.minor.patch')."));
                }
            }
        }

        bool? GetBoolProp(string propName)
        {
            var token = obj.Properties().FirstOrDefault(p => p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase))?.Value;
            return token?.Type == JTokenType.Boolean ? token.Value<bool>() : null;
        }

        var requiredOnClient = GetBoolProp("requiredOnClient");
        var requiredOnServer = GetBoolProp("requiredOnServer");

        if (string.Equals(side, "Server", StringComparison.OrdinalIgnoreCase) && requiredOnClient == true)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-REQUIRED-SIDE",
                ValidationSeverity.Warning,
                "modinfo.json",
                null,
                "Contradictory side flags: 'side' is 'Server' but 'requiredOnClient' is true.",
                "Set 'requiredOnClient' to false for Server-only mods, or change 'side' to 'Universal'."));
        }
        else if (string.Equals(side, "Client", StringComparison.OrdinalIgnoreCase) && requiredOnServer == true)
        {
            diagnostics.Add(new ValidationDiagnostic(
                "MODINFO-REQUIRED-SIDE",
                ValidationSeverity.Warning,
                "modinfo.json",
                null,
                "Contradictory side flags: 'side' is 'Client' but 'requiredOnServer' is true.",
                "Set 'requiredOnServer' to false for Client-only mods, or change 'side' to 'Universal'."));
        }

        return (modId, type, side, requiredOnClient, requiredOnServer);
    }

    private static void CheckEntityMultiplyDomains(string relPath, JToken token, List<ValidationDiagnostic> diagnostics)
    {
        if (token is JObject obj)
        {
            var code = obj.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            if (string.Equals(code, "multiply", StringComparison.OrdinalIgnoreCase))
            {
                CheckEntityCodeField(relPath, obj, "requiresNearbyEntityCodes", diagnostics);
                CheckEntityCodeField(relPath, obj, "spawnEntityCodes", diagnostics);
                CheckEntityCodeField(relPath, obj, "spawnEntityCode", diagnostics);
            }

            foreach (var prop in obj.Properties())
            {
                CheckEntityMultiplyDomains(relPath, prop.Value, diagnostics);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                CheckEntityMultiplyDomains(relPath, item, diagnostics);
            }
        }
    }

    private static void CheckEntityCodeField(string relPath, JObject multiplyObj, string fieldName, List<ValidationDiagnostic> diagnostics)
    {
        var prop = multiplyObj.Properties().FirstOrDefault(p => p.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        if (prop is null) return;

        var values = prop.Value switch
        {
            JValue { Type: JTokenType.String } v => [v.Value<string>()!],
            JArray arr => arr.Where(x => x.Type == JTokenType.String).Select(x => x.Value<string>()!).ToArray(),
            _ => Array.Empty<string>()
        };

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
                using var fs = File.OpenRead(diskPath);
                using var peReader = new PEReader(fs);
                if (!peReader.HasMetadata) continue;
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
                    {
                        types.Add(fullPlus.Replace('+', '.'));
                    }
                }
            }
            catch
            {
                // Corrupt/unreadable DLLs are reported in Step 4 (DLL-INSPECT-ERROR).
            }
        }

        return types;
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
            if (typeProp?.Value is JValue { Type: JTokenType.String } val)
            {
                var rawType = val.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(rawType))
                {
                    var typeName = rawType.Contains(',') ? rawType[..rawType.IndexOf(',')].Trim() : rawType;
                    if (!modDefinedTypes.Contains(typeName) && _apiIndex.FindTypeLocation(profile, typeName) is null)
                    {
                        var search = _apiIndex.SearchApi(profile, query: typeName, limit: 3);
                        var suggestion = search.Suggestions.Count > 0
                            ? $"Did you mean: {string.Join(", ", search.Suggestions)}"
                            : "Run vs_search_api to inspect valid 1.23 *Definition types.";
                        var line = (typeProp as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)typeProp).LineNumber : (int?)null;
                        diagnostics.Add(new ValidationDiagnostic(
                            "1.23-INVALID-DOLLAR-TYPE",
                            ValidationSeverity.Error,
                            relPath,
                            line,
                            $"Polymorphic $type '{rawType}' was not found in VS {profile.VersionId} assemblies.",
                            suggestion));
                    }
                }
            }

            foreach (var prop in obj.Properties())
            {
                CheckDollarTypes(relPath, prop.Value, profile, modDefinedTypes, diagnostics);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                CheckDollarTypes(relPath, item, profile, modDefinedTypes, diagnostics);
            }
        }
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
                    var pName = prop.Name;
                    if (pName.Equals("shape", StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("shapeInventory", StringComparison.OrdinalIgnoreCase))
                    {
                        CheckBaseRef(prop.Value, "shapes", ".json");
                    }
                    else if (pName.Equals("shapeByType", StringComparison.OrdinalIgnoreCase) ||
                             pName.Equals("shapeInventoryByType", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value is JObject byTypeObj)
                        {
                            foreach (var branch in byTypeObj.Properties())
                            {
                                CheckBaseRef(branch.Value, "shapes", ".json");
                            }
                        }
                    }
                    else if (pName.Equals("textures", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject texObj)
                    {
                        foreach (var texProp in texObj.Properties())
                        {
                            CheckBaseRef(texProp.Value, "textures", ".png");
                        }
                    }
                    else if (pName.Equals("texturesByType", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject texByTypeObj)
                    {
                        foreach (var branch in texByTypeObj.Properties())
                        {
                            if (branch.Value is JObject branchTexObj)
                            {
                                foreach (var texProp in branchTexObj.Properties())
                                {
                                    CheckBaseRef(texProp.Value, "textures", ".png");
                                }
                            }
                        }
                    }
                    else if (pName.Equals("sounds", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject sndObj)
                    {
                        CheckSoundsObject(sndObj);
                    }
                    else if (pName.Equals("soundsByType", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject sndByTypeObj)
                    {
                        foreach (var branch in sndByTypeObj.Properties())
                        {
                            if (branch.Value is JObject branchSndObj)
                            {
                                CheckSoundsObject(branchSndObj);
                            }
                        }
                    }
                    else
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
            if (string.IsNullOrWhiteSpace(rawRef) ||
                rawRef.Equals("inherit", StringComparison.OrdinalIgnoreCase) ||
                rawRef.Contains('{') ||
                rawRef.Contains('}') ||
                rawRef.Contains('*'))
            {
                return;
            }

            var hasDomain = rawRef.Contains(':');
            // VS JsonUtil.CreateSerializerForDomain(baseType.Code.Domain) defaults unprefixed refs to the asset's own domain
            var domain = hasDomain ? rawRef[..rawRef.IndexOf(':')].ToLowerInvariant() : assetDomain;
            var pathPart = (hasDomain ? rawRef[(rawRef.IndexOf(':') + 1)..] : rawRef).TrimStart('/').Replace('\\', '/');
            var normalizedRelNoExt = pathPart.StartsWith(category + "/", StringComparison.OrdinalIgnoreCase)
                ? pathPart
                : $"{category}/{pathPart}";
            var normalizedRel = normalizedRelNoExt.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                ? normalizedRelNoExt
                : normalizedRelNoExt + ext;

            var fullAsset = $"{domain}:{normalizedRel}";
            if (modAssets.Contains(fullAsset))
            {
                return;
            }

            // Numbered sound prefixes (e.g. 'walk/wood' -> 'sounds/walk/wood1.ogg')
            if (category == "sounds")
            {
                var prefix = $"{domain}:{normalizedRelNoExt}";
                if (modAssets.Any(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && a.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }
                if (profile is not null && _assetIndex.AssetExistsByPrefix(profile, domain, normalizedRelNoExt, ext, "vanilla"))
                {
                    return;
                }
            }

            if (profile is not null && AssetExistsInVanilla(profile, fullAsset, vanillaLookupCache))
            {
                return;
            }

            if (profile is null && domain is "game" or "survival" or "creative")
            {
                return;
            }

            string? suggestion = null;
            if (!hasDomain && !domain.Equals("game", StringComparison.OrdinalIgnoreCase) && profile is not null)
            {
                var gameAsset = $"game:{normalizedRel}";
                if (AssetExistsInVanilla(profile, gameAsset, vanillaLookupCache))
                {
                    suggestion = $"Found '{gameAsset}' in vanilla. Prefix with 'game:' if referencing the vanilla asset.";
                }
            }

            var line = (prop as IJsonLineInfo)?.HasLineInfo() == true ? ((IJsonLineInfo)prop).LineNumber : (int?)null;
            diagnostics.Add(new ValidationDiagnostic(
                "MISSING-ASSET-REF",
                ValidationSeverity.Warning,
                relPath,
                line,
                $"Asset reference '{rawRef}' ({fullAsset}) was not found in mod assets{(profile is not null ? $" or VS {profile.VersionId} vanilla assets" : "")}.",
                suggestion));
        }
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
        var psi = new ProcessStartInfo(
            "dotnet",
            $"build \"{csprojPath}\" --nologo -c Release -o \"{buildOutDir}\" -p:VintageStoryPath=\"{gamePath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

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

        if (Directory.Exists(buildOutDir))
        {
            foreach (var dll in Directory.EnumerateFiles(buildOutDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                dllFiles.Add((Path.GetFileName(dll), dll, true));
            }
        }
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

        var hasDomain = trimmed.Contains(':');
        var explicitDomain = hasDomain ? trimmed[..trimmed.IndexOf(':')].ToLowerInvariant() : null;
        var relPath = (hasDomain ? trimmed[(trimmed.IndexOf(':') + 1)..] : trimmed).TrimStart('/');
        if (!relPath.StartsWith("worldproperties/", StringComparison.OrdinalIgnoreCase))
        {
            relPath = "worldproperties/" + relPath;
        }
        if (!relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            relPath += ".json";
        }

        var candidateDomains = explicitDomain is not null
            ? new[] { explicitDomain }
            : new[] { assetDomain, modId, "game", "survival", "creative" }
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d!.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        int count = 0;
        foreach (var dom in candidateDomains)
        {
            var assetKey = $"{dom}:{relPath}";
            if (modWorldProps.TryGetValue(assetKey, out var modCount))
            {
                count = modCount;
                break;
            }

            if (profile is not null && _assetIndex.AssetExists(profile, assetKey, sourceModId: null))
            {
                try
                {
                    var asset = _assetIndex.ReadAsset(profile, assetKey, sourceModId: null, startLine: 1, endLine: int.MaxValue);
                    if (RelaxedJsonParser.Parse(asset.Content) is JObject obj)
                    {
                        var variantsProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("variants", StringComparison.OrdinalIgnoreCase));
                        if (variantsProp?.Value is JArray arr)
                        {
                            count = arr.Count;
                            break;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable worldproperty assets gracefully
                }
            }
        }

        cache[cacheKey] = count;
        return count;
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

    private static bool IsValidSemVer(string value) => SemVerRegex().IsMatch(value.Trim());

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();
}
