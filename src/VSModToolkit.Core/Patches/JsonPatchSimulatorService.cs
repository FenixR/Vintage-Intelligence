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

    public PatchSimulationReport SimulatePatches(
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

        void TryAddModSource(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path);
            if (full.Equals(fullTargetPath, StringComparison.OrdinalIgnoreCase)) return;

            if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var loaded = TryLoadModSafe(full);
                if (loaded is not null && !collected.ContainsKey(loaded.ModId))
                {
                    collected[loaded.ModId] = loaded;
                }
            }
            else if (Directory.Exists(full))
            {
                if (File.Exists(Path.Combine(full, "modinfo.json")) || Directory.Exists(Path.Combine(full, "assets")))
                {
                    var loaded = TryLoadModSafe(full);
                    if (loaded is not null && !collected.ContainsKey(loaded.ModId))
                    {
                        collected[loaded.ModId] = loaded;
                    }
                }
                else
                {
                    foreach (var zip in Directory.EnumerateFiles(full, "*.zip", SearchOption.TopDirectoryOnly))
                    {
                        var loaded = TryLoadModSafe(zip);
                        if (loaded is not null && !collected.ContainsKey(loaded.ModId))
                        {
                            collected[loaded.ModId] = loaded;
                        }
                    }

                    foreach (var sub in Directory.EnumerateDirectories(full))
                    {
                        if (!File.Exists(Path.Combine(sub, "modinfo.json")) && !Directory.Exists(Path.Combine(sub, "assets")))
                        {
                            continue;
                        }
                        var loaded = TryLoadModSafe(sub);
                        if (loaded is not null && !collected.ContainsKey(loaded.ModId))
                        {
                            collected[loaded.ModId] = loaded;
                        }
                    }
                }
            }
        }

        if (includeInstalledModpack)
        {
            foreach (var mp in profile.ModPaths)
            {
                TryAddModSource(mp);
            }
        }

        if (extraModPaths is not null)
        {
            foreach (var ep in extraModPaths)
            {
                TryAddModSource(ep);
            }
        }

        // 2. Filter side-incompatible modpack mods (matching ModLoader.cs), then sort by dependencies
        var eligibleMods = collected.Values
            .Where(m => m.IsTarget || IsModCompatibleWithSide(m.Side, normalizedSide))
            .ToList();
        var orderedMods = SortModsByDependencies(eligibleMods);
        var loadOrderIds = orderedMods.Select(m => m.ModId).ToList();

        var activeModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "game", "survival", "creative"
        };
        foreach (var id in loadOrderIds) activeModIds.Add(id);
        if (enabledModIds is not null)
        {
            foreach (var id in enabledModIds.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                activeModIds.Add(id.Trim());
            }
        }

        // 3. Build virtual asset overlay (regular assets + ExecuteOrder 0.04 ModCompatiblityUtil remapping)
        var overlayJsonAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in orderedMods)
        {
            foreach (var (assetKey, content) in mod.RegularJsonAssets)
            {
                overlayJsonAssets[assetKey] = content;
            }
        }

        // ModCompatiblityUtil (ExecuteOrder 0.04): assets/<anyDomain>/compatibility/<otherModId>/<relPath> -> <otherModId>:<relPath>
        var compatPatchesByMod = new Dictionary<string, List<(string PatchFile, string Content)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in orderedMods)
        {
            var remappedPatches = new List<(string PatchFile, string Content)>();
            foreach (var (otherModId, relPath, content) in mod.CompatibilityJsonAssets)
            {
                if (!activeModIds.Contains(otherModId))
                {
                    continue;
                }

                var remappedKey = $"{otherModId}:{relPath}";
                if (relPath.StartsWith("patches/", StringComparison.OrdinalIgnoreCase))
                {
                    remappedPatches.Add((remappedKey, content));
                }
                else
                {
                    overlayJsonAssets[remappedKey] = content;
                }
            }
            remappedPatches.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.PatchFile, b.PatchFile));
            compatPatchesByMod[mod.ModId] = remappedPatches;
        }

        // 4. Execute patches across mods in load order
        var liveDocs = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        var beforeSnapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modifiedByMods = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<PatchOutcomeEntry>();

        bool TryLoadAssetDoc(string assetKey, out JToken? token, out string? parseError)
        {
            parseError = null;
            if (liveDocs.TryGetValue(assetKey, out token))
            {
                return true;
            }

            string? raw = null;
            if (overlayJsonAssets.TryGetValue(assetKey, out var modRaw))
            {
                raw = modRaw;
            }
            else
            {
                try
                {
                    var read = _assetIndex.ReadAsset(profile, assetKey, sourceModId: "vanilla", startLine: 1, endLine: int.MaxValue);
                    raw = read.Content;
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
                liveDocs[assetKey] = token;
                beforeSnapshots[assetKey] = token.ToString(Formatting.Indented);
                return true;
            }
            catch (Exception ex)
            {
                parseError = ex.Message;
                token = null;
                return false;
            }
        }

        IReadOnlyList<string> ResolveTargetAssets(string fileSpec)
        {
            var trimmed = fileSpec.Trim().Replace('\\', '/');
            var hasDomain = trimmed.Contains(':');
            var domain = hasDomain ? trimmed[..trimmed.IndexOf(':')].ToLowerInvariant() : "game";
            var pathPart = (hasDomain ? trimmed[(trimmed.IndexOf(':') + 1)..] : trimmed).TrimStart('/');

            if (pathPart.EndsWith('*'))
            {
                var prefix = pathPart.TrimEnd('*');
                var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var k in overlayJsonAssets.Keys)
                {
                    if (k.StartsWith($"{domain}:{prefix}", StringComparison.OrdinalIgnoreCase) &&
                        k.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(k);
                    }
                }

                foreach (var fullAssetPath in _assetIndex.ListJsonAssetPathsByPrefix(profile, domain, prefix, sourceModId: "vanilla"))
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

        foreach (var mod in orderedMods)
        {
            var allPatchFiles = new List<(string PatchFile, string Content)>(mod.PatchFiles);
            if (compatPatchesByMod.TryGetValue(mod.ModId, out var compatPatches))
            {
                allPatchFiles.AddRange(compatPatches);
            }

            foreach (var (patchFile, rawContent) in allPatchFiles)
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
                    continue;
                }

                if (parsed is not JArray patchArray)
                {
                    if (mod.IsTarget)
                    {
                        entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, -1, "parse", "", "", PatchOutcomeStatus.OperationError, $"Patch file root must be a JSON array '[ {{ ... }} ]', got {parsed.Type}."));
                    }
                    continue;
                }

                for (int idx = 0; idx < patchArray.Count; idx++)
                {
                    if (patchArray[idx] is not JObject patchObj)
                    {
                        if (mod.IsTarget)
                        {
                            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, "", "", "", PatchOutcomeStatus.OperationError, $"Patch entry {idx} is not a JSON object."));
                        }
                        continue;
                    }

                    var patch = ParsePatchObject(patchObj);
                    if (!string.IsNullOrWhiteSpace(targetFilter) &&
                        !MatchesTargetFilter(patch.File, targetFilter))
                    {
                        continue;
                    }

                    if (!patch.Enabled)
                    {
                        if (mod.IsTarget)
                        {
                            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedDisabled, "Patch has enabled=false."));
                        }
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(patch.Side) &&
                        !patch.Side.Equals("Universal", StringComparison.OrdinalIgnoreCase) &&
                        !normalizedSide.Equals("Universal", StringComparison.OrdinalIgnoreCase) &&
                        !patch.Side.Equals(normalizedSide, StringComparison.OrdinalIgnoreCase))
                    {
                        if (mod.IsTarget)
                        {
                            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedSide, $"Patch side '{patch.Side}' skipped under simulated side '{normalizedSide}'."));
                        }
                        continue;
                    }

                    if (patch.Condition is not null)
                    {
                        if (!worldConfig.TryGetValue(patch.Condition.When, out var wcVal))
                        {
                            if (mod.IsTarget)
                            {
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedCondition, $"Unmet condition: worldConfig key '{patch.Condition.When}' not provided; pass worldConfigJson to test."));
                            }
                            continue;
                        }

                        if (patch.Condition.UseValue)
                        {
                            patch = patch with { Value = wcVal.DeepClone() };
                        }
                        else
                        {
                            var actualStr = wcVal.Type == JTokenType.Boolean
                                ? (wcVal.Value<bool>() ? "true" : "false")
                                : wcVal.ToString();
                            if (!string.Equals(patch.Condition.IsValue ?? "", actualStr, StringComparison.OrdinalIgnoreCase))
                            {
                                if (mod.IsTarget)
                                {
                                    entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedCondition, $"Unmet condition: '{patch.Condition.When}' is '{actualStr}', expected '{patch.Condition.IsValue}'."));
                                }
                                continue;
                            }
                        }
                    }

                    if (patch.DependsOn is { Count: > 0 })
                    {
                        var unmet = new List<string>();
                        foreach (var dep in patch.DependsOn)
                        {
                            var present = activeModIds.Contains(dep.ModId);
                            if (!(present ^ dep.Invert))
                            {
                                unmet.Add((dep.Invert ? "!" : "") + dep.ModId);
                            }
                        }

                        if (unmet.Count > 0)
                        {
                            if (mod.IsTarget)
                            {
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File ?? "", patch.Path, PatchOutcomeStatus.SkippedDependsOn, $"Unmet dependsOn: {string.Join(", ", unmet)}."));
                            }
                            continue;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(patch.File))
                    {
                        if (mod.IsTarget)
                        {
                            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, "", patch.Path, PatchOutcomeStatus.OperationError, "Missing target 'file' property."));
                        }
                        continue;
                    }

                    var targets = ResolveTargetAssets(patch.File);
                    if (targets.Count == 0)
                    {
                        if (mod.IsTarget)
                        {
                            entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, patch.File, patch.Path, PatchOutcomeStatus.TargetFileNotFound, $"No target assets matched '{patch.File}'."));
                        }
                        continue;
                    }

                    foreach (var targetAsset in targets)
                    {
                        if (!string.IsNullOrWhiteSpace(targetFilter) &&
                            !targetAsset.Contains(targetFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!TryLoadAssetDoc(targetAsset, out var doc, out var parseErr) || doc is null)
                        {
                            if (mod.IsTarget)
                            {
                                var status = parseErr is null ? PatchOutcomeStatus.TargetFileNotFound : PatchOutcomeStatus.OperationError;
                                var msg = parseErr is null
                                    ? $"Target asset '{targetAsset}' not found in vanilla or loaded mod assets."
                                    : $"Failed to parse target asset '{targetAsset}': {parseErr}";
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, status, msg));
                            }
                            continue;
                        }

                        try
                        {
                            TavisJsonPatchEngine.Apply(doc, patch);
                            if (!modifiedByMods.TryGetValue(targetAsset, out var modList))
                            {
                                modList = new List<string>();
                                modifiedByMods[targetAsset] = modList;
                            }
                            if (!modList.Contains(mod.ModId, StringComparer.OrdinalIgnoreCase))
                            {
                                modList.Add(mod.ModId);
                            }

                            if (mod.IsTarget)
                            {
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.Applied, "OK"));
                            }
                        }
                        catch (PatchPathNotFoundException ex)
                        {
                            if (mod.IsTarget)
                            {
                                var note = BuildEarlierModNote(targetAsset, mod.ModId, modifiedByMods);
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.InvalidPointerPath, ex.Message + note));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (mod.IsTarget)
                            {
                                var note = BuildEarlierModNote(targetAsset, mod.ModId, modifiedByMods);
                                entries.Add(new PatchOutcomeEntry(mod.ModId, patchFile, idx, patch.Op, targetAsset, patch.Path, PatchOutcomeStatus.OperationError, ex.Message + note));
                            }
                        }
                    }
                }
            }
        }

        // 5. Build before/after diffs for assets touched by target mod
        var diffs = new List<ModifiedAssetDiff>();
        foreach (var (assetKey, modsList) in modifiedByMods.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!modsList.Contains(targetMod.ModId, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var before = beforeSnapshots[assetKey];
            var after = liveDocs[assetKey].ToString(Formatting.Indented);
            diffs.Add(new ModifiedAssetDiff(assetKey, modsList, before, after, ComputeCompactDiff(assetKey, before, after)));
        }

        return new PatchSimulationReport(
            fullTargetPath,
            targetMod.ModId,
            profile.VersionId,
            normalizedSide,
            loadOrderIds,
            entries,
            diffs);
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
        }
        else if (Directory.Exists(fullPath))
        {
            var miPath = Path.Combine(fullPath, "modinfo.json");
            if (File.Exists(miPath))
            {
                modInfoRaw = File.ReadAllText(miPath, Encoding.UTF8);
            }

            var assetsDir = Path.Combine(fullPath, "assets");
            if (Directory.Exists(assetsDir))
            {
                foreach (var file in EnumerateJsonFiles(assetsDir))
                {
                    var rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                    ClassifyAsset(rel, File.ReadAllText(file, Encoding.UTF8), regular, compat, patches);
                }
            }
        }

        var fallbackId = Directory.Exists(fullPath)
            ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToLowerInvariant()
            : Path.GetFileNameWithoutExtension(fullPath).ToLowerInvariant();
        var (modId, modSide, deps) = ParseModInfoMeta(modInfoRaw, fallbackId);
        patches.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.PatchFile, b.PatchFile));
        return new LoadedMod(modId, modSide, isTarget, deps, regular, compat, patches);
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

        // Trim unchanged prefix and suffix before computing LCS on the middle slice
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

        int bMidLen = bLines.Length - prefix - suffix;
        int aMidLen = aLines.Length - prefix - suffix;
        const int maxDiffLines = 120;

        if (bMidLen == 0 && aMidLen == 0)
        {
            return sb.ToString().TrimEnd();
        }

        if ((long)bMidLen * aMidLen > 1_000_000)
        {
            int emittedFallback = 0;
            int max = Math.Max(bMidLen, aMidLen);
            for (int i = 0; i < max; i++)
            {
                var b = i < bMidLen ? bLines[prefix + i] : null;
                var a = i < aMidLen ? aLines[prefix + i] : null;
                if (string.Equals(b, a, StringComparison.Ordinal)) continue;
                if (emittedFallback >= maxDiffLines)
                {
                    sb.AppendLine("... (diff truncated)");
                    break;
                }
                if (b is not null) { sb.AppendLine($"- {b}"); emittedFallback++; }
                if (a is not null) { sb.AppendLine($"+ {a}"); emittedFallback++; }
            }
            return sb.ToString().TrimEnd();
        }

        // Standard LCS DP over the changed middle slice
        var lcs = new int[bMidLen + 1, aMidLen + 1];
        for (int i = bMidLen - 1; i >= 0; i--)
        {
            for (int j = aMidLen - 1; j >= 0; j--)
            {
                if (string.Equals(bLines[prefix + i], aLines[prefix + j], StringComparison.Ordinal))
                {
                    lcs[i, j] = lcs[i + 1, j + 1] + 1;
                }
                else
                {
                    lcs[i, j] = Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                }
            }
        }

        var ops = new List<(char Kind, string Line, int OldLine, int NewLine)>(bLines.Length + aLines.Length);
        for (int p = 0; p < prefix; p++)
        {
            ops.Add((' ', bLines[p], p + 1, p + 1));
        }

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
        while (bi < bMidLen)
        {
            ops.Add(('-', bLines[prefix + bi], prefix + bi + 1, prefix + ai + 1));
            bi++;
        }
        while (ai < aMidLen)
        {
            ops.Add(('+', aLines[prefix + ai], prefix + bi + 1, prefix + ai + 1));
            ai++;
        }

        for (int s = 0; s < suffix; s++)
        {
            int bIdx = bLines.Length - suffix + s;
            int aIdx = aLines.Length - suffix + s;
            ops.Add((' ', bLines[bIdx], bIdx + 1, aIdx + 1));
        }

        // Group changed operations into unified diff hunks with 2 lines of context
        const int context = 2;
        int emitted = 0;
        int idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == ' ')
            {
                idx++;
                continue;
            }

            int hunkStart = Math.Max(0, idx - context);
            int hunkEnd = idx;
            while (hunkEnd < ops.Count)
            {
                if (ops[hunkEnd].Kind != ' ')
                {
                    hunkEnd++;
                    continue;
                }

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
                    hunkEnd = Math.Min(ops.Count, hunkEnd + context);
                    break;
                }
            }

            int oldStart = ops[hunkStart].OldLine;
            int newStart = ops[hunkStart].NewLine;
            int oldCount = 0;
            int newCount = 0;
            for (int k = hunkStart; k < hunkEnd; k++)
            {
                if (ops[k].Kind is ' ' or '-') oldCount++;
                if (ops[k].Kind is ' ' or '+') newCount++;
            }

            if (emitted >= maxDiffLines)
            {
                sb.AppendLine("... (diff truncated)");
                break;
            }

            sb.AppendLine($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
            emitted++;

            for (int k = hunkStart; k < hunkEnd; k++)
            {
                if (emitted >= maxDiffLines)
                {
                    sb.AppendLine("... (diff truncated)");
                    return sb.ToString().TrimEnd();
                }

                var prefixChar = ops[k].Kind == ' ' ? "  " : $"{ops[k].Kind} ";
                sb.AppendLine(prefixChar + ops[k].Line);
                emitted++;
            }

            idx = hunkEnd;
        }

        return sb.ToString().TrimEnd();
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
