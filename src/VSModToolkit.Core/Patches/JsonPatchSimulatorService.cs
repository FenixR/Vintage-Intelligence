using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.Patches;

public sealed class JsonPatchSimulatorService
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules"
    };

    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;

    public JsonPatchSimulatorService(InstallRegistryService registry, AssetIndexService assetIndex)
    {
        _registry = registry;
        _assetIndex = assetIndex;
    }

    internal sealed record PatchSimulationRun(
        PatchSimulationReport Report,
        IReadOnlyDictionary<string, string> OverlayJsonAssets,
        IReadOnlyDictionary<string, JToken> LiveDocs,
        IReadOnlyDictionary<string, List<string>> ModifiedByMods);

    public PatchSimulationReport SimulatePatches(
        string modPath,
        string? version = null,
        string side = "Universal",
        bool includeInstalledModpack = false,
        IEnumerable<string>? extraModPaths = null,
        IEnumerable<string>? enabledModIds = null,
        string? worldConfigJson = null,
        string? targetFilter = null) =>
        SimulatePatchesInternal(
            modPath, version, side, includeInstalledModpack,
            extraModPaths, enabledModIds, worldConfigJson, targetFilter).Report;

    internal PatchSimulationRun SimulatePatchesInternal(
        string modPath,
        string? version = null,
        string side = "Universal",
        bool includeInstalledModpack = false,
        IEnumerable<string>? extraModPaths = null,
        IEnumerable<string>? enabledModIds = null,
        string? worldConfigJson = null,
        string? targetFilter = null)
    {
        if (string.IsNullOrWhiteSpace(modPath))
        {
            throw new InvalidOperationException("modPath must not be empty.");
        }

        var fullTargetPath = Path.GetFullPath(modPath);
        if (!Directory.Exists(fullTargetPath) && !File.Exists(fullTargetPath))
        {
            throw new InvalidOperationException($"Mod or patch file '{fullTargetPath}' does not exist.");
        }

        var profile = _registry.ResolveInstall(version);
        var normalizedSide = NormalizeSide(side);
        var worldConfig = ParseWorldConfig(worldConfigJson);

        // 1. Collect mods (target + optional installed modpack + extraModPaths)
        var targetMod = LoadModPackage(fullTargetPath, isTarget: true);
        var collected = new Dictionary<string, LoadedMod>(StringComparer.OrdinalIgnoreCase)
        {
            [targetMod.ModId] = targetMod
        };
        CollectAdditionalMods(collected, fullTargetPath, profile, includeInstalledModpack, extraModPaths);

        // 2. Filter side-incompatible modpack mods (matching ModLoader.cs), then sort by dependencies
        var eligibleMods = collected.Values
            .Where(m => m.IsTarget || IsModCompatibleWithSide(m.Side, normalizedSide))
            .ToList();
        var orderedMods = SortModsByDependencies(eligibleMods);
        var loadOrderIds = orderedMods.Select(m => m.ModId).ToList();

        var activeModIds = BuildActiveModIds(loadOrderIds, enabledModIds);

        // 3. Build virtual asset overlay (regular assets + ExecuteOrder 0.04 ModCompatiblityUtil remapping)
        var (overlayJsonAssets, compatPatchesByMod) = BuildOverlayAndCompatPatches(orderedMods, activeModIds);

        // 4. Execute patches across mods in load order
        var ctx = new SimulationContext(
            profile,
            normalizedSide,
            worldConfig,
            targetFilter,
            activeModIds,
            overlayJsonAssets,
            new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
            new List<PatchOutcomeEntry>());

        foreach (var mod in orderedMods)
        {
            ExecuteModPatches(mod, compatPatchesByMod, ctx);
        }

        // 5. Build before/after diffs for assets touched by target mod
        var diffs = BuildModifiedAssetDiffs(targetMod.ModId, ctx);

        var report = new PatchSimulationReport(
            fullTargetPath,
            targetMod.ModId,
            profile.VersionId,
            normalizedSide,
            loadOrderIds,
            ctx.Entries,
            diffs);

        return new PatchSimulationRun(report, overlayJsonAssets, ctx.LiveDocs, ctx.ModifiedByMods);
    }

    private sealed record SimulationContext(
        VsInstallProfile Profile,
        string NormalizedSide,
        Dictionary<string, JToken> WorldConfig,
        string? TargetFilter,
        HashSet<string> ActiveModIds,
        Dictionary<string, string> OverlayJsonAssets,
        Dictionary<string, JToken> LiveDocs,
        Dictionary<string, string> BeforeSnapshots,
        Dictionary<string, List<string>> ModifiedByMods,
        List<PatchOutcomeEntry> Entries);

    private static void CollectAdditionalMods(
        Dictionary<string, LoadedMod> collected,
        string fullTargetPath,
        VsInstallProfile profile,
        bool includeInstalledModpack,
        IEnumerable<string>? extraModPaths)
    {
        if (includeInstalledModpack)
        {
            foreach (var mp in profile.ModPaths)
            {
                TryAddModSource(collected, fullTargetPath, mp);
            }
        }

        if (extraModPaths is not null)
        {
            foreach (var ep in extraModPaths)
            {
                TryAddModSource(collected, fullTargetPath, ep);
            }
        }
    }

    private static void TryAddModSource(Dictionary<string, LoadedMod> collected, string fullTargetPath, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var full = Path.GetFullPath(path);
        if (full.Equals(fullTargetPath, StringComparison.OrdinalIgnoreCase)) return;

        if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            TryRegisterLoadedMod(collected, full);
            return;
        }

        if (!Directory.Exists(full)) return;
        if (IsSingleModDirectory(full))
        {
            TryRegisterLoadedMod(collected, full);
            return;
        }

        foreach (var zip in Directory.EnumerateFiles(full, "*.zip", SearchOption.TopDirectoryOnly))
        {
            TryRegisterLoadedMod(collected, zip);
        }

        foreach (var sub in Directory.EnumerateDirectories(full))
        {
            if (IsSingleModDirectory(sub))
            {
                TryRegisterLoadedMod(collected, sub);
            }
        }
    }

    private static bool IsSingleModDirectory(string dir) =>
        File.Exists(Path.Combine(dir, "modinfo.json")) || Directory.Exists(Path.Combine(dir, "assets"));

    private static void TryRegisterLoadedMod(Dictionary<string, LoadedMod> collected, string path)
    {
        var loaded = TryLoadModSafe(path);
        if (loaded is not null && !collected.ContainsKey(loaded.ModId))
        {
            collected[loaded.ModId] = loaded;
        }
    }

    private static HashSet<string> BuildActiveModIds(List<string> loadOrderIds, IEnumerable<string>? enabledModIds)
    {
        var activeModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "game", "survival", "creative" };
        foreach (var id in loadOrderIds) activeModIds.Add(id);
        if (enabledModIds is null) return activeModIds;

        foreach (var id in enabledModIds.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            activeModIds.Add(id.Trim());
        }
        return activeModIds;
    }

    private static (Dictionary<string, string> Overlay, Dictionary<string, List<(string PatchFile, string Content)>> CompatPatches)
        BuildOverlayAndCompatPatches(List<LoadedMod> orderedMods, HashSet<string> activeModIds)
    {
        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in orderedMods)
        {
            foreach (var (assetKey, content) in mod.RegularJsonAssets)
            {
                overlay[assetKey] = content;
            }
        }

        // ModCompatiblityUtil (ExecuteOrder 0.04): assets/<anyDomain>/compatibility/<otherModId>/<relPath> -> <otherModId>:<relPath>
        var compatPatchesByMod = new Dictionary<string, List<(string PatchFile, string Content)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in orderedMods)
        {
            var remappedPatches = new List<(string PatchFile, string Content)>();
            foreach (var (otherModId, relPath, content) in mod.CompatibilityJsonAssets)
            {
                if (!activeModIds.Contains(otherModId)) continue;
                var remappedKey = $"{otherModId}:{relPath}";
                if (relPath.StartsWith("patches/", StringComparison.OrdinalIgnoreCase))
                {
                    remappedPatches.Add((remappedKey, content));
                }
                else
                {
                    overlay[remappedKey] = content;
                }
            }
            remappedPatches.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.PatchFile, b.PatchFile));
            compatPatchesByMod[mod.ModId] = remappedPatches;
        }
        return (overlay, compatPatchesByMod);
    }

    private void ExecuteModPatches(
        LoadedMod mod,
        Dictionary<string, List<(string PatchFile, string Content)>> compatPatchesByMod,
        SimulationContext ctx)
    {
        var allPatchFiles = new List<(string PatchFile, string Content)>(mod.PatchFiles);
        if (compatPatchesByMod.TryGetValue(mod.ModId, out var compatPatches))
        {
            allPatchFiles.AddRange(compatPatches);
        }

        foreach (var (patchFile, rawContent) in allPatchFiles)
        {
            var patchArray = TryParsePatchArray(mod, patchFile, rawContent, ctx.Entries);
            if (patchArray is null) continue;

            for (int idx = 0; idx < patchArray.Count; idx++)
            {
                if (patchArray[idx] is not JObject patchObj)
                {
                    if (mod.IsTarget)
                    {
                        ctx.Entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, "", "", "", PatchOutcomeStatus.OperationError, $"Patch entry {idx} is not a JSON object."));
                    }
                    continue;
                }

                ExecuteSinglePatch(mod, patchFile, idx, ParsePatchObject(patchObj), ctx);
            }
        }
    }

    private static JArray? TryParsePatchArray(LoadedMod mod, string patchFile, string rawContent, List<PatchOutcomeEntry> entries)
    {
        JToken parsed;
        try
        {
            parsed = RelaxedJsonParser.Parse(rawContent);
        }
        catch (Exception ex)
        {
            if (mod.IsTarget)
            {
                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, -1, "parse", "", "", PatchOutcomeStatus.OperationError, $"Invalid JSON in patch file: {ex.Message}"));
            }
            return null;
        }

        if (parsed is JArray patchArray) return patchArray;
        if (mod.IsTarget)
        {
            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, -1, "parse", "", "", PatchOutcomeStatus.OperationError, $"Patch file root must be a JSON array '[ {{ ... }} ]', got {parsed.Type}."));
        }
        return null;
    }

    private void ExecuteSinglePatch(LoadedMod mod, string patchFile, int idx, VsJsonPatch patch, SimulationContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.TargetFilter) && !MatchesTargetFilter(patch.File, ctx.TargetFilter))
        {
            return;
        }

        if (!TryEvaluatePreconditions(mod, patchFile, idx, ref patch, ctx))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(patch.File))
        {
            if (mod.IsTarget)
            {
                ctx.Entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, "", patch.Path, PatchOutcomeStatus.OperationError, "Missing target 'file' property."));
            }
            return;
        }

        var targets = ResolveTargetAssets(patch.File, ctx);
        if (targets.Count == 0)
        {
            if (mod.IsTarget)
            {
                ctx.Entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File, patch.Path, PatchOutcomeStatus.TargetFileNotFound, $"No target assets matched '{patch.File}'."));
            }
            return;
        }

        foreach (var targetAsset in targets)
        {
            ApplyPatchToTarget(mod, patchFile, idx, patch, targetAsset, ctx);
        }
    }

    private static bool TryEvaluatePreconditions(LoadedMod mod, string patchFile, int idx, ref VsJsonPatch patch, SimulationContext ctx)
    {
        if (!patch.Enabled)
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedDisabled, "Patch has enabled=false."));
            return false;
        }

        if (!IsPatchSideMatch(patch.Side, ctx.NormalizedSide))
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedSide, $"Patch side '{patch.Side}' skipped under simulated side '{ctx.NormalizedSide}'."));
            return false;
        }

        if (!TryEvaluateCondition(mod, patchFile, idx, ref patch, ctx))
        {
            return false;
        }

        var unmet = GetUnmetDependencies(patch.DependsOn, ctx.ActiveModIds);
        if (unmet.Count > 0)
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedDependsOn, $"Unmet dependsOn: {string.Join(", ", unmet)}."));
            return false;
        }

        return true;
    }

    private static void AddTargetEntry(LoadedMod mod, List<PatchOutcomeEntry> entries, PatchOutcomeEntry entry)
    {
        if (mod.IsTarget) entries.Add(entry);
    }

    private static bool IsPatchSideMatch(string? patchSide, string normalizedSide) =>
        string.IsNullOrWhiteSpace(patchSide) ||
        patchSide.Equals("Universal", StringComparison.OrdinalIgnoreCase) ||
        normalizedSide.Equals("Universal", StringComparison.OrdinalIgnoreCase) ||
        patchSide.Equals(normalizedSide, StringComparison.OrdinalIgnoreCase);

    private static bool TryEvaluateCondition(LoadedMod mod, string patchFile, int idx, ref VsJsonPatch patch, SimulationContext ctx)
    {
        if (patch.Condition is null) return true;
        if (!ctx.WorldConfig.TryGetValue(patch.Condition.When, out var wcVal))
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedCondition, $"Unmet condition: worldConfig key '{patch.Condition.When}' not provided; pass worldConfigJson to test."));
            return false;
        }

        if (patch.Condition.UseValue)
        {
            patch = patch with { Value = wcVal.DeepClone() };
            return true;
        }

        var actualStr = wcVal.Type == JTokenType.Boolean ? (wcVal.Value<bool>() ? "true" : "false") : wcVal.ToString();
        if (string.Equals(patch.Condition.IsValue ?? "", actualStr, StringComparison.OrdinalIgnoreCase)) return true;

        AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedCondition, $"Unmet condition: '{patch.Condition.When}' is '{actualStr}', expected '{patch.Condition.IsValue}'."));
        return false;
    }

    private static List<string> GetUnmetDependencies(IReadOnlyList<VsPatchDependency>? dependsOn, HashSet<string> activeModIds)
    {
        var unmet = new List<string>();
        if (dependsOn is not { Count: > 0 }) return unmet;

        foreach (var dep in dependsOn)
        {
            var present = activeModIds.Contains(dep.ModId);
            if (!(present ^ dep.Invert))
            {
                unmet.Add((dep.Invert ? "!" : "") + dep.ModId);
            }
        }
        return unmet;
    }

    private bool TryLoadAssetDoc(string assetKey, SimulationContext ctx, out JToken? token, out string? parseError)
    {
        parseError = null;
        if (ctx.LiveDocs.TryGetValue(assetKey, out token)) return true;

        string raw;
        if (ctx.OverlayJsonAssets.TryGetValue(assetKey, out var modRaw))
        {
            raw = modRaw;
        }
        else
        {
            try
            {
                raw = _assetIndex.ReadAsset(ctx.Profile, assetKey, sourceModId: "vanilla", startLine: 1, endLine: int.MaxValue).Content;
            }
            catch (FileNotFoundException)
            {
                token = null;
                return false;
            }
        }

        try
        {
            token = RelaxedJsonParser.Parse(raw);
            ctx.LiveDocs[assetKey] = token;
            ctx.BeforeSnapshots[assetKey] = token.ToString(Formatting.Indented);
            return true;
        }
        catch (Exception ex)
        {
            parseError = ex.Message;
            token = null;
            return false;
        }
    }

    private IReadOnlyList<string> ResolveTargetAssets(string fileSpec, SimulationContext ctx)
    {
        var trimmed = fileSpec.Trim().Replace('\\', '/');
        var hasDomain = trimmed.Contains(':');
        var domain = hasDomain ? trimmed[..trimmed.IndexOf(':')].ToLowerInvariant() : "game";
        var pathPart = (hasDomain ? trimmed[(trimmed.IndexOf(':') + 1)..] : trimmed).TrimStart('/');

        if (pathPart.EndsWith('*'))
        {
            var prefix = pathPart.TrimEnd('*');
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var k in ctx.OverlayJsonAssets.Keys)
            {
                if (k.StartsWith($"{domain}:{prefix}", StringComparison.OrdinalIgnoreCase) &&
                    k.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(k);
                }
            }

            foreach (var fullAssetPath in _assetIndex.ListJsonAssetPathsByPrefix(ctx.Profile, domain, prefix, sourceModId: "vanilla"))
            {
                matches.Add(fullAssetPath);
            }

            return matches.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (!pathPart.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            pathPart += ".json";
        }

        return [$"{domain}:{pathPart}"];
    }

    private void ApplyPatchToTarget(LoadedMod mod, string patchFile, int idx, VsJsonPatch patch, string targetAsset, SimulationContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.TargetFilter) &&
            !targetAsset.Contains(ctx.TargetFilter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!TryLoadAssetDoc(targetAsset, ctx, out var doc, out var parseErr) || doc is null)
        {
            var status = parseErr is null ? PatchOutcomeStatus.TargetFileNotFound : PatchOutcomeStatus.OperationError;
            var msg = parseErr is null
                ? $"Target asset '{targetAsset}' not found in vanilla or loaded mod assets."
                : $"Failed to parse target asset '{targetAsset}': {parseErr}";
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, status, msg));
            return;
        }

        try
        {
            TavisJsonPatchEngine.Apply(doc, patch);
            RecordModifiedAsset(ctx.ModifiedByMods, targetAsset, mod.ModId);
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.Applied, "OK"));
        }
        catch (PatchPathNotFoundException ex)
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.InvalidPointerPath, ex.Message + BuildEarlierModNote(targetAsset, mod.ModId, ctx.ModifiedByMods)));
        }
        catch (Exception ex)
        {
            AddTargetEntry(mod, ctx.Entries, new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.OperationError, ex.Message + BuildEarlierModNote(targetAsset, mod.ModId, ctx.ModifiedByMods)));
        }
    }

    private static void RecordModifiedAsset(Dictionary<string, List<string>> modifiedByMods, string targetAsset, string modId)
    {
        if (!modifiedByMods.TryGetValue(targetAsset, out var modList))
        {
            modList = new List<string>();
            modifiedByMods[targetAsset] = modList;
        }
        if (!modList.Contains(modId, StringComparer.OrdinalIgnoreCase))
        {
            modList.Add(modId);
        }
    }

    private static List<ModifiedAssetDiff> BuildModifiedAssetDiffs(string targetModId, SimulationContext ctx)
    {
        var diffs = new List<ModifiedAssetDiff>();
        foreach (var (assetKey, modsList) in ctx.ModifiedByMods.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!modsList.Contains(targetModId, StringComparer.OrdinalIgnoreCase)) continue;
            var before = ctx.BeforeSnapshots[assetKey];
            var after = ctx.LiveDocs[assetKey].ToString(Formatting.Indented);
            diffs.Add(new ModifiedAssetDiff(assetKey, modsList, before, after, ComputeCompactDiff(assetKey, before, after)));
        }
        return diffs;
    }

    private static string BuildEarlierModNote(string targetAsset, string currentModId, Dictionary<string, List<string>> modifiedByMods)
    {
        if (!modifiedByMods.TryGetValue(targetAsset, out var earlier)) return "";
        var others = earlier.Where(m => !m.Equals(currentModId, StringComparison.OrdinalIgnoreCase)).ToList();
        return others.Count == 0
            ? ""
            : $" (Note: '{targetAsset}' was modified earlier in load order by mod(s): {string.Join(", ", others)})";
    }

    private static VsJsonPatch ParsePatchObject(JObject obj)
    {
        JToken? Get(string name) =>
            obj.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

        var op = Get("op")?.ToString() ?? "";
        var path = Get("path")?.ToString() ?? "";
        var value = Get("value");
        var fromPath = Get("fromPath")?.ToString();
        var file = Get("file")?.ToString();
        var side = Get("side")?.ToString() ?? Get("sideType")?.ToString();
        var enabled = Get("enabled") is JValue { Type: JTokenType.Boolean } eb ? eb.Value<bool>() : true;

        List<VsPatchDependency>? deps = null;
        if (Get("dependsOn") is JArray depArr)
        {
            deps = new List<VsPatchDependency>();
            foreach (var d in depArr.OfType<JObject>())
            {
                var modid = d.Properties().FirstOrDefault(p => p.Name.Equals("modid", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                if (string.IsNullOrWhiteSpace(modid)) continue;
                var invTok = d.Properties().FirstOrDefault(p => p.Name.Equals("invert", StringComparison.OrdinalIgnoreCase))?.Value;
                var invert = invTok is JValue { Type: JTokenType.Boolean } b && b.Value<bool>();
                deps.Add(new VsPatchDependency(modid.Trim(), invert));
            }
        }

        VsPatchCondition? cond = null;
        if (Get("condition") is JObject condObj)
        {
            var when = condObj.Properties().FirstOrDefault(p => p.Name.Equals("when", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(when))
            {
                var isVal = condObj.Properties().FirstOrDefault(p => p.Name.Equals("isValue", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                var useValTok = condObj.Properties().FirstOrDefault(p => p.Name.Equals("useValue", StringComparison.OrdinalIgnoreCase))?.Value;
                var useVal = useValTok is JValue { Type: JTokenType.Boolean } ub && ub.Value<bool>();
                cond = new VsPatchCondition(when.Trim(), isVal, useVal);
            }
        }

        return new VsJsonPatch(op, path, value, fromPath, file, side, enabled, deps, cond);
    }

    private static LoadedMod? TryLoadModSafe(string path)
    {
        try { return LoadModPackage(path, isTarget: false); }
        catch { return null; }
    }

    private static LoadedMod LoadModPackage(string fullPath, bool isTarget)
    {
        // Single standalone patch .json file
        if (File.Exists(fullPath) && fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var id = Path.GetFileNameWithoutExtension(fullPath).ToLowerInvariant();
            var content = File.ReadAllText(fullPath, Encoding.UTF8);
            return new LoadedMod(id, "Universal", isTarget, Array.Empty<string>(), new(), new(), [(Path.GetFileName(fullPath), content)]);
        }

        var regular = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var compat = new List<(string OtherModId, string RelPath, string Content)>();
        var patches = new List<(string PatchFile, string Content)>();
        string? modInfoRaw = null;

        if (File.Exists(fullPath) && fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            modInfoRaw = LoadZipModEntries(fullPath, regular, compat, patches);
        }
        else if (Directory.Exists(fullPath))
        {
            modInfoRaw = LoadDirectoryModEntries(fullPath, regular, compat, patches);
        }

        var fallbackId = Directory.Exists(fullPath)
            ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToLowerInvariant()
            : Path.GetFileNameWithoutExtension(fullPath).ToLowerInvariant();
        var (modId, modSide, deps) = ParseModInfoMeta(modInfoRaw, fallbackId);
        patches.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.PatchFile, b.PatchFile));
        return new LoadedMod(modId, modSide, isTarget, deps, regular, compat, patches);
    }

    private static string? LoadZipModEntries(
        string fullPath,
        Dictionary<string, string> regular,
        List<(string OtherModId, string RelPath, string Content)> compat,
        List<(string PatchFile, string Content)> patches)
    {
        string? modInfoRaw = null;
        using var zip = ZipFile.OpenRead(fullPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (norm.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
                modInfoRaw = sr.ReadToEnd();
                continue;
            }

            if (!norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var reader = new StreamReader(entry.Open(), Encoding.UTF8, true);
            ClassifyAsset(norm, reader.ReadToEnd(), regular, compat, patches);
        }
        return modInfoRaw;
    }

    private static string? LoadDirectoryModEntries(
        string fullPath,
        Dictionary<string, string> regular,
        List<(string OtherModId, string RelPath, string Content)> compat,
        List<(string PatchFile, string Content)> patches)
    {
        var miPath = Path.Combine(fullPath, "modinfo.json");
        var modInfoRaw = File.Exists(miPath) ? File.ReadAllText(miPath, Encoding.UTF8) : null;

        var assetsDir = Path.Combine(fullPath, "assets");
        if (!Directory.Exists(assetsDir)) return modInfoRaw;

        foreach (var file in EnumerateJsonFiles(assetsDir))
        {
            var rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
            ClassifyAsset(rel, File.ReadAllText(file, Encoding.UTF8), regular, compat, patches);
        }
        return modInfoRaw;
    }

    private static IEnumerable<string> EnumerateJsonFiles(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            yield return f;
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            if (IgnoredDirs.Contains(Path.GetFileName(sub))) continue;
            foreach (var nested in EnumerateJsonFiles(sub)) yield return nested;
        }
    }

    private static void ClassifyAsset(
        string normPath,
        string content,
        Dictionary<string, string> regular,
        List<(string OtherModId, string RelPath, string Content)> compat,
        List<(string PatchFile, string Content)> patches)
    {
        var afterAssets = normPath["assets/".Length..];
        var slash = afterAssets.IndexOf('/');
        if (slash <= 0) return;
        var domain = afterAssets[..slash].ToLowerInvariant();
        var rel = afterAssets[(slash + 1)..];
        if (string.IsNullOrEmpty(rel)) return;

        if (rel.StartsWith("compatibility/", StringComparison.OrdinalIgnoreCase))
        {
            var afterCompat = rel["compatibility/".Length..];
            var nextSlash = afterCompat.IndexOf('/');
            if (nextSlash > 0)
            {
                var otherModId = afterCompat[..nextSlash].ToLowerInvariant();
                var remappedRel = afterCompat[(nextSlash + 1)..];
                if (!string.IsNullOrEmpty(remappedRel))
                {
                    compat.Add((otherModId, remappedRel, content));
                }
            }
            return;
        }

        if (rel.StartsWith("patches/", StringComparison.OrdinalIgnoreCase))
        {
            patches.Add(($"{domain}:{rel}", content));
            return;
        }

        regular[$"{domain}:{rel}"] = content;
    }

    private static (string ModId, string Side, IReadOnlyList<string> Dependencies) ParseModInfoMeta(string? raw, string fallbackId)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (fallbackId, "Universal", Array.Empty<string>());
        }

        try
        {
            if (RelaxedJsonParser.Parse(raw) is not JObject obj)
            {
                return (fallbackId, "Universal", Array.Empty<string>());
            }

            var id = obj.Properties().FirstOrDefault(p => p.Name.Equals("modid", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            var modId = string.IsNullOrWhiteSpace(id) ? fallbackId : id.Trim().ToLowerInvariant();
            var sideRaw = obj.Properties().FirstOrDefault(p => p.Name.Equals("side", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            var modSide = string.IsNullOrWhiteSpace(sideRaw) ? "Universal" : sideRaw.Trim();

            var deps = new List<string>();
            var depProp = obj.Properties().FirstOrDefault(p => p.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase));
            if (depProp?.Value is JObject depObj)
            {
                foreach (var p in depObj.Properties())
                {
                    deps.Add(p.Name.Trim().ToLowerInvariant());
                }
            }

            return (modId, modSide, deps);
        }
        catch
        {
            return (fallbackId, "Universal", Array.Empty<string>());
        }
    }

    private static bool IsModCompatibleWithSide(string modSide, string simulatedSide)
    {
        if (simulatedSide.Equals("Universal", StringComparison.OrdinalIgnoreCase) ||
            modSide.Equals("Universal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return modSide.Equals(simulatedSide, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesTargetFilter(string? fileSpec, string targetFilter)
    {
        if (string.IsNullOrWhiteSpace(fileSpec)) return false;
        if (fileSpec.EndsWith('*')) return true;
        return fileSpec.Contains(targetFilter, StringComparison.OrdinalIgnoreCase);
    }

    private static List<LoadedMod> SortModsByDependencies(List<LoadedMod> mods)
    {
        var byId = mods.ToDictionary(m => m.ModId, StringComparer.OrdinalIgnoreCase);
        var inDegree = mods.ToDictionary(m => m.ModId, _ => 0, StringComparer.OrdinalIgnoreCase);
        var dependents = mods.ToDictionary(m => m.ModId, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods)
        {
            foreach (var dep in mod.Dependencies.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (byId.ContainsKey(dep) && !dep.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase))
                {
                    dependents[dep].Add(mod.ModId);
                    inDegree[mod.ModId]++;
                }
            }
        }

        var ready = new SortedSet<string>(
            inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key),
            StringComparer.Ordinal);
        var sorted = new List<LoadedMod>(mods.Count);

        while (ready.Count > 0)
        {
            var nextId = ready.Min!;
            ready.Remove(nextId);
            sorted.Add(byId[nextId]);

            foreach (var depOf in dependents[nextId])
            {
                if (--inDegree[depOf] == 0)
                {
                    ready.Add(depOf);
                }
            }
        }

        // Cycle fallback: append remaining deterministically
        foreach (var m in mods.Where(x => !sorted.Contains(x)).OrderBy(x => x.ModId, StringComparer.Ordinal))
        {
            sorted.Add(m);
        }

        return sorted;
    }

    private static Dictionary<string, JToken> ParseWorldConfig(string? worldConfigJson)
    {
        var map = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(worldConfigJson)) return map;

        if (RelaxedJsonParser.Parse(worldConfigJson) is not JObject obj)
        {
            throw new InvalidOperationException("worldConfigJson must be a JSON object (e.g. '{\"hideRocks\": true}').");
        }

        foreach (var prop in obj.Properties())
        {
            map[prop.Name] = prop.Value;
        }
        return map;
    }

    private static string NormalizeSide(string? side)
    {
        if (string.IsNullOrWhiteSpace(side)) return "Universal";
        return side.Trim().ToLowerInvariant() switch
        {
            "universal" => "Universal",
            "server" => "Server",
            "client" => "Client",
            _ => throw new InvalidOperationException($"Invalid side '{side}'. Expected Universal, Server, or Client.")
        };
    }

    internal static string ComputeCompactDiff(string assetPath, string before, string after)
    {
        var bLines = before.Replace("\r\n", "\n").Split('\n');
        var aLines = after.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        sb.AppendLine($"--- {assetPath} (before)");
        sb.AppendLine($"+++ {assetPath} (after)");

        var (prefix, suffix) = TrimCommonEdges(bLines, aLines);
        int bMidLen = bLines.Length - prefix - suffix;
        int aMidLen = aLines.Length - prefix - suffix;
        const int maxDiffLines = 120;

        if (bMidLen == 0 && aMidLen == 0)
        {
            return sb.ToString().TrimEnd();
        }

        if ((long)bMidLen * aMidLen > 1_000_000)
        {
            AppendFallbackDiff(sb, bLines, aLines, prefix, bMidLen, aMidLen, maxDiffLines);
            return sb.ToString().TrimEnd();
        }

        var lcs = ComputeLcsTable(bLines, aLines, prefix, bMidLen, aMidLen);
        var ops = BuildDiffOps(bLines, aLines, lcs, prefix, suffix, bMidLen, aMidLen);
        AppendUnifiedHunks(sb, ops, context: 2, maxDiffLines);
        return sb.ToString().TrimEnd();
    }

    private static (int Prefix, int Suffix) TrimCommonEdges(string[] bLines, string[] aLines)
    {
        int prefix = 0;
        int minLen = Math.Min(bLines.Length, aLines.Length);
        while (prefix < minLen && string.Equals(bLines[prefix], aLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < (minLen - prefix) &&
               string.Equals(bLines[bLines.Length - 1 - suffix], aLines[aLines.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        return (prefix, suffix);
    }

    private static void AppendFallbackDiff(
        StringBuilder sb,
        string[] bLines,
        string[] aLines,
        int prefix,
        int bMidLen,
        int aMidLen,
        int maxDiffLines)
    {
        int emitted = 0;
        int max = Math.Max(bMidLen, aMidLen);
        for (int i = 0; i < max; i++)
        {
            var b = i < bMidLen ? bLines[prefix + i] : null;
            var a = i < aMidLen ? aLines[prefix + i] : null;
            if (string.Equals(b, a, StringComparison.Ordinal)) continue;
            if (emitted >= maxDiffLines)
            {
                sb.AppendLine("... (diff truncated)");
                break;
            }
            if (b is not null) { sb.AppendLine($"- {b}"); emitted++; }
            if (a is not null) { sb.AppendLine($"+ {a}"); emitted++; }
        }
    }

    private static int[,] ComputeLcsTable(string[] bLines, string[] aLines, int prefix, int bMidLen, int aMidLen)
    {
        var lcs = new int[bMidLen + 1, aMidLen + 1];
        for (int i = bMidLen - 1; i >= 0; i--)
        {
            for (int j = aMidLen - 1; j >= 0; j--)
            {
                lcs[i, j] = string.Equals(bLines[prefix + i], aLines[prefix + j], StringComparison.Ordinal)
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }
        return lcs;
    }

    private static List<(char Kind, string Line, int OldLine, int NewLine)> BuildDiffOps(
        string[] bLines,
        string[] aLines,
        int[,] lcs,
        int prefix,
        int suffix,
        int bMidLen,
        int aMidLen)
    {
        var ops = new List<(char Kind, string Line, int OldLine, int NewLine)>(bLines.Length + aLines.Length);
        for (int p = 0; p < prefix; p++) ops.Add((' ', bLines[p], p + 1, p + 1));

        int bi = 0, ai = 0;
        while (bi < bMidLen && ai < aMidLen)
        {
            if (string.Equals(bLines[prefix + bi], aLines[prefix + ai], StringComparison.Ordinal))
            {
                ops.Add((' ', bLines[prefix + bi], prefix + bi + 1, prefix + ai + 1));
                bi++;
                ai++;
            }
            else if (lcs[bi + 1, ai] >= lcs[bi, ai + 1])
            {
                ops.Add(('-', bLines[prefix + bi], prefix + bi + 1, prefix + ai + 1));
                bi++;
            }
            else
            {
                ops.Add(('+', aLines[prefix + ai], prefix + bi + 1, prefix + ai + 1));
                ai++;
            }
        }
        while (bi < bMidLen) { ops.Add(('-', bLines[prefix + bi], prefix + bi + 1, prefix + ai + 1)); bi++; }
        while (ai < aMidLen) { ops.Add(('+', aLines[prefix + ai], prefix + bi + 1, prefix + ai + 1)); ai++; }

        for (int s = 0; s < suffix; s++)
        {
            int bIdx = bLines.Length - suffix + s;
            int aIdx = aLines.Length - suffix + s;
            ops.Add((' ', bLines[bIdx], bIdx + 1, aIdx + 1));
        }

        return ops;
    }

    private static void AppendUnifiedHunks(
        StringBuilder sb,
        List<(char Kind, string Line, int OldLine, int NewLine)> ops,
        int context,
        int maxDiffLines)
    {
        int emitted = 0;
        int idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == ' ') { idx++; continue; }

            int hunkStart = Math.Max(0, idx - context);
            int hunkEnd = FindHunkEnd(ops, idx, context);

            if (emitted >= maxDiffLines)
            {
                sb.AppendLine("... (diff truncated)");
                break;
            }

            if (!EmitSingleHunk(sb, ops, hunkStart, hunkEnd, maxDiffLines, ref emitted)) return;
            idx = hunkEnd;
        }
    }

    private static int FindHunkEnd(List<(char Kind, string Line, int OldLine, int NewLine)> ops, int startIdx, int context)
    {
        int hunkEnd = startIdx;
        while (hunkEnd < ops.Count)
        {
            if (ops[hunkEnd].Kind != ' ') { hunkEnd++; continue; }

            int nextChange = hunkEnd;
            while (nextChange < ops.Count && ops[nextChange].Kind == ' ' && nextChange - hunkEnd <= context * 2)
            {
                nextChange++;
            }

            if (nextChange < ops.Count && ops[nextChange].Kind != ' ')
            {
                hunkEnd = nextChange + 1;
            }
            else
            {
                return Math.Min(ops.Count, hunkEnd + context);
            }
        }
        return hunkEnd;
    }

    private static bool EmitSingleHunk(
        StringBuilder sb,
        List<(char Kind, string Line, int OldLine, int NewLine)> ops,
        int hunkStart,
        int hunkEnd,
        int maxDiffLines,
        ref int emitted)
    {
        int oldStart = ops[hunkStart].OldLine;
        int newStart = ops[hunkStart].NewLine;
        int oldCount = 0;
        int newCount = 0;
        for (int k = hunkStart; k < hunkEnd; k++)
        {
            if (ops[k].Kind is ' ' or '-') oldCount++;
            if (ops[k].Kind is ' ' or '+') newCount++;
        }

        sb.AppendLine($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
        emitted++;

        for (int k = hunkStart; k < hunkEnd; k++)
        {
            if (emitted >= maxDiffLines)
            {
                sb.AppendLine("... (diff truncated)");
                return false;
            }

            var prefixChar = ops[k].Kind == ' ' ? "  " : $"{ops[k].Kind} ";
            sb.AppendLine(prefixChar + ops[k].Line);
            emitted++;
        }
        return true;
    }

    private sealed record LoadedMod(
        string ModId,
        string Side,
        bool IsTarget,
        IReadOnlyList<string> Dependencies,
        Dictionary<string, string> RegularJsonAssets,
        List<(string OtherModId, string RelPath, string Content)> CompatibilityJsonAssets,
        List<(string PatchFile, string Content)> PatchFiles);
}
