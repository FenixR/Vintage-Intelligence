using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Validation;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Porting;

public sealed record ModPortingAuditResult(
    string? ModId,
    string ModSide,
    IReadOnlyList<PortingFinding> Findings);

public sealed partial class ModPortingAuditor(AssetIndexService _assetIndex)
{
    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules"
    };

    private static readonly HashSet<string> VsCoreAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "VintagestoryAPI",
        "VintagestoryLib",
        "VSEssentials",
        "VSSurvivalMod",
        "VSCreativeMod",
        "0Harmony",
        "protobuf-net"
    };

    private static readonly HashSet<string> GameProvidedDlls = new(StringComparer.OrdinalIgnoreCase)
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

    private static readonly HashSet<string> LegacyProtectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "protectionTier",
        "relativeProtection",
        "flatDamageReduction",
        "perTierRelativeProtectionLoss",
        "perTierFlatDamageReductionLoss"
    };

    public ModPortingAuditResult AuditMod(
        string modPath,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        BinaryApiSnapshot? toSnapshot,
        bool buildCode = false,
        string? targetVersionHint = null)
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

        var findings = new List<PortingFinding>();
        var emittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFinding(string ruleId, PortingSeverity severity, string filePath, int? line, string message, string? suggestion = null)
        {
            var key = $"{ruleId}|{filePath}|{line}|{message}";
            if (!emittedKeys.Add(key)) return;
            findings.Add(new PortingFinding(ruleId, severity, filePath, line, message, suggestion));
        }

        var jsonEntries = new List<(string RelPath, string Content)>();
        var csEntries = new List<(string RelPath, string Content)>();
        var csprojEntries = new List<(string RelPath, string DiskPath, string Content)>();
        var dllFiles = new List<(string DisplayPath, string DiskPath)>();
        string? modInfoContent = null;
        var tempFiles = new List<string>();
        var tempDirs = new List<string>();

        try
        {
            if (isZip)
                LoadFromZip(fullPath, jsonEntries, csEntries, csprojEntries, dllFiles, tempFiles, ref modInfoContent);
            else
                LoadFromDirectory(fullPath, jsonEntries, csEntries, csprojEntries, dllFiles, ref modInfoContent);

            var (modId, modSide) = ReadModInfo(modInfoContent);
            var isTarget123 = IsTarget123OrNewer(toProfile, targetVersionHint);

            RunStaticModChecks(csprojEntries, jsonEntries, fromProfile, toProfile, targetVersionHint, isTarget123, AddFinding);
            var builtDlls = BuildModProjectsIfRequested(isDir, buildCode, csprojEntries, toProfile, tempDirs, AddFinding);
            AuditCompiledAndSourceFiles(builtDlls, dllFiles, csEntries, modSide, isTarget123, toSnapshot, AddFinding);

            return new ModPortingAuditResult(
                modId,
                modSide,
                findings
                    .OrderByDescending(f => f.Severity)
                    .ThenBy(f => f.RuleId, StringComparer.Ordinal)
                    .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Line ?? int.MaxValue)
                    .ToList());
        }
        finally
        {
            foreach (var f in tempFiles) FileSystemHelpers.TryDeleteFile(f);
            foreach (var d in tempDirs) FileSystemHelpers.TryDeleteDirectory(d);
        }
    }

    private void RunStaticModChecks(
        List<(string RelPath, string DiskPath, string Content)> csprojEntries,
        List<(string RelPath, string Content)> jsonEntries,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        string? targetVersionHint,
        bool isTarget123,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (TargetRequiresNet10(toProfile, targetVersionHint))
        {
            foreach (var (relPath, _, content) in csprojEntries)
                AuditCsproj(relPath, content, addFinding);
        }

        var patchedVanillaTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relPath, content) in jsonEntries)
            AuditJsonFile(relPath, content, fromProfile, toProfile, isTarget123, patchedVanillaTargets, addFinding);
    }

    internal static List<(string DisplayPath, string DiskPath)> BuildModProjectsIfRequested(
        bool isDir,
        bool buildCode,
        List<(string RelPath, string DiskPath, string Content)> csprojEntries,
        VsInstallProfile? toProfile,
        List<string> tempDirs,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var builtDlls = new List<(string DisplayPath, string DiskPath)>();
        if (!isDir || !buildCode || csprojEntries.Count == 0 || toProfile is null) return builtDlls;

        foreach (var (relPath, diskPath, _) in csprojEntries)
        {
            if (string.IsNullOrEmpty(diskPath)) continue;
            var buildOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_portbuild_" + Guid.NewGuid().ToString("N"));
            tempDirs.Add(buildOut);
            TryBuildCsproj(relPath, diskPath, toProfile.GamePath, buildOut, builtDlls, addFinding);
        }
        return builtDlls;
    }

    private static void AuditCompiledAndSourceFiles(
        List<(string DisplayPath, string DiskPath)> builtDlls,
        List<(string DisplayPath, string DiskPath)> dllFiles,
        List<(string RelPath, string Content)> csEntries,
        string modSide,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var scannedDllNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (displayPath, diskPath) in builtDlls.Concat(dllFiles))
        {
            var fileName = Path.GetFileName(displayPath);
            if (GameProvidedDlls.Contains(fileName) || !scannedDllNames.Add(fileName)) continue;
            AuditDll(displayPath, diskPath, modSide, isTarget123, toSnapshot, addFinding);
        }

        if (!isTarget123) return;
        foreach (var (relPath, content) in csEntries)
            AuditCSharpSource(relPath, content, modSide, addFinding);
    }

    internal static (string? ModId, string Side) ReadModInfo(string? modInfoContent)
    {
        if (string.IsNullOrWhiteSpace(modInfoContent))
        {
            return (null, "Universal");
        }

        try
        {
            if (RelaxedJsonParser.Parse(modInfoContent) is not JObject obj)
            {
                return (null, "Universal");
            }
            var modId = obj.Properties().FirstOrDefault(p => p.Name.Equals("modid", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            var side = obj.Properties().FirstOrDefault(p => p.Name.Equals("side", StringComparison.OrdinalIgnoreCase))?.Value?.ToString() ?? "Universal";
            return (string.IsNullOrWhiteSpace(modId) ? null : modId.Trim(), string.IsNullOrWhiteSpace(side) ? "Universal" : side.Trim());
        }
        catch
        {
            return (null, "Universal");
        }
    }

    private static void AuditCsproj(string relPath, string content, Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var match = TargetFrameworkRegex().Match(content);
        if (!match.Success) return;

        var tfmRaw = match.Groups[1].Value.Trim();
        var tfms = tfmRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hasNet10OrHigher = tfms.Any(IsNet10OrHigher);
        if (!hasNet10OrHigher)
        {
            var line = CountLineNumber(content, match.Index);
            addFinding(
                "PORT-123-TFM-NET10",
                PortingSeverity.Error,
                relPath,
                line,
                $"Project targets '{tfmRaw}', but Vintage Story 1.22.8 / 1.23.0 require '.NET 10.0' (`net10.0`).",
                "Update `<TargetFramework>net10.0</TargetFramework>` and rebuild against the target install.");
        }
    }

    private static bool IsNet10OrHigher(string tfm)
    {
        var m = NetVersionRegex().Match(tfm);
        return m.Success && int.TryParse(m.Groups[1].Value, out var major) && major >= 10;
    }

    internal static bool IsTarget123OrNewer(VsInstallProfile? toProfile, string? targetVersionHint)
    {
        var raw = toProfile?.VersionId ?? targetVersionHint;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var m = MajorMinorRegex().Match(raw);
        if (!m.Success) return true;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        return major > 1 || (major == 1 && minor >= 23);
    }

    internal static bool TargetRequiresNet10(VsInstallProfile? toProfile, string? targetVersionHint)
    {
        if (toProfile is not null && !string.IsNullOrWhiteSpace(toProfile.Tfm) && toProfile.Tfm.StartsWith("net", StringComparison.OrdinalIgnoreCase))
        {
            return IsNet10OrHigher(toProfile.Tfm);
        }

        var raw = toProfile?.VersionId ?? targetVersionHint;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var m = MajorMinorRegex().Match(raw);
        if (!m.Success) return true;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        return major > 1 || (major == 1 && minor >= 22);
    }

    private void AuditJsonFile(
        string relPath,
        string content,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        bool isTarget123,
        HashSet<string> checkedVanillaTargets,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        JToken root;
        try
        {
            root = RelaxedJsonParser.Parse(content);
        }
        catch
        {
            return;
        }

        var norm = relPath.Replace('\\', '/');

        if (isTarget123)
        {
            if (IsAssetCategory(norm, "itemtypes"))
            {
                AuditItemWearableJson(norm, root, addFinding);
            }

            if (IsAssetCategory(norm, "entities"))
            {
                AuditEntityMultiplyJson(norm, root, addFinding);
            }

            if (IsAssetCategory(norm, "shapes"))
            {
                AuditShapeShadeFalse(norm, root, addFinding);
            }
        }

        if (IsPatchFile(norm))
        {
            AuditJsonPatches(norm, root, fromProfile, toProfile, isTarget123, checkedVanillaTargets, addFinding);
        }
    }

    private static void AuditItemWearableJson(
        string relPath,
        JToken root,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (root is not JObject obj) return;

        var classProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("class", StringComparison.OrdinalIgnoreCase));
        if (classProp?.Value is JValue { Type: JTokenType.String } cv &&
            string.Equals(cv.Value<string>(), "ItemWearable", StringComparison.OrdinalIgnoreCase))
        {
            addFinding(
                "PORT-123-ARMOR-OVERHAUL",
                PortingSeverity.Warning,
                relPath,
                GetLineNumber(classProp),
                "`class: \"ItemWearable\"` is `[Obsolete]` in Vintage Story 1.23 (vanilla armor moved to `Wearable` + `ArmorBitStats` behaviors).",
                "Migrate to `behaviors: [{ \"name\": \"Wearable\" }, { \"name\": \"ArmorBitStats\", \"properties\": { ... } }]`.");
        }

        var attrsProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase));
        if (attrsProp?.Value is JObject attrsObj)
        {
            var protProp = attrsObj.Properties().FirstOrDefault(p =>
                p.Name.Equals("protectionModifiers", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("protectionModifiersByType", StringComparison.OrdinalIgnoreCase));
            if (protProp?.Value is JObject protObj &&
                (protProp.Name.Equals("protectionModifiersByType", StringComparison.OrdinalIgnoreCase) ||
                 protObj.Properties().Any(p => LegacyProtectionKeys.Contains(p.Name))))
            {
                addFinding(
                    "PORT-123-ARMOR-OVERHAUL",
                    PortingSeverity.Warning,
                    relPath,
                    GetLineNumber(protProp),
                    "Legacy `attributes.protectionModifiers` armor schema detected; 1.23 overhauled armor protection to directional damage-type tiers in `ArmorBitStats`.",
                    "Move protection tiers into `ArmorBitStats` behavior properties (`BluntAttack`, `SlashingAttack`, `Tearing`, `PiercingAttack`).");
            }
        }
    }

    private static void AuditEntityMultiplyJson(
        string relPath,
        JToken token,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding) =>
        EntityMultiplyWalker.Walk(token, (obj, field) => CheckMultiplyCodeField(relPath, obj, field, addFinding));

    private static void CheckMultiplyCodeField(
        string relPath,
        JObject multiplyObj,
        string fieldName,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var prop = multiplyObj.Properties().FirstOrDefault(p => p.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        if (prop is null) return;

        var values = prop.Value switch
        {
            JValue { Type: JTokenType.String } v => [v.Value<string>()!],
            JArray arr => arr.Where(x => x.Type == JTokenType.String).Select(x => x.Value<string>()!).ToArray(),
            _ => Array.Empty<string>()
        };

        var line = GetLineNumber(prop);
        foreach (var val in values)
        {
            if (string.IsNullOrWhiteSpace(val) || val.Contains(':') || val.Contains('{')) continue;
            addFinding(
                "PORT-123-ENTITY-MULTIPLY-DOMAIN",
                PortingSeverity.Warning,
                relPath,
                line,
                $"Entity multiply `{fieldName}` entry `{val}` omits `<domain>:`. VS 1.23 defaults unprefixed codes to the entity's own domain instead of `game:`.",
                $"Prefix explicitly with `game:{val}` (or `<modid>:{val}`).");
        }
    }

    private static void AuditShapeShadeFalse(
        string relPath,
        JToken token,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (token is JObject obj)
        {
            var shadeProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("shade", StringComparison.OrdinalIgnoreCase));
            if (shadeProp?.Value is JValue { Type: JTokenType.Boolean } bv && bv.Value<bool>() == false)
            {
                addFinding(
                    "PORT-123-SHAPE-SHADE-FALSE",
                    PortingSeverity.Warning,
                    relPath,
                    GetLineNumber(shadeProp),
                    "`\"shade\": false` renders truly unshaded in Vintage Story 1.23 (fixed from legacy directional shading).",
                    "Verify in-game brightness under 1.23 and remove `\"shade\": false` or adjust textures if overly bright.");
            }

            foreach (var p in obj.Properties())
            {
                AuditShapeShadeFalse(relPath, p.Value, addFinding);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                AuditShapeShadeFalse(relPath, item, addFinding);
            }
        }
    }

    private void AuditJsonPatches(
        string relPath,
        JToken root,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        bool isTarget123,
        HashSet<string> checkedVanillaTargets,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var patches = root is JArray arr ? arr.OfType<JObject>() : root is JObject single ? [single] : Enumerable.Empty<JObject>();
        foreach (var patch in patches)
            AuditSingleJsonPatch(relPath, patch, fromProfile, toProfile, isTarget123, checkedVanillaTargets, addFinding);
    }

    private void AuditSingleJsonPatch(
        string relPath,
        JObject patch,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        bool isTarget123,
        HashSet<string> checkedVanillaTargets,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var fileProp = patch.Properties().FirstOrDefault(p => p.Name.Equals("file", StringComparison.OrdinalIgnoreCase));
        var rawFile = fileProp?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(rawFile)) return;

        var line = GetLineNumber(fileProp);
        var normalizedTarget = NormalizePatchTarget(rawFile);

        if (isTarget123)
            AuditJsonPatch123Rules(relPath, patch, normalizedTarget, line, addFinding);

        if (toProfile is not null && !normalizedTarget.Contains('*'))
            AuditJsonPatchTargetAgainstInstalls(relPath, normalizedTarget, line, fromProfile, toProfile, checkedVanillaTargets, addFinding);
    }

    private static void AuditJsonPatch123Rules(
        string relPath,
        JObject patch,
        string normalizedTarget,
        int? line,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (normalizedTarget.Contains("itemtypes/wearable/", StringComparison.OrdinalIgnoreCase) ||
            normalizedTarget.Contains("recipes/grid/armor", StringComparison.OrdinalIgnoreCase))
        {
            addFinding(
                "PORT-123-ARMOR-OVERHAUL", PortingSeverity.Warning, relPath, line,
                $"Patch targets `{normalizedTarget}`, which was overhauled in 1.23 (`ItemWearable` -> `Wearable`/`ArmorBitStats` behaviors and modular `armorparts-*` recipes).",
                "Simulate this patch with `vs_simulate_patches` against the 1.23 install to verify JSON Pointer paths.");
        }

        if (normalizedTarget.Contains("shapes/", StringComparison.OrdinalIgnoreCase))
            AuditShapePatchShadeFalse(relPath, patch, normalizedTarget, line, addFinding);

        if (normalizedTarget.Contains("entities/", StringComparison.OrdinalIgnoreCase))
        {
            var valTok = patch.Properties().FirstOrDefault(p => p.Name.Equals("value", StringComparison.OrdinalIgnoreCase))?.Value;
            if (valTok is not null)
                AuditEntityMultiplyJson(relPath, valTok, addFinding);
        }
    }

    private static void AuditShapePatchShadeFalse(
        string relPath,
        JObject patch,
        string normalizedTarget,
        int? line,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var pathVal = patch.Properties().FirstOrDefault(p => p.Name.Equals("path", StringComparison.OrdinalIgnoreCase))?.Value?.ToString() ?? "";
        var valTok = patch.Properties().FirstOrDefault(p => p.Name.Equals("value", StringComparison.OrdinalIgnoreCase))?.Value;
        if (pathVal.EndsWith("/shade", StringComparison.OrdinalIgnoreCase) && valTok is JValue { Type: JTokenType.Boolean } b && !b.Value<bool>())
        {
            addFinding(
                "PORT-123-SHAPE-SHADE-FALSE", PortingSeverity.Warning, relPath, line,
                $"Shape patch sets `shade: false` on `{normalizedTarget}` (renders truly unshaded in 1.23).",
                "Verify visual appearance in 1.23.");
        }
        else if (valTok is not null)
        {
            AuditShapeShadeFalse(relPath, valTok, addFinding);
        }
    }

    private void AuditJsonPatchTargetAgainstInstalls(
        string relPath,
        string normalizedTarget,
        int? line,
        VsInstallProfile? fromProfile,
        VsInstallProfile toProfile,
        HashSet<string> checkedVanillaTargets,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var colon = normalizedTarget.IndexOf(':');
        var domain = colon > 0 ? normalizedTarget[..colon] : "game";
        if (domain is not ("game" or "survival" or "creative")) return;
        if (!checkedVanillaTargets.Add($"{relPath}|{normalizedTarget}")) return;

        if (!_assetIndex.AssetExists(toProfile, normalizedTarget, sourceModId: "vanilla"))
        {
            addFinding(
                "PORT-PATCH-TARGET-REMOVED", PortingSeverity.Warning, relPath, line,
                $"Patched vanilla asset `{normalizedTarget}` does not exist in VS {toProfile.VersionId}.",
                "Use `vs_search_assets` on the target install to find the renamed or replaced asset path.");
            return;
        }

        if (fromProfile is null || !_assetIndex.AssetExists(fromProfile, normalizedTarget, sourceModId: "vanilla")) return;
        try
        {
            var fromAsset = _assetIndex.ReadAsset(fromProfile, normalizedTarget, sourceModId: "vanilla", startLine: 1, endLine: int.MaxValue);
            var toAsset = _assetIndex.ReadAsset(toProfile, normalizedTarget, sourceModId: "vanilla", startLine: 1, endLine: int.MaxValue);
            var schemaSummary = VersionDiffService.SummarizeJsonSchemaDiff(fromAsset.Content, toAsset.Content);
            if (!string.IsNullOrWhiteSpace(schemaSummary))
            {
                addFinding(
                    "PORT-PATCH-TARGET-CHANGED", PortingSeverity.Warning, relPath, line,
                    $"Patched vanilla asset `{normalizedTarget}` changed schema between {fromProfile.VersionId} and {toProfile.VersionId}: {schemaSummary}.",
                    "Run `vs_simulate_patches` against the target install to confirm patch pointers still resolve.");
            }
        }
        catch
        {
            // Skip unreadable asset diffs gracefully
        }
    }

    private static void AuditDll(
        string displayPath,
        string diskPath,
        string modSide,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (isTarget123)
            RunSideIsolationScan(diskPath, displayPath, modSide, addFinding);

        try
        {
            using var fs = File.OpenRead(diskPath);
            using var pe = new PEReader(fs, PEStreamOptions.PrefetchEntireImage);
            if (!pe.HasMetadata) return;

            var mr = pe.GetMetadataReader();
            var asmRefNames = mr.AssemblyReferences.ToDictionary(
                arh => arh,
                arh => mr.GetString(mr.GetAssemblyReference(arh).Name));

            AuditDllTypeDefinitions(pe, mr, displayPath, isTarget123, toSnapshot, addFinding);
            var missingTypes = AuditDllTypeReferences(mr, asmRefNames, displayPath, isTarget123, toSnapshot, addFinding);
            AuditDllMemberReferences(mr, asmRefNames, missingTypes, displayPath, isTarget123, toSnapshot, addFinding);
        }
        catch
        {
            // Skip unreadable DLLs gracefully
        }
    }

    private static void RunSideIsolationScan(
        string diskPath,
        string displayPath,
        string modSide,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        try
        {
            foreach (var diag in CilSideIsolationScanner.ScanAssembly(diskPath, displayPath, modSide))
                addFinding("PORT-123-SIDE-ISOLATION", PortingSeverity.Error, displayPath, null, diag.Message, diag.Suggestion);
        }
        catch
        {
            // Continue metadata inspection even if IL scan fails on an unusual assembly
        }
    }

    private static void AuditDllTypeDefinitions(
        PEReader pe,
        MetadataReader mr,
        string displayPath,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        foreach (var tdh in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(tdh);
            var typeName = BinaryApiSnapshotBuilder.GetTypeFullName(mr, td);
            if (typeName == "<Module>" || typeName.StartsWith('<')) continue;

            CheckLegacyItemWearable(mr, td, typeName, displayPath, isTarget123, addFinding);
            var externalBase = toSnapshot is not null ? ResolveNearestExternalBaseInSnapshot(mr, tdh, toSnapshot) : null;
            foreach (var mdh in td.GetMethods())
                AuditDllMethodDef(pe, mr, mr.GetMethodDefinition(mdh), displayPath, typeName, isTarget123, toSnapshot, externalBase, addFinding);
        }
    }

    private static void CheckLegacyItemWearable(
        MetadataReader mr,
        TypeDefinition td,
        string typeName,
        string displayPath,
        bool isTarget123,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (!isTarget123) return;
        var baseName = BinaryApiSnapshotBuilder.ResolveHandleTypeName(mr, td.BaseType);
        if (!baseName.Equals("Vintagestory.GameContent.ItemWearable", StringComparison.Ordinal)) return;
        addFinding(
            "PORT-123-ARMOR-OVERHAUL", PortingSeverity.Warning, displayPath, null,
            $"Type `{typeName}` subclasses obsolete `Vintagestory.GameContent.ItemWearable`.",
            "Migrate to `CollectibleBehaviorWearable` / `IWearableStatsSupplier`.");
    }

    private static void AuditDllMethodDef(
        PEReader pe,
        MetadataReader mr,
        MethodDefinition md,
        string displayPath,
        string typeName,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        string? externalBase,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var mName = mr.GetString(md.Name);
        if (isTarget123 && mName == "FromBytes")
            CheckFromBytesBinaryReader(md, displayPath, $"Method `{typeName}.FromBytes(System.IO.BinaryReader, ...)` uses the 1.23 `[Obsolete(..., true)]` overload (`CS0619`).", "Migrate signature to `FromBytes(ref BinarySpanReader reader, ...)`.", addFinding);

        if (isTarget123 && mName == "AssetsFinalize" && md.RelativeVirtualAddress != 0)
            ScanAssetsFinalizeForTagRegistry(pe, mr, md, displayPath, typeName, addFinding);

        if (externalBase is not null && IsUserVirtualOverride(md, mName))
            AuditVirtualOverride(md, displayPath, typeName, mName, toSnapshot!, externalBase, addFinding);
    }

    private static bool IsUserVirtualOverride(MethodDefinition md, string mName) =>
        (md.Attributes & MethodAttributes.Virtual) != 0 &&
        (md.Attributes & MethodAttributes.NewSlot) == 0 &&
        mName is not ("ToString" or "Equals" or "GetHashCode" or "Finalize" or ".ctor");

    internal static void CheckFromBytesBinaryReader(
        MethodDefinition md,
        string displayPath,
        string message,
        string suggestion,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        try
        {
            var sig = md.DecodeSignature(BinaryApiSnapshotBuilder.SignatureProvider, genericContext: null);
            if (sig.ParameterTypes.Length > 0 && sig.ParameterTypes[0] == "System.IO.BinaryReader")
                addFinding("PORT-123-FROMBYTES-SPANREADER", PortingSeverity.Error, displayPath, null, message, suggestion);
        }
        catch { }
    }

    private static void AuditVirtualOverride(
        MethodDefinition md,
        string displayPath,
        string typeName,
        string mName,
        BinaryApiSnapshot toSnapshot,
        string externalBase,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        try
        {
            var ovSig = md.DecodeSignature(BinaryApiSnapshotBuilder.SignatureProvider, genericContext: null);
            var ovParams = ovSig.ParameterTypes.ToArray();
            var baseMethod = ResolveMethodInHierarchy(toSnapshot, externalBase, mName, ovSig.GenericParameterCount, ovParams, ovSig.ReturnType);
            if (baseMethod is null)
            {
                addFinding(
                    "PORT-API-MISSING-MEMBER", PortingSeverity.Error, displayPath, null,
                    $"Override `{typeName}.{mName}({string.Join(", ", ovParams)})` has no matching base method on `{externalBase}` in VS {toSnapshot.VersionId}.",
                    $"Inspect `{externalBase}` with `vs_decompile_type` on VS {toSnapshot.VersionId} for updated virtual signatures.");
            }
            else if (!baseMethod.IsVirtual)
            {
                addFinding(
                    "PORT-API-MISSING-MEMBER", PortingSeverity.Error, displayPath, null,
                    $"Override `{typeName}.{mName}({string.Join(", ", ovParams)})` targets non-virtual method on `{externalBase}` in VS {toSnapshot.VersionId}.",
                    $"Remove the override or check `{externalBase}` in VS {toSnapshot.VersionId}.");
            }
            else if (baseMethod.Obsolete is not null)
            {
                AddObsoleteFinding(displayPath, $"Override `{typeName}.{mName}` targets `[Obsolete]` base method `{externalBase}.{baseMethod.Signature}` in VS {toSnapshot.VersionId}", baseMethod.Obsolete, addFinding);
            }
        }
        catch { }
    }

    private static HashSet<string> AuditDllTypeReferences(
        MetadataReader mr,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames,
        string displayPath,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var missingTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trh in mr.TypeReferences)
        {
            var tr = mr.GetTypeReference(trh);
            var targetAsm = ResolveRootAssemblyName(mr, tr.ResolutionScope, asmRefNames);
            if (targetAsm is null || !VsCoreAssemblyNames.Contains(targetAsm)) continue;

            var uninstName = BinaryApiSnapshotBuilder.StripGenericArguments(BinaryApiSnapshotBuilder.GetTypeRefFullName(mr, tr));
            if (isTarget123 && uninstName.Equals("Vintagestory.GameContent.ItemWearable", StringComparison.Ordinal))
            {
                addFinding(
                    "PORT-123-ARMOR-OVERHAUL", PortingSeverity.Warning, displayPath, null,
                    "Assembly references obsolete `Vintagestory.GameContent.ItemWearable`.",
                    "Migrate to `CollectibleBehaviorWearable` / `IWearableStatsSupplier`.");
            }

            if (toSnapshot is not null)
                AuditTypeRefAgainstSnapshot(targetAsm, uninstName, displayPath, toSnapshot, missingTypes, addFinding);
        }
        return missingTypes;
    }

    private static void AuditTypeRefAgainstSnapshot(
        string targetAsm,
        string uninstName,
        string displayPath,
        BinaryApiSnapshot toSnapshot,
        HashSet<string> missingTypes,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        if (!toSnapshot.TypesByFullName.TryGetValue(uninstName, out var targetType))
        {
            if (toSnapshot.HasTypeForwarder(targetAsm, uninstName)) return;
            missingTypes.Add(uninstName);
            addFinding(
                "PORT-API-MISSING-TYPE", PortingSeverity.Error, displayPath, null,
                $"Referenced type `{uninstName}` ({targetAsm}) was not found in VS {toSnapshot.VersionId}.",
                "Use `vs_search_api` on the target install to locate the renamed or replacement type.");
            return;
        }

        if (!string.Equals(targetAsm, targetType.AssemblyName, StringComparison.OrdinalIgnoreCase) &&
            !toSnapshot.HasTypeForwarder(targetAsm, uninstName))
        {
            addFinding(
                "PORT-API-TYPE-MOVED-ASSEMBLY", PortingSeverity.Error, displayPath, null,
                $"Referenced type `{uninstName}` moved from `{targetAsm}` to `{targetType.AssemblyName}` in VS {toSnapshot.VersionId} without `[TypeForwardedTo]`.",
                $"Recompile the mod against VS {toSnapshot.VersionId} (`{targetType.AssemblyName}.dll`).");
        }

        if (targetType.Obsolete is not null)
            AddObsoleteFinding(displayPath, $"Referenced type `{uninstName}` is `[Obsolete]` in VS {toSnapshot.VersionId}", targetType.Obsolete, addFinding);
    }

    private static void AuditDllMemberReferences(
        MetadataReader mr,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames,
        HashSet<string> missingTypes,
        string displayPath,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        foreach (var mrh in mr.MemberReferences)
        {
            var mref = mr.GetMemberReference(mrh);
            AuditSingleMemberReference(mr, mref, asmRefNames, missingTypes, displayPath, isTarget123, toSnapshot, addFinding);
        }
    }

    private static void AuditSingleMemberReference(
        MetadataReader mr,
        MemberReference mref,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames,
        HashSet<string> missingTypes,
        string displayPath,
        bool isTarget123,
        BinaryApiSnapshot? toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var (parentTypeName, targetAsm) = ResolveMemberRefParent(mr, mref.Parent, asmRefNames);
        if (targetAsm is null || !VsCoreAssemblyNames.Contains(targetAsm) || string.IsNullOrEmpty(parentTypeName))
            return;

        var uninstParent = BinaryApiSnapshotBuilder.StripGenericArguments(parentTypeName);
        var memberName = mr.GetString(mref.Name);
        var kind = mref.GetKind();

        if (isTarget123 && kind == MemberReferenceKind.Method && memberName == "FromBytes")
            CheckFromBytesMemberRef(mref, displayPath, uninstParent, addFinding);

        if (ShouldSkipSnapshotAudit(toSnapshot, missingTypes, uninstParent))
            return;

        if (kind == MemberReferenceKind.Method)
            AuditMemberRefMethod(mref, displayPath, uninstParent, memberName, toSnapshot!, addFinding);
        else if (kind == MemberReferenceKind.Field)
            AuditMemberRefField(mref, displayPath, uninstParent, memberName, toSnapshot!, addFinding);
    }

    private static bool ShouldSkipSnapshotAudit(BinaryApiSnapshot? toSnapshot, HashSet<string> missingTypes, string uninstParent) =>
        toSnapshot is null || missingTypes.Contains(uninstParent) || !toSnapshot.TypesByFullName.ContainsKey(uninstParent);

    private static void CheckFromBytesMemberRef(
        MemberReference mref,
        string displayPath,
        string uninstParent,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        try
        {
            var msig = mref.DecodeMethodSignature(BinaryApiSnapshotBuilder.SignatureProvider, genericContext: null);
            if (msig.ParameterTypes.Length > 0 && msig.ParameterTypes[0] == "System.IO.BinaryReader")
            {
                addFinding(
                    "PORT-123-FROMBYTES-SPANREADER", PortingSeverity.Error, displayPath, null,
                    $"Call to `{uninstParent}.FromBytes(System.IO.BinaryReader, ...)` targets the 1.23 `[Obsolete(..., true)]` overload (`CS0619`).",
                    "Switch call site to `FromBytes(ref BinarySpanReader, ...)`.");
            }
        }
        catch { }
    }

    private static void AuditMemberRefMethod(
        MemberReference mref,
        string displayPath,
        string uninstParent,
        string memberName,
        BinaryApiSnapshot toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        MethodSignature<string> msig;
        try { msig = mref.DecodeMethodSignature(BinaryApiSnapshotBuilder.SignatureProvider, genericContext: null); }
        catch { return; }

        var pTypes = msig.ParameterTypes.ToArray();
        var resolved = ResolveMethodInHierarchy(toSnapshot, uninstParent, memberName, msig.GenericParameterCount, pTypes, msig.ReturnType);
        if (resolved is null)
        {
            addFinding(
                "PORT-API-MISSING-MEMBER", PortingSeverity.Error, displayPath, null,
                $"Referenced method `{uninstParent}.{memberName}({string.Join(", ", pTypes)})` was not found in VS {toSnapshot.VersionId}.",
                $"Inspect `{uninstParent}` with `vs_decompile_type` on VS {toSnapshot.VersionId} for updated overloads.");
        }
        else if (resolved.Obsolete is not null && !IsRequiredMembersCtorObsolete(resolved))
        {
            AddObsoleteFinding(displayPath, $"Referenced method `{uninstParent}.{resolved.Signature}` is `[Obsolete]` in VS {toSnapshot.VersionId}", resolved.Obsolete, addFinding);
        }
    }

    private static void AuditMemberRefField(
        MemberReference mref,
        string displayPath,
        string uninstParent,
        string memberName,
        BinaryApiSnapshot toSnapshot,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var resolvedField = ResolveFieldInHierarchy(toSnapshot, uninstParent, memberName);
        if (resolvedField is null)
        {
            addFinding("PORT-API-MISSING-MEMBER", PortingSeverity.Error, displayPath, null,
                $"Referenced field `{uninstParent}.{memberName}` was not found in VS {toSnapshot.VersionId}.", null);
            return;
        }

        string refFieldType;
        try { refFieldType = mref.DecodeFieldSignature(BinaryApiSnapshotBuilder.SignatureProvider, genericContext: null); }
        catch { return; }

        if (!refFieldType.Contains('!') &&
            !resolvedField.ReturnOrFieldType.Contains('!') &&
            !string.Equals(refFieldType, resolvedField.ReturnOrFieldType, StringComparison.Ordinal))
        {
            addFinding(
                "PORT-API-MISSING-MEMBER", PortingSeverity.Error, displayPath, null,
                $"Referenced field `{uninstParent}.{memberName}` changed type from `{refFieldType}` to `{resolvedField.ReturnOrFieldType}` in VS {toSnapshot.VersionId} (`MissingFieldException` at runtime).",
                $"Recompile against VS {toSnapshot.VersionId}, or assign via cached `FieldInfo.SetValue` for single-DLL compatibility.");
        }
        else if (resolvedField.Obsolete is not null)
        {
            AddObsoleteFinding(displayPath, $"Referenced field `{uninstParent}.{memberName}` is `[Obsolete]` in VS {toSnapshot.VersionId}", resolvedField.Obsolete, addFinding);
        }
    }

    private static void AddObsoleteFinding(
        string displayPath,
        string prefix,
        ObsoleteInfo obsolete,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var sev = obsolete.IsError ? PortingSeverity.Error : PortingSeverity.Warning;
        var msg = string.IsNullOrWhiteSpace(obsolete.Message) ? "" : $": \"{obsolete.Message}\"";
        addFinding("PORT-API-OBSOLETE", sev, displayPath, null, $"{prefix}{msg}.", null);
    }

    private static string? ResolveNearestExternalBaseInSnapshot(
        MetadataReader mr,
        TypeDefinitionHandle startHandle,
        BinaryApiSnapshot toSnapshot)
    {
        var visited = new HashSet<TypeDefinitionHandle>();
        var cur = startHandle;
        while (visited.Add(cur))
        {
            var td = mr.GetTypeDefinition(cur);
            if (td.BaseType.IsNil) return null;
            if (td.BaseType.Kind == HandleKind.TypeDefinition)
            {
                cur = (TypeDefinitionHandle)td.BaseType;
                continue;
            }
            var rawBase = BinaryApiSnapshotBuilder.StripGenericArguments(BinaryApiSnapshotBuilder.ResolveHandleTypeName(mr, td.BaseType));
            return !string.IsNullOrEmpty(rawBase) && toSnapshot.TypesByFullName.ContainsKey(rawBase) ? rawBase : null;
        }
        return null;
    }

    private static void ScanAssetsFinalizeForTagRegistry(
        PEReader pe,
        MetadataReader mr,
        MethodDefinition md,
        string displayPath,
        string typeName,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        try
        {
            var body = pe.GetMethodBody(md.RelativeVirtualAddress);
            var il = body.GetILBytes();
            if (il is null || il.Length == 0) return;

            foreach (var token in CilSideIsolationScanner.ExtractCilMetadataTokens(il))
            {
                if (!IsTagRegistryMutationCall(mr, token, out var parentName, out var mName)) continue;
                addFinding(
                    "PORT-123-TAGREGISTRY-LOCK",
                    PortingSeverity.Error,
                    displayPath,
                    null,
                    $"Method `{typeName}.AssetsFinalize` calls `{parentName}.{mName}`; Vintage Story 1.23 locks `TagRegistry` after recipe loading.",
                    "Move tag registration into `Start` or `AssetsLoaded`.");
                return;
            }
        }
        catch { }
    }

    private static bool IsTagRegistryMutationCall(MetadataReader mr, int token, out string parentName, out string memberName)
    {
        parentName = "";
        memberName = "";
        EntityHandle handle;
        try { handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token); }
        catch { return false; }

        if (handle.Kind != HandleKind.MemberReference) return false;
        var mref = mr.GetMemberReference((MemberReferenceHandle)handle);
        memberName = mr.GetString(mref.Name);
        parentName = BinaryApiSnapshotBuilder.ResolveHandleTypeName(mr, mref.Parent);
        return parentName.Contains("TagRegistry", StringComparison.OrdinalIgnoreCase) &&
               (memberName.StartsWith("Register", StringComparison.OrdinalIgnoreCase) ||
                memberName.StartsWith("Add", StringComparison.OrdinalIgnoreCase) ||
                memberName.StartsWith("TryRegister", StringComparison.OrdinalIgnoreCase));
    }

    private static ApiMemberSnapshot? ResolveMethodInHierarchy(
        BinaryApiSnapshot snapshot,
        string startTypeName,
        string methodName,
        int genericArity,
        string[] paramTypes,
        string? returnType = null)
    {
        var exactKey = BinaryApiSnapshotBuilder.BuildMethodCanonicalKey(methodName, genericArity, paramTypes, returnType);
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(startTypeName);

        while (queue.Count > 0)
        {
            var curName = queue.Dequeue();
            if (!visited.Add(curName)) continue;
            if (!snapshot.TypesByFullName.TryGetValue(curName, out var typeSnap)) continue;

            var match = FindMatchingMethodOnType(typeSnap, exactKey, methodName, genericArity, paramTypes);
            if (match is not null) return match;

            if (!string.IsNullOrEmpty(typeSnap.BaseTypeUninstantiated))
                queue.Enqueue(typeSnap.BaseTypeUninstantiated);
            foreach (var iface in typeSnap.Interfaces)
                queue.Enqueue(BinaryApiSnapshotBuilder.StripGenericArguments(iface));
        }

        return null;
    }

    private static ApiMemberSnapshot? FindMatchingMethodOnType(
        ApiTypeSnapshot typeSnap,
        string exactKey,
        string methodName,
        int genericArity,
        string[] paramTypes) =>
        typeSnap.AllCallableMethods.FirstOrDefault(m => m.CanonicalKey == exactKey)
        ?? typeSnap.AllCallableMethods.FirstOrDefault(m =>
            m.Name == methodName &&
            m.GenericArity == genericArity &&
            m.ParameterCount == paramTypes.Length &&
            ParametersCompatibleWithGenerics(m.ParameterTypes, paramTypes));

    private static bool IsRequiredMembersCtorObsolete(ApiMemberSnapshot member)
        => member.Name == ".ctor" &&
           member.Obsolete is { IsError: true } obs &&
           (obs.Message?.Contains("required members", StringComparison.OrdinalIgnoreCase) ?? false);

    private static ApiMemberSnapshot? ResolveFieldInHierarchy(
        BinaryApiSnapshot snapshot,
        string startTypeName,
        string fieldName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var cur = startTypeName;
        while (!string.IsNullOrEmpty(cur) && visited.Add(cur))
        {
            if (!snapshot.TypesByFullName.TryGetValue(cur, out var typeSnap)) break;
            var field = typeSnap.Members.FirstOrDefault(m => m.MemberKind == "field" && m.Name == fieldName);
            if (field is not null) return field;
            cur = typeSnap.BaseTypeUninstantiated;
        }
        return null;
    }

    internal static bool ParametersCompatibleWithGenerics(IReadOnlyList<string> defParams, string[] refParams)
    {
        for (int i = 0; i < defParams.Count; i++)
        {
            if (defParams[i] == refParams[i]) continue;
            if (defParams[i].Contains('!') || refParams[i].Contains('!')) continue;
            return false;
        }
        return true;
    }

    private static (string ParentTypeName, string? AssemblyName) ResolveMemberRefParent(
        MetadataReader mr,
        EntityHandle parent,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames)
    {
        return parent.Kind switch
        {
            HandleKind.TypeReference => (
                BinaryApiSnapshotBuilder.GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)parent)),
                ResolveRootAssemblyName(mr, mr.GetTypeReference((TypeReferenceHandle)parent).ResolutionScope, asmRefNames)),
            HandleKind.TypeSpecification => ResolveTypeSpecParent(mr, (TypeSpecificationHandle)parent, asmRefNames),
            _ => ("", null)
        };
    }

    private static (string ParentTypeName, string? AssemblyName) ResolveTypeSpecParent(
        MetadataReader mr,
        TypeSpecificationHandle handle,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames)
    {
        var fullName = BinaryApiSnapshotBuilder.ResolveHandleTypeName(mr, handle);
        var uninst = BinaryApiSnapshotBuilder.StripGenericArguments(fullName);
        // Match assembly from TypeReferences if it's a VS namespace
        if (uninst.StartsWith("Vintagestory.", StringComparison.Ordinal) ||
            uninst.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
            uninst.StartsWith("ProtoBuf.", StringComparison.Ordinal))
        {
            var matchedAsm = asmRefNames.Values.FirstOrDefault(a => VsCoreAssemblyNames.Contains(a));
            return (uninst, matchedAsm);
        }
        return (uninst, null);
    }

    private static string? ResolveRootAssemblyName(
        MetadataReader mr,
        EntityHandle scope,
        Dictionary<AssemblyReferenceHandle, string> asmRefNames)
    {
        var cur = scope;
        int guard = 0;
        while (!cur.IsNil && guard++ < 16)
        {
            if (cur.Kind == HandleKind.AssemblyReference)
            {
                return asmRefNames.TryGetValue((AssemblyReferenceHandle)cur, out var name) ? name : null;
            }
            if (cur.Kind == HandleKind.TypeReference)
            {
                cur = mr.GetTypeReference((TypeReferenceHandle)cur).ResolutionScope;
                continue;
            }
            break;
        }
        return null;
    }

    private static void AuditCSharpSource(
        string relPath,
        string content,
        string modSide,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');

        // 1. Server-only mod referencing client namespaces in source
        if (string.Equals(modSide, "Server", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (ClientNamespaceSourceRegex().IsMatch(line))
                {
                    addFinding(
                        "PORT-123-SIDE-ISOLATION",
                        PortingSeverity.Error,
                        relPath,
                        i + 1,
                        $"Server-only mod source references client namespace on line {i + 1}: `{line.Trim()}`.",
                        "Remove client-only references from Server mods or change `modinfo.json` `side` to `Universal`/`Client`.");
                }
            }
        }

        // 2. ItemWearable subclass / reference
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (ItemWearableSourceRegex().IsMatch(line))
            {
                addFinding(
                    "PORT-123-ARMOR-OVERHAUL",
                    PortingSeverity.Warning,
                    relPath,
                    i + 1,
                    $"Source references obsolete `ItemWearable` (`{line.Trim()}`).",
                    "Migrate to `CollectibleBehaviorWearable` / `IWearableStatsSupplier`.");
            }

            if (FromBytesBinaryReaderRegex().IsMatch(line))
            {
                addFinding(
                    "PORT-123-FROMBYTES-SPANREADER",
                    PortingSeverity.Error,
                    relPath,
                    i + 1,
                    $"Source defines or calls `FromBytes` with `BinaryReader` (`{line.Trim()}`), which is `[Obsolete(..., true)]` in 1.23 (`CS0619`).",
                    "Migrate to `FromBytes(ref BinarySpanReader reader, ...)`.");
            }
        }

        // 3. TagRegistry mutation inside AssetsFinalize (check all matches)
        foreach (Match assetsFinalizeMatch in AssetsFinalizeMethodRegex().Matches(content))
        {
            var bodySlice = ExtractMethodBlock(content, assetsFinalizeMatch.Index);
            var tagMatch = TagRegistryMutationRegex().Match(bodySlice);
            if (tagMatch.Success)
            {
                var line = CountLineNumber(content, assetsFinalizeMatch.Index + tagMatch.Index);
                addFinding(
                    "PORT-123-TAGREGISTRY-LOCK",
                    PortingSeverity.Error,
                    relPath,
                    line,
                    "`TagRegistry` mutation detected inside `AssetsFinalize`; Vintage Story 1.23 locks `TagRegistry` after recipe loading.",
                    "Move tag registration into `Start` or `AssetsLoaded`.");
            }
        }
    }

    private static string ExtractMethodBlock(string content, int startIndex)
    {
        var openBrace = content.IndexOf('{', startIndex);
        if (openBrace < 0) return "";
        int depth = 0;
        for (int i = openBrace; i < content.Length; i++)
        {
            if (content[i] == '{') depth++;
            else if (content[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return content[startIndex..(i + 1)];
                }
            }
        }
        return content[startIndex..Math.Min(content.Length, startIndex + 2000)];
    }

    private static void LoadFromDirectory(
        string rootDir,
        List<(string RelPath, string Content)> jsonEntries,
        List<(string RelPath, string Content)> csEntries,
        List<(string RelPath, string DiskPath, string Content)> csprojEntries,
        List<(string DisplayPath, string DiskPath)> dllFiles,
        ref string? modInfoContent)
    {
        var modInfoPath = Path.Combine(rootDir, "modinfo.json");
        if (File.Exists(modInfoPath))
        {
            modInfoContent = File.ReadAllText(modInfoPath, Encoding.UTF8);
        }

        foreach (var file in EnumerateModFiles(rootDir))
        {
            var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            if (rel.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase)) continue;

            if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                jsonEntries.Add((rel, File.ReadAllText(file, Encoding.UTF8)));
            }
            else if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                csEntries.Add((rel, File.ReadAllText(file, Encoding.UTF8)));
            }
            else if (rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                csprojEntries.Add((rel, file, File.ReadAllText(file, Encoding.UTF8)));
            }
            else if (rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                dllFiles.Add((rel, file));
            }
        }
    }

    internal static void LoadFromZip(
        string zipPath,
        List<(string RelPath, string Content)> jsonEntries,
        List<(string RelPath, string Content)> csEntries,
        List<(string RelPath, string DiskPath, string Content)> csprojEntries,
        List<(string DisplayPath, string DiskPath)> dllFiles,
        List<string> tempFiles,
        ref string? modInfoContent)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (HasIgnoredSegment(norm)) continue;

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
            else if (norm.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
                csEntries.Add((norm, sr.ReadToEnd()));
            }
            else if (norm.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
                csprojEntries.Add((norm, "", sr.ReadToEnd()));
            }
            else if (norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                if (GameProvidedDlls.Contains(Path.GetFileName(norm))) continue;
                var tmp = Path.Combine(Path.GetTempPath(), $"vsmod_port_{Guid.NewGuid():N}_{Path.GetFileName(norm)}");
                entry.ExtractToFile(tmp, overwrite: true);
                tempFiles.Add(tmp);
                dllFiles.Add((norm, tmp));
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
            if (IgnoredDirNames.Contains(Path.GetFileName(sub))) continue;
            foreach (var nested in EnumerateModFiles(sub))
            {
                yield return nested;
            }
        }
    }

    private static bool HasIgnoredSegment(string normPath)
    {
        var segments = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (IgnoredDirNames.Contains(segments[i])) return true;
        }
        return false;
    }

    internal static void TryBuildCsproj(
        string relPath,
        string csprojPath,
        string gamePath,
        string buildOutDir,
        List<(string DisplayPath, string DiskPath)> builtDlls,
        Action<string, PortingSeverity, string, int?, string, string?> addFinding)
    {
        var cleanGamePath = gamePath.TrimEnd('\\', '/');
        var safeOutDir = Path.TrimEndingDirectorySeparator(buildOutDir) + "/";
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(csprojPath);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(safeOutDir);
        psi.ArgumentList.Add($"-p:VintageStoryPath={cleanGamePath}");
        psi.Environment["VINTAGE_STORY"] = cleanGamePath;

        using var proc = Process.Start(psi);
        if (proc is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            addFinding("PORT-CSHARP-BUILD-FAILED", PortingSeverity.Error, relPath, null, "'dotnet build' timed out after 90s.", null);
            return;
        }

        if (proc.ExitCode != 0)
        {
            var combined = (stdoutTask.Result + "\n" + stderrTask.Result).Trim();
            var snippet = combined.Length > 600 ? combined[..600] + "..." : combined;
            addFinding("PORT-CSHARP-BUILD-FAILED", PortingSeverity.Error, relPath, null, $"dotnet build failed against target install (exit {proc.ExitCode}): {snippet}", null);
            return;
        }

        if (Directory.Exists(buildOutDir))
        {
            foreach (var dll in Directory.EnumerateFiles(buildOutDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                builtDlls.Add((Path.GetFileName(dll), dll));
            }
        }
    }

    private static string NormalizePatchTarget(string rawFile)
    {
        var norm = rawFile.Trim().Replace('\\', '/');
        if (!norm.Contains(':'))
        {
            norm = "game:" + norm.TrimStart('/');
        }
        if (!norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !norm.EndsWith('*'))
        {
            norm += ".json";
        }
        return norm;
    }

    private static bool IsAssetCategory(string relPath, string category)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4 && parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase))
        {
            if (parts[2].Equals(category, StringComparison.OrdinalIgnoreCase)) return true;
            if (parts.Length >= 6 &&
                parts[2].Equals("compatibility", StringComparison.OrdinalIgnoreCase) &&
                parts[4].Equals(category, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPatchFile(string relPath)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4 && parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase))
        {
            if (parts[2].Equals("patches", StringComparison.OrdinalIgnoreCase)) return true;
            if (parts.Length >= 6 &&
                parts[2].Equals("compatibility", StringComparison.OrdinalIgnoreCase) &&
                parts[4].Equals("patches", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static int? GetLineNumber(JToken? token) =>
        token is IJsonLineInfo info && info.HasLineInfo() ? info.LineNumber : null;

    private static int CountLineNumber(string text, int charIndex)
    {
        int line = 1;
        for (int i = 0; i < charIndex && i < text.Length; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<]+?)\s*</TargetFrameworks?>", RegexOptions.IgnoreCase)]
    private static partial Regex TargetFrameworkRegex();

    [GeneratedRegex(@"^net(\d+)\.", RegexOptions.IgnoreCase)]
    private static partial Regex NetVersionRegex();

    [GeneratedRegex(@"(\d+)\.(\d+)")]
    private static partial Regex MajorMinorRegex();

    [GeneratedRegex(@"\b(Vintagestory\.API\.Client|Vintagestory\.Client|OpenTK|Cairo)\b")]
    private static partial Regex ClientNamespaceSourceRegex();

    [GeneratedRegex(@"\bItemWearable\b")]
    private static partial Regex ItemWearableSourceRegex();

    [GeneratedRegex(@"\bFromBytes\s*\([^)]*\b(?:System\.IO\.)?BinaryReader\b")]
    private static partial Regex FromBytesBinaryReaderRegex();

    [GeneratedRegex(@"\boverride\s+void\s+AssetsFinalize\s*\(")]
    private static partial Regex AssetsFinalizeMethodRegex();

    [GeneratedRegex(@"\b(?:CollectibleTagRegistry|EntityTagRegistry|TagRegistry)\s*\.\s*(?:Register\w*|Add\w*|TryRegister\w*)")]
    private static partial Regex TagRegistryMutationRegex();
}
