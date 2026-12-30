using System.Text;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Porting;

public sealed class VersionDiffService(
    InstallRegistryService registry,
    AssetIndexService assetIndex,
    ModPortingAuditor? portingAuditor = null)
{
    private const long MaxUnfilteredJsonBytes = 512 * 1024;
    private const int CompleteSnippetLimit = 4000;

    public VersionDiffReport DiffVersions(
        string? fromVersion = null,
        string? toVersion = null,
        string? modPath = null,
        string scope = "all",
        string? query = null,
        string? assemblyName = null,
        string? domain = null,
        string? category = null,
        bool breakingOnly = false,
        bool buildCode = false,
        int limit = 40)
    {
        limit = Math.Clamp(limit, 1, 200);
        var normalizedScope = NormalizeScope(scope);
        var (fromRequested, fromProfile, toRequested, toProfile, fallbackNotice) = ResolveVersionPair(fromVersion, toVersion, modPath);

        var runApi = ShouldRunScope(normalizedScope, "api", fromProfile, toProfile);
        var runAssets = ShouldRunScope(normalizedScope, "assets", fromProfile, toProfile);

        if (runApi || runAssets)
        {
            EnsureInstallIntact(fromProfile!);
            EnsureInstallIntact(toProfile!);
        }

        var apiResult = runApi
            ? RunApiDiff(fromProfile!, toProfile!, assemblyName, breakingOnly, query, limit)
            : ApiDiffOutcome.Empty;
        var assetResult = runAssets
            ? RunAssetDiff(fromProfile!, toProfile!, domain, category, query, limit)
            : AssetDiffOutcome.Empty;

        var suggestions = BuildSuggestionsIfEmpty(query, runApi, runAssets, apiResult, assetResult);
        var audit = RunModAuditIfRequested(modPath, fromProfile, toProfile, apiResult.ToSnapshot, buildCode, toRequested);
        var includeRules = normalizedScope == "rules"
            || (ModPortingAuditor.IsTarget123OrNewer(toProfile, toRequested) && (fallbackNotice is not null || !string.IsNullOrWhiteSpace(modPath)));

        return new VersionDiffReport(
            fromRequested, fromProfile?.VersionId, toRequested, toProfile?.VersionId,
            runApi, runAssets, fallbackNotice,
            apiResult.Total, apiResult.Breaking, apiResult.Displayed,
            assetResult.Total, assetResult.Added, assetResult.Removed, assetResult.SchemaChanged, assetResult.Displayed,
            suggestions, modPath, audit.ModId, audit.ModSide, audit.Findings,
            includeRules ? BuiltInMigrationRules.All122To123Rules : Array.Empty<StaticMigrationRule>());
    }

    private static bool ShouldRunScope(string normalizedScope, string target, VsInstallProfile? fromProfile, VsInstallProfile? toProfile) =>
        (normalizedScope == "all" || normalizedScope == target) && fromProfile is not null && toProfile is not null;

    private static void EnsureInstallIntact(VsInstallProfile profile)
    {
        var apiDll = Path.Combine(profile.GamePath, "VintagestoryAPI.dll");
        if (!File.Exists(apiDll))
        {
            throw new InvalidOperationException(
                $"Registered Vintage Story install '{profile.VersionId}' at '{profile.GamePath}' is missing 'VintagestoryAPI.dll'. " +
                "Reinstall it or re-register the correct folder with vs_register_install.");
        }
    }

    private static string NormalizeScope(string? scope)
    {
        var normalized = (scope ?? "all").Trim().ToLowerInvariant();
        if (normalized is not ("all" or "api" or "assets" or "rules"))
            throw new InvalidOperationException($"Invalid scope '{scope}'. Expected 'all', 'api', 'assets', or 'rules'.");
        return normalized;
    }

    private sealed record ApiDiffOutcome(
        IReadOnlyList<ApiDiffEntry> All,
        IReadOnlyList<ApiDiffEntry> Displayed,
        int Total,
        int Breaking,
        BinaryApiSnapshot? ToSnapshot)
    {
        public static readonly ApiDiffOutcome Empty = new([], [], 0, 0, null);
    }

    private sealed record AssetDiffOutcome(
        IReadOnlyList<AssetDiffEntry> AllUnfiltered,
        IReadOnlyList<AssetDiffEntry> Displayed,
        int Total,
        int Added,
        int Removed,
        int SchemaChanged)
    {
        public static readonly AssetDiffOutcome Empty = new([], [], 0, 0, 0, 0);
    }

    private static ApiDiffOutcome RunApiDiff(
        VsInstallProfile fromProfile,
        VsInstallProfile toProfile,
        string? assemblyName,
        bool breakingOnly,
        string? query,
        int limit)
    {
        var fromSnapshot = BinaryApiSnapshotBuilder.BuildForInstall(fromProfile);
        var toSnapshot = BinaryApiSnapshotBuilder.BuildForInstall(toProfile);
        var all = DiffSnapshots(fromSnapshot, toSnapshot);
        var filtered = FilterApiDiffs(all, assemblyName, breakingOnly, query);

        var ordered = string.IsNullOrWhiteSpace(query)
            ? filtered.OrderByDescending(d => d.IsBreaking)
            : filtered.OrderBy(d => GetApiQueryRank(d, query.Trim())).ThenByDescending(d => d.IsBreaking);

        var displayed = ordered
            .ThenBy(d => d.FullTypeName, StringComparer.Ordinal)
            .ThenBy(d => d.Kind)
            .Take(limit)
            .ToList();

        return new ApiDiffOutcome(all, displayed, filtered.Count, filtered.Count(d => d.IsBreaking), toSnapshot);
    }

    private static List<ApiDiffEntry> FilterApiDiffs(
        IReadOnlyList<ApiDiffEntry> all,
        string? assemblyName,
        bool breakingOnly,
        string? query)
    {
        IEnumerable<ApiDiffEntry> filtered = all;
        if (!string.IsNullOrWhiteSpace(assemblyName))
            filtered = filtered.Where(d => d.AssemblyName.Equals(assemblyName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (breakingOnly)
            filtered = filtered.Where(d => d.IsBreaking);
        if (!string.IsNullOrWhiteSpace(query))
            filtered = filtered.Where(d => ApiEntryMatchesQuery(d, query.Trim()));
        return filtered.ToList();
    }

    internal static bool ApiEntryMatchesQuery(ApiDiffEntry d, string q) =>
        d.FullTypeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (d.MemberSignature?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (d.BeforeDetail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (d.AfterDetail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);

    private AssetDiffOutcome RunAssetDiff(
        VsInstallProfile fromProfile,
        VsInstallProfile toProfile,
        string? domain,
        string? category,
        string? query,
        int limit)
    {
        var all = DiffVanillaAssets(fromProfile, toProfile, domain, category, query);
        var filtered = string.IsNullOrWhiteSpace(query)
            ? all
            : all.Where(a =>
                a.FullAssetPath.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (a.ChangeSummary?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        return new AssetDiffOutcome(
            all,
            filtered.Take(limit).ToList(),
            filtered.Count,
            filtered.Count(a => a.Kind == AssetDiffKind.AssetAdded),
            filtered.Count(a => a.Kind == AssetDiffKind.AssetRemoved),
            filtered.Count(a => a.Kind == AssetDiffKind.AssetSchemaChanged));
    }

    private static IReadOnlyList<string> BuildSuggestionsIfEmpty(
        string? query,
        bool runApi,
        bool runAssets,
        ApiDiffOutcome apiResult,
        AssetDiffOutcome assetResult)
    {
        if (string.IsNullOrWhiteSpace(query) || apiResult.Total > 0 || assetResult.Total > 0 || (!runApi && !runAssets))
            return [];

        var candidates = new List<string>();
        if (runApi)
            candidates.AddRange(apiResult.All.Select(a => a.FullTypeName).Distinct(StringComparer.Ordinal));
        if (runAssets)
            candidates.AddRange(assetResult.AllUnfiltered.Select(a => a.FullAssetPath).Distinct(StringComparer.OrdinalIgnoreCase));
        return FuzzySuggester.Suggest(query, candidates, 5);
    }

    private ModPortingAuditResult RunModAuditIfRequested(
        string? modPath,
        VsInstallProfile? fromProfile,
        VsInstallProfile? toProfile,
        BinaryApiSnapshot? toSnapshot,
        bool buildCode,
        string? toRequested)
    {
        if (string.IsNullOrWhiteSpace(modPath))
            return new ModPortingAuditResult(null, "Universal", []);

        var auditor = portingAuditor ?? new ModPortingAuditor(assetIndex);
        toSnapshot ??= toProfile is not null ? BinaryApiSnapshotBuilder.BuildForInstall(toProfile) : null;
        return auditor.AuditMod(modPath, fromProfile, toProfile, toSnapshot, buildCode, toRequested);
    }

    public static IReadOnlyList<ApiDiffEntry> DiffSnapshots(BinaryApiSnapshot from, BinaryApiSnapshot to)
    {
        var diffs = new List<ApiDiffEntry>();
        foreach (var (fullName, fromType) in from.TypesByFullName)
        {
            if (!to.TypesByFullName.TryGetValue(fullName, out var toType))
            {
                if (!to.HasTypeForwarder(fromType.AssemblyName, fullName))
                {
                    diffs.Add(new ApiDiffEntry(
                        ApiDiffKind.TypeRemoved, fromType.AssemblyName, fullName, null,
                        $"{fromType.Kind} : {fromType.BaseType}", null, IsBreaking: true));
                }
                continue;
            }
            DiffTypeHeader(fromType, toType, to, diffs);
            DiffTypeMembers(fromType, toType, diffs);
        }

        foreach (var (fullName, toType) in to.TypesByFullName)
        {
            if (from.TypesByFullName.ContainsKey(fullName)) continue;
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.TypeAdded, toType.AssemblyName, fullName, null, null,
                FormatTypeSignature(toType), IsBreaking: false));
        }

        return diffs;
    }

    private static string FormatTypeSignature(ApiTypeSnapshot type) =>
        $"{type.Kind}{(string.IsNullOrEmpty(type.BaseType) ? "" : $" : {type.BaseType}")}";

    public static string? SummarizeJsonSchemaDiff(string fromJsonText, string toJsonText)
    {
        if (!TryParsePair(fromJsonText, toJsonText, out var fromTok, out var toTok)) return null;

        if (fromTok is JArray fromArr && toTok is JArray toArr)
            return SummarizeArrayDiff(fromArr, toArr);

        if (fromTok is not JObject fromObj || toTok is not JObject toObj)
            return fromTok.Type != toTok.Type ? $"root type {fromTok.Type} -> {toTok.Type}" : null;

        return SummarizeObjectDiff(fromObj, toObj);
    }

    private static bool TryParsePair(string fromJsonText, string toJsonText, out JToken fromTok, out JToken toTok)
    {
        try
        {
            fromTok = RelaxedJsonParser.Parse(fromJsonText);
            toTok = RelaxedJsonParser.Parse(toJsonText);
            return true;
        }
        catch
        {
            fromTok = JValue.CreateNull();
            toTok = JValue.CreateNull();
            return false;
        }
    }

    private static string? SummarizeArrayDiff(JArray fromArr, JArray toArr)
    {
        if (JToken.DeepEquals(fromArr, toArr)) return null;
        return fromArr.Count != toArr.Count
            ? $"array items: {fromArr.Count} -> {toArr.Count}"
            : $"array content modified ({toArr.Count} items)";
    }

    private static string? SummarizeObjectDiff(JObject fromObj, JObject toObj)
    {
        var fromKeys = ToCaseInsensitiveMap(fromObj);
        var toKeys = ToCaseInsensitiveMap(toObj);
        var parts = new List<string>();

        AddKeyDiffPart(parts, "-keys", fromKeys.Keys.Where(k => !toKeys.ContainsKey(k)), fromKeys);
        AddKeyDiffPart(parts, "+keys", toKeys.Keys.Where(k => !fromKeys.ContainsKey(k)), toKeys);
        CompareStringMarker(fromKeys, toKeys, "class", parts);
        CompareStringMarker(fromKeys, toKeys, "entityClass", parts);
        CompareStringMarker(fromKeys, toKeys, "$type", parts);
        CompareMarkerSet(fromKeys, toKeys, parts, "behaviors", ExtractBehaviorNames);
        CompareMarkerSet(fromKeys, toKeys, parts, "variantgroups", ExtractCodeSet);
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static Dictionary<string, JToken> ToCaseInsensitiveMap(JObject obj)
    {
        var map = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.Properties()) map[p.Name] = p.Value;
        return map;
    }

    private static void AddKeyDiffPart(List<string> parts, string label, IEnumerable<string> keys, Dictionary<string, JToken> source)
    {
        var ordered = keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (ordered.Count == 0) return;
        var preview = string.Join(", ", ordered.Take(6).Select(k => FormatKeyPreview(k, source[k])));
        parts.Add($"{label}: {preview}{(ordered.Count > 6 ? $" (+{ordered.Count - 6} more)" : "")}");
    }

    private (string? FromReq, VsInstallProfile? FromProfile, string? ToReq, VsInstallProfile? ToProfile, string? FallbackNotice)
        ResolveVersionPair(string? fromVersion, string? toVersion, string? modPath)
    {
        var registered = registry.ListInstalls();
        var missing = new List<string>();

        var toProfile = TryResolveInstallSafe(toVersion);
        var toReq = toVersion ?? toProfile?.VersionId ?? "1.23.0";
        if (toProfile is null) missing.Add(toReq);

        var (fromReq, fromProfile) = ResolveFromProfile(fromVersion, modPath, toProfile, registered, missing);
        var notice = missing.Count > 0 ? BuildFallbackNotice(missing, registered, toProfile, modPath) : null;
        return (fromReq, fromProfile, toReq, toProfile, notice);
    }

    private (string? FromReq, VsInstallProfile? FromProfile) ResolveFromProfile(
        string? fromVersion,
        string? modPath,
        VsInstallProfile? toProfile,
        IReadOnlyList<VsInstallProfile> registered,
        List<string> missing)
    {
        if (!string.IsNullOrWhiteSpace(fromVersion))
            return ResolveExplicitFrom(fromVersion.Trim(), missing);

        if (string.IsNullOrWhiteSpace(modPath) && toProfile is not null)
        {
            var older = registered
                .Where(i => !i.VersionId.Equals(toProfile.VersionId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => i.VersionId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (older is not null) return (older.VersionId, older);
        }

        return ResolveExplicitFrom("1.22.8", missing);
    }

    private (string? FromReq, VsInstallProfile? FromProfile) ResolveExplicitFrom(string version, List<string> missing)
    {
        var profile = TryResolveInstallSafe(version);
        if (profile is null) missing.Add(version);
        return (version, profile);
    }

    private static string BuildFallbackNotice(
        List<string> missing,
        IReadOnlyList<VsInstallProfile> registered,
        VsInstallProfile? toProfile,
        string? modPath)
    {
        var registeredList = registered.Count == 0
            ? "none"
            : string.Join(", ", registered.Select(i => string.IsNullOrWhiteSpace(i.Alias) ? i.VersionId : $"{i.VersionId} ({i.Alias})"));
        var suffix = toProfile is not null && !string.IsNullOrWhiteSpace(modPath)
            ? $" + live target-install checks against {toProfile.VersionId}."
            : ".";
        return $"BR-09 Fallback: Version(s) [{string.Join(", ", missing.Distinct(StringComparer.OrdinalIgnoreCase))}] not registered locally (registered: {registeredList}). " +
               "Live two-install binary/asset diff awaits vs_register_install; applying built-in static 1.22.8 <-> 1.23.0 migration rules" + suffix;
    }

    private VsInstallProfile? TryResolveInstallSafe(string? versionOrAlias) =>
        registry.TryResolveInstall(versionOrAlias);

    private static void DiffTypeHeader(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, BinaryApiSnapshot toSnapshot, List<ApiDiffEntry> diffs)
    {
        var changes = new List<string>();
        var breaking = false;

        if (!string.Equals(fromType.AssemblyName, toType.AssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            var forwarded = toSnapshot.HasTypeForwarder(fromType.AssemblyName, toType.FullTypeName);
            changes.Add($"moved assembly {fromType.AssemblyName} -> {toType.AssemblyName} ({(forwarded ? "forwarded" : "no [TypeForwardedTo]")})");
            breaking |= !forwarded;
        }
        if (!string.Equals(fromType.Kind, toType.Kind, StringComparison.Ordinal))
        {
            changes.Add($"kind {fromType.Kind} -> {toType.Kind}");
            breaking = true;
        }
        if (!string.Equals(fromType.BaseType, toType.BaseType, StringComparison.Ordinal))
        {
            changes.Add($"base {fromType.BaseType} -> {toType.BaseType}");
            breaking = true;
        }
        breaking |= AppendModifierChanges(fromType, toType, changes);
        breaking |= AppendRemovedInterfaces(fromType, toType, changes);
        breaking |= AppendNewObsoleteTag(fromType.Obsolete, toType.Obsolete, changes);

        if (changes.Count > 0)
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.TypeChanged, toType.AssemblyName, toType.FullTypeName, null,
                FormatTypeSignature(fromType), string.Join("; ", changes), breaking));
        }
    }

    private static bool AppendModifierChanges(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, List<string> changes)
    {
        if (toType.Kind != "class") return false;
        var sealedNow = !fromType.IsSealed && toType.IsSealed;
        var abstractNow = !fromType.IsAbstract && toType.IsAbstract;
        if (sealedNow) changes.Add("sealed");
        if (abstractNow) changes.Add("made abstract");
        return sealedNow || abstractNow;
    }

    private static bool AppendRemovedInterfaces(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, List<string> changes)
    {
        var removed = fromType.Interfaces.Except(toType.Interfaces, StringComparer.Ordinal).ToList();
        if (removed.Count == 0) return false;
        changes.Add($"removed interfaces: {string.Join(", ", removed)}");
        return true;
    }

    private static bool AppendNewObsoleteTag(ObsoleteInfo? fromObs, ObsoleteInfo? toObs, List<string> changes)
    {
        if (!IsNewlyObsolete(fromObs, toObs)) return false;
        changes.Add(FormatObsoleteTag(toObs!));
        return toObs!.IsError;
    }

    private static bool IsNewlyObsolete(ObsoleteInfo? fromObs, ObsoleteInfo? toObs) =>
        toObs is not null && (fromObs is null || (!fromObs.IsError && toObs.IsError));

    private static string FormatObsoleteTag(ObsoleteInfo obs)
    {
        var errTag = obs.IsError ? " (error: true)" : "";
        var msgTag = string.IsNullOrWhiteSpace(obs.Message) ? "" : $": \"{obs.Message}\"";
        return $"[Obsolete{errTag}{msgTag}]";
    }

    private static void DiffTypeMembers(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, List<ApiDiffEntry> diffs)
    {
        var fromMap = IndexMembersByKey(fromType.Members);
        var toMap = IndexMembersByKey(toType.Members);
        var removed = new List<ApiMemberSnapshot>();

        foreach (var (key, fm) in fromMap)
        {
            if (!toMap.TryGetValue(key, out var tm))
            {
                removed.Add(fm);
                continue;
            }
            DiffMatchedMember(toType, fm, tm, diffs);
        }

        var added = toMap.Where(kv => !fromMap.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
        EmitPairedAndUnpairedMembers(fromType, toType, removed, added, diffs);
    }

    private static Dictionary<string, ApiMemberSnapshot> IndexMembersByKey(IReadOnlyList<ApiMemberSnapshot> members) =>
        members.GroupBy(m => m.CanonicalKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private static void DiffMatchedMember(ApiTypeSnapshot toType, ApiMemberSnapshot fm, ApiMemberSnapshot tm, List<ApiDiffEntry> diffs)
    {
        var (notes, isBreaking) = CompareMemberSignatures(fm, tm);
        if (notes.Count > 0)
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.MemberChanged, toType.AssemblyName, toType.FullTypeName,
                tm.Signature, fm.Signature, string.Join("; ", notes), isBreaking));
        }
        if (IsNewlyObsolete(fm.Obsolete, tm.Obsolete))
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.MemberObsoleted, toType.AssemblyName, toType.FullTypeName,
                tm.Signature, fm.Signature, FormatObsoleteTag(tm.Obsolete!), IsBreaking: tm.Obsolete!.IsError));
        }
    }

    internal static (List<string> Notes, bool IsBreaking) CompareMemberSignatures(ApiMemberSnapshot fm, ApiMemberSnapshot tm)
    {
        var notes = new List<string>();
        var breaking = false;
        if (!string.Equals(fm.ReturnOrFieldType, tm.ReturnOrFieldType, StringComparison.Ordinal))
        {
            notes.Add($"type {fm.ReturnOrFieldType} -> {tm.ReturnOrFieldType}");
            breaking = true;
        }
        if (fm.IsStatic != tm.IsStatic)
        {
            notes.Add(tm.IsStatic ? "instance -> static" : "static -> instance");
            breaking = true;
        }
        if (fm.IsVirtual && !tm.IsVirtual)
        {
            notes.Add("virtual removed");
            breaking = true;
        }
        if (fm.MemberKind == "property" && tm.MemberKind == "property")
            breaking |= ComparePropertyAccessors(fm, tm, notes);
        return (notes, breaking);
    }

    private static bool ComparePropertyAccessors(ApiMemberSnapshot fm, ApiMemberSnapshot tm, List<string> notes)
    {
        var breaking = false;
        if (fm.HasGetter && !tm.HasGetter) { notes.Add("getter removed"); breaking = true; }
        if (fm.HasSetter && !tm.HasSetter) { notes.Add("setter removed"); breaking = true; }
        if (!fm.HasGetter && tm.HasGetter) notes.Add("getter added");
        if (!fm.HasSetter && tm.HasSetter) notes.Add("setter added");
        return breaking;
    }

    private static void EmitPairedAndUnpairedMembers(
        ApiTypeSnapshot fromType,
        ApiTypeSnapshot toType,
        List<ApiMemberSnapshot> removed,
        List<ApiMemberSnapshot> added,
        List<ApiDiffEntry> diffs)
    {
        var pairedRemoved = new HashSet<string>(StringComparer.Ordinal);
        var pairedAdded = new HashSet<string>(StringComparer.Ordinal);
        var removedByName = removed.GroupBy(m => (m.MemberKind, m.Name)).ToDictionary(g => g.Key, g => g.ToList());
        var addedByName = added.GroupBy(m => (m.MemberKind, m.Name)).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (groupKey, remList) in removedByName)
        {
            if (remList.Count != 1 || !addedByName.TryGetValue(groupKey, out var addList) || addList.Count != 1) continue;
            var (fm, tm) = (remList[0], addList[0]);
            pairedRemoved.Add(fm.CanonicalKey);
            pairedAdded.Add(tm.CanonicalKey);
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.MemberChanged, toType.AssemblyName, toType.FullTypeName,
                tm.Signature, fm.Signature, tm.Signature, IsBreaking: true));
        }

        foreach (var fm in removed.Where(m => !pairedRemoved.Contains(m.CanonicalKey)))
            diffs.Add(new ApiDiffEntry(ApiDiffKind.MemberRemoved, fromType.AssemblyName, fromType.FullTypeName, fm.Signature, fm.Signature, null, IsBreaking: true));
        foreach (var tm in added.Where(m => !pairedAdded.Contains(m.CanonicalKey)))
            diffs.Add(new ApiDiffEntry(ApiDiffKind.MemberAdded, toType.AssemblyName, toType.FullTypeName, tm.Signature, null, tm.Signature, IsBreaking: false));
    }

    internal static int GetApiQueryRank(ApiDiffEntry entry, string query)
    {
        if (entry.FullTypeName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        var sep = Math.Max(entry.FullTypeName.LastIndexOf('.'), entry.FullTypeName.LastIndexOf('+'));
        var shortName = sep >= 0 ? entry.FullTypeName[(sep + 1)..] : entry.FullTypeName;
        if (shortName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        return entry.FullTypeName.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    private IReadOnlyList<AssetDiffEntry> DiffVanillaAssets(
        VsInstallProfile fromProfile,
        VsInstallProfile toProfile,
        string? domainFilter,
        string? categoryFilter,
        string? queryFilter)
    {
        var fromAssets = assetIndex.LoadVanillaAssetsForDiff(fromProfile, domainFilter, categoryFilter);
        var toAssets = assetIndex.LoadVanillaAssetsForDiff(toProfile, domainFilter, categoryFilter);
        var ctx = new AssetDiffContext(
            IsNarrowed: !string.IsNullOrWhiteSpace(domainFilter) || !string.IsNullOrWhiteSpace(categoryFilter) || !string.IsNullOrWhiteSpace(queryFilter),
            IncludeLang: string.Equals(categoryFilter?.Trim(), "lang", StringComparison.OrdinalIgnoreCase),
            HasCategoryFilter: !string.IsNullOrWhiteSpace(categoryFilter),
            TrimmedQuery: string.IsNullOrWhiteSpace(queryFilter) ? null : queryFilter.Trim());

        var diffs = new List<AssetDiffEntry>();
        foreach (var (fullPath, fromInfo) in fromAssets)
        {
            var entry = DiffSingleVanillaAsset(fullPath, fromInfo, toAssets, ctx);
            if (entry is not null) diffs.Add(entry);
        }

        foreach (var (fullPath, toInfo) in toAssets)
        {
            if (!fromAssets.ContainsKey(fullPath))
                diffs.Add(new AssetDiffEntry(AssetDiffKind.AssetAdded, fullPath, toInfo.Domain, toInfo.Category, null));
        }

        return diffs.OrderBy(a => a.Kind).ThenBy(a => a.FullAssetPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal sealed record AssetDiffContext(bool IsNarrowed, bool IncludeLang, bool HasCategoryFilter, string? TrimmedQuery);

    private static AssetDiffEntry? DiffSingleVanillaAsset(
        string fullPath,
        VanillaAssetDiffRow fromInfo,
        IReadOnlyDictionary<string, VanillaAssetDiffRow> toAssets,
        AssetDiffContext ctx)
    {
        if (!toAssets.TryGetValue(fullPath, out var toInfo))
            return new AssetDiffEntry(AssetDiffKind.AssetRemoved, fullPath, fromInfo.Domain, fromInfo.Category, null);

        if (!fromInfo.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) return null;
        if (!ctx.IncludeLang && fromInfo.Category.Equals("lang", StringComparison.OrdinalIgnoreCase)) return null;

        if (IsCompleteSnippet(fromInfo.Snippet) && IsCompleteSnippet(toInfo.Snippet))
            return DiffSnippetPair(fullPath, toInfo, fromInfo.Snippet, toInfo.Snippet);

        return DiffDiskAssetPair(fullPath, fromInfo, toInfo, ctx);
    }

    private static bool IsCompleteSnippet(string snippet) =>
        snippet.Length > 0 && snippet.Length < CompleteSnippetLimit;

    private static AssetDiffEntry? DiffSnippetPair(string fullPath, VanillaAssetDiffRow toInfo, string fromSnippet, string toSnippet)
    {
        if (string.Equals(fromSnippet, toSnippet, StringComparison.Ordinal)) return null;
        var summary = SummarizeJsonSchemaDiff(fromSnippet, toSnippet);
        return string.IsNullOrWhiteSpace(summary)
            ? null
            : new AssetDiffEntry(AssetDiffKind.AssetSchemaChanged, fullPath, toInfo.Domain, toInfo.Category, summary);
    }

    internal static AssetDiffEntry? DiffDiskAssetPair(
        string fullPath,
        VanillaAssetDiffRow fromInfo,
        VanillaAssetDiffRow toInfo,
        AssetDiffContext ctx)
    {
        if (ShouldSkipLargeDiskAsset(fullPath, fromInfo, toInfo, ctx)) return null;
        if (!File.Exists(fromInfo.OriginPath) || !File.Exists(toInfo.OriginPath)) return null;
        if (AreFilesByteIdentical(fromInfo.OriginPath, toInfo.OriginPath, fromInfo.SizeBytes, toInfo.SizeBytes)) return null;

        try
        {
            var summary = SummarizeJsonSchemaDiff(
                File.ReadAllText(fromInfo.OriginPath, Encoding.UTF8),
                File.ReadAllText(toInfo.OriginPath, Encoding.UTF8));
            return string.IsNullOrWhiteSpace(summary)
                ? null
                : new AssetDiffEntry(AssetDiffKind.AssetSchemaChanged, fullPath, toInfo.Domain, toInfo.Category, summary);
        }
        catch
        {
            return null;
        }
    }

    internal static bool ShouldSkipLargeDiskAsset(
        string fullPath,
        VanillaAssetDiffRow fromInfo,
        VanillaAssetDiffRow toInfo,
        AssetDiffContext ctx)
    {
        var isBulk = fromInfo.Category.Equals("shapes", StringComparison.OrdinalIgnoreCase) ||
                     fromInfo.Category.Equals("worldgen", StringComparison.OrdinalIgnoreCase);
        if (!ctx.HasCategoryFilter && isBulk && (ctx.TrimmedQuery is null || !fullPath.Contains(ctx.TrimmedQuery, StringComparison.OrdinalIgnoreCase)))
            return true;
        return !ctx.IsNarrowed && (fromInfo.SizeBytes > MaxUnfilteredJsonBytes || toInfo.SizeBytes > MaxUnfilteredJsonBytes);
    }

    private static bool AreFilesByteIdentical(string pathA, string pathB, long sizeA, long sizeB)
    {
        if (sizeA != sizeB) return false;
        return File.ReadAllBytes(pathA).AsSpan().SequenceEqual(File.ReadAllBytes(pathB));
    }

    private static string FormatKeyPreview(string key, JToken value)
    {
        if (value is JValue { Type: JTokenType.String } sv)
        {
            var s = sv.Value<string>() ?? "";
            return s.Length <= 32 ? $"{key} (\"{s}\")" : key;
        }
        if (key.Equals("behaviors", StringComparison.OrdinalIgnoreCase) && value is JArray arr)
        {
            var names = ExtractBehaviorNames(arr);
            return names.Count > 0 ? $"{key} ([{string.Join(", ", names.Take(4))}])" : key;
        }
        return key;
    }

    private static void CompareStringMarker(Dictionary<string, JToken> fromKeys, Dictionary<string, JToken> toKeys, string key, List<string> parts)
    {
        if (!fromKeys.TryGetValue(key, out var fv) || !toKeys.TryGetValue(key, out var tv)) return;
        var fs = fv.Type == JTokenType.String ? fv.Value<string>() : null;
        var ts = tv.Type == JTokenType.String ? tv.Value<string>() : null;
        if (!string.Equals(fs, ts, StringComparison.Ordinal))
            parts.Add($"{key}: \"{fs}\" -> \"{ts}\"");
    }

    private static void CompareMarkerSet(
        Dictionary<string, JToken> fromKeys,
        Dictionary<string, JToken> toKeys,
        List<string> parts,
        string key,
        Func<JArray, IEnumerable<string>> extractor)
    {
        if (!TryGetArrayPair(fromKeys, toKeys, key, out var fa, out var ta)) return;
        AppendSetDiff(parts, key, extractor(fa), extractor(ta));
    }

    private static bool TryGetArrayPair(Dictionary<string, JToken> fromKeys, Dictionary<string, JToken> toKeys, string key, out JArray fa, out JArray ta)
    {
        if (fromKeys.TryGetValue(key, out var fv) && toKeys.TryGetValue(key, out var tv) && fv is JArray a && tv is JArray b)
        {
            fa = a;
            ta = b;
            return true;
        }
        fa = [];
        ta = [];
        return false;
    }

    internal static void AppendSetDiff(List<string> parts, string label, IEnumerable<string> fromSet, IEnumerable<string> toSet)
    {
        var f = fromSet.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var t = toSet.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rem = f.Except(t, StringComparer.OrdinalIgnoreCase).ToList();
        var add = t.Except(f, StringComparer.OrdinalIgnoreCase).ToList();
        if (rem.Count > 0) parts.Add($"-{label}: [{string.Join(", ", rem)}]");
        if (add.Count > 0) parts.Add($"+{label}: [{string.Join(", ", add)}]");
    }

    private static IEnumerable<string> ExtractCodeSet(JArray arr) =>
        arr.OfType<JObject>()
            .Select(o => o.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!);

    private static List<string> ExtractBehaviorNames(JArray arr) =>
        arr.OfType<JObject>()
            .Select(o => o.Properties()
                .FirstOrDefault(p => p.Name.Equals("name", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                ?.Value?.ToString())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();
}
