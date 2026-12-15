using System.Text;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.Porting;

public sealed class VersionDiffService
{
    private const long MaxUnfilteredJsonBytes = 512 * 1024;

    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly ModPortingAuditor? _portingAuditor;

    public VersionDiffService(
        InstallRegistryService registry,
        AssetIndexService assetIndex,
        ModPortingAuditor? portingAuditor = null)
    {
        _registry = registry;
        _assetIndex = assetIndex;
        _portingAuditor = portingAuditor;
    }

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
        var normalizedScope = (scope ?? "all").Trim().ToLowerInvariant();
        if (normalizedScope is not ("all" or "api" or "assets" or "rules"))
        {
            throw new InvalidOperationException($"Invalid scope '{scope}'. Expected 'all', 'api', 'assets', or 'rules'.");
        }

        var (fromRequested, fromProfile, toRequested, toProfile, fallbackNotice) = ResolveVersionPair(fromVersion, toVersion, modPath);

        var runApi = normalizedScope is "all" or "api" && fromProfile is not null && toProfile is not null;
        var runAssets = normalizedScope is "all" or "assets" && fromProfile is not null && toProfile is not null;

        IReadOnlyList<ApiDiffEntry> allApiChanges = Array.Empty<ApiDiffEntry>();
        IReadOnlyList<ApiDiffEntry> displayedApiChanges = Array.Empty<ApiDiffEntry>();
        int totalApiChanges = 0;
        int breakingApiChanges = 0;

        BinaryApiSnapshot? fromSnapshot = null;
        BinaryApiSnapshot? toSnapshot = null;

        if (runApi)
        {
            fromSnapshot = BinaryApiSnapshotBuilder.BuildForInstall(fromProfile!);
            toSnapshot = BinaryApiSnapshotBuilder.BuildForInstall(toProfile!);
            allApiChanges = DiffSnapshots(fromSnapshot, toSnapshot);

            IEnumerable<ApiDiffEntry> filteredApi = allApiChanges;
            if (!string.IsNullOrWhiteSpace(assemblyName))
            {
                var asmFilter = assemblyName.Trim();
                filteredApi = filteredApi.Where(d => d.AssemblyName.Equals(asmFilter, StringComparison.OrdinalIgnoreCase));
            }
            if (breakingOnly)
            {
                filteredApi = filteredApi.Where(d => d.IsBreaking);
            }
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                filteredApi = filteredApi.Where(d =>
                    d.FullTypeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (d.MemberSignature?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (d.BeforeDetail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (d.AfterDetail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var filteredList = filteredApi.ToList();
            totalApiChanges = filteredList.Count;
            breakingApiChanges = filteredList.Count(d => d.IsBreaking);
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                displayedApiChanges = filteredList
                    .OrderBy(d => GetApiQueryRank(d, q))
                    .ThenByDescending(d => d.IsBreaking)
                    .ThenBy(d => d.FullTypeName, StringComparer.Ordinal)
                    .ThenBy(d => d.Kind)
                    .Take(limit)
                    .ToList();
            }
            else
            {
                displayedApiChanges = filteredList
                    .OrderByDescending(d => d.IsBreaking)
                    .ThenBy(d => d.FullTypeName, StringComparer.Ordinal)
                    .ThenBy(d => d.Kind)
                    .Take(limit)
                    .ToList();
            }
        }

        IReadOnlyList<AssetDiffEntry> allUnfilteredAssets = Array.Empty<AssetDiffEntry>();
        IReadOnlyList<AssetDiffEntry> displayedAssetChanges = Array.Empty<AssetDiffEntry>();
        int totalAssetChanges = 0;
        int totalAssetAdded = 0;
        int totalAssetRemoved = 0;
        int totalAssetSchemaChanged = 0;

        if (runAssets)
        {
            allUnfilteredAssets = DiffVanillaAssets(fromProfile!, toProfile!, domain, category, query);
            var filteredAssets = string.IsNullOrWhiteSpace(query)
                ? allUnfilteredAssets
                : allUnfilteredAssets.Where(a =>
                    a.FullAssetPath.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    (a.ChangeSummary?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ?? false))
                  .ToList();

            totalAssetChanges = filteredAssets.Count;
            totalAssetAdded = filteredAssets.Count(a => a.Kind == AssetDiffKind.AssetAdded);
            totalAssetRemoved = filteredAssets.Count(a => a.Kind == AssetDiffKind.AssetRemoved);
            totalAssetSchemaChanged = filteredAssets.Count(a => a.Kind == AssetDiffKind.AssetSchemaChanged);
            displayedAssetChanges = filteredAssets.Take(limit).ToList();
        }

        // BR-03: nearest fuzzy suggestions when a query yields 0 matches
        var suggestions = Array.Empty<string>() as IReadOnlyList<string>;
        if (!string.IsNullOrWhiteSpace(query) && totalApiChanges == 0 && totalAssetChanges == 0 && (runApi || runAssets))
        {
            var candidates = new List<string>();
            if (runApi)
            {
                candidates.AddRange(allApiChanges.Select(a => a.FullTypeName).Distinct(StringComparer.Ordinal));
            }
            if (runAssets)
            {
                candidates.AddRange(allUnfilteredAssets.Select(a => a.FullAssetPath).Distinct(StringComparer.OrdinalIgnoreCase));
            }
            suggestions = FuzzySuggester.Suggest(query, candidates, 5);
        }

        // Task #12: Mod porting audit when modPath is supplied
        string? auditedModId = null;
        string? auditedModSide = null;
        IReadOnlyList<PortingFinding> portingFindings = Array.Empty<PortingFinding>();
        if (!string.IsNullOrWhiteSpace(modPath))
        {
            var auditor = _portingAuditor ?? new ModPortingAuditor(_assetIndex);
            toSnapshot ??= toProfile is not null ? BinaryApiSnapshotBuilder.BuildForInstall(toProfile) : null;
            var audit = auditor.AuditMod(modPath, fromProfile, toProfile, toSnapshot, buildCode, toRequested);
            auditedModId = audit.ModId;
            auditedModSide = audit.ModSide;
            portingFindings = audit.Findings;
        }

        var isTarget123 = ModPortingAuditor.IsTarget123OrNewer(toProfile, toRequested);
        var includeRules = normalizedScope == "rules"
            || (isTarget123 && (fallbackNotice is not null || !string.IsNullOrWhiteSpace(modPath)));

        return new VersionDiffReport(
            fromRequested,
            fromProfile?.VersionId,
            toRequested,
            toProfile?.VersionId,
            runApi,
            runAssets,
            fallbackNotice,
            totalApiChanges,
            breakingApiChanges,
            displayedApiChanges,
            totalAssetChanges,
            totalAssetAdded,
            totalAssetRemoved,
            totalAssetSchemaChanged,
            displayedAssetChanges,
            suggestions,
            modPath,
            auditedModId,
            auditedModSide,
            portingFindings,
            includeRules ? BuiltInMigrationRules.All122To123Rules : Array.Empty<StaticMigrationRule>());
    }

    public static IReadOnlyList<ApiDiffEntry> DiffSnapshots(BinaryApiSnapshot from, BinaryApiSnapshot to)
    {
        var diffs = new List<ApiDiffEntry>();

        foreach (var (fullName, fromType) in from.TypesByFullName)
        {
            if (!to.TypesByFullName.TryGetValue(fullName, out var toType))
            {
                // If forwarded to another assembly from fromType.AssemblyName, don't treat as removed
                if (to.HasTypeForwarder(fromType.AssemblyName, fullName))
                {
                    continue;
                }

                diffs.Add(new ApiDiffEntry(
                    ApiDiffKind.TypeRemoved,
                    fromType.AssemblyName,
                    fullName,
                    null,
                    $"{fromType.Kind} : {fromType.BaseType}",
                    null,
                    IsBreaking: true));
                continue;
            }

            DiffTypeHeader(fromType, toType, to, diffs);
            DiffTypeMembers(fromType, toType, diffs);
        }

        foreach (var (fullName, toType) in to.TypesByFullName)
        {
            if (from.TypesByFullName.ContainsKey(fullName)) continue;

            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.TypeAdded,
                toType.AssemblyName,
                fullName,
                null,
                null,
                $"{toType.Kind}{(string.IsNullOrEmpty(toType.BaseType) ? "" : $" : {toType.BaseType}")}",
                IsBreaking: false));
        }

        return diffs;
    }

    public static string? SummarizeJsonSchemaDiff(string fromJsonText, string toJsonText)
    {
        JToken fromTok;
        JToken toTok;
        try
        {
            fromTok = RelaxedJsonParser.Parse(fromJsonText);
            toTok = RelaxedJsonParser.Parse(toJsonText);
        }
        catch
        {
            return null;
        }

        if (fromTok is JArray fromArr && toTok is JArray toArr)
        {
            if (JToken.DeepEquals(fromArr, toArr)) return null;
            return fromArr.Count != toArr.Count
                ? $"array items: {fromArr.Count} -> {toArr.Count}"
                : $"array content modified ({toArr.Count} items)";
        }

        if (fromTok is not JObject fromObj || toTok is not JObject toObj)
        {
            return fromTok.Type != toTok.Type ? $"root type {fromTok.Type} -> {toTok.Type}" : null;
        }

        var parts = new List<string>();
        var fromKeys = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in fromObj.Properties()) fromKeys[p.Name] = p.Value;
        var toKeys = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in toObj.Properties()) toKeys[p.Name] = p.Value;

        var removedKeys = fromKeys.Keys.Where(k => !toKeys.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var addedKeys = toKeys.Keys.Where(k => !fromKeys.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        if (removedKeys.Count > 0)
        {
            var preview = string.Join(", ", removedKeys.Take(6).Select(k => FormatKeyPreview(k, fromKeys[k])));
            parts.Add($"-keys: {preview}{(removedKeys.Count > 6 ? $" (+{removedKeys.Count - 6} more)" : "")}");
        }

        if (addedKeys.Count > 0)
        {
            var preview = string.Join(", ", addedKeys.Take(6).Select(k => FormatKeyPreview(k, toKeys[k])));
            parts.Add($"+keys: {preview}{(addedKeys.Count > 6 ? $" (+{addedKeys.Count - 6} more)" : "")}");
        }

        CompareStringMarker(fromKeys, toKeys, "class", parts);
        CompareStringMarker(fromKeys, toKeys, "entityClass", parts);
        CompareStringMarker(fromKeys, toKeys, "$type", parts);
        CompareBehaviorsMarker(fromKeys, toKeys, parts);
        CompareVariantGroupsMarker(fromKeys, toKeys, parts);

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private (string? FromReq, VsInstallProfile? FromProfile, string? ToReq, VsInstallProfile? ToProfile, string? FallbackNotice)
        ResolveVersionPair(string? fromVersion, string? toVersion, string? modPath)
    {
        var registered = _registry.ListInstalls();
        var missing = new List<string>();

        VsInstallProfile? toProfile = TryResolveInstallSafe(toVersion);
        string? toReq = toVersion ?? toProfile?.VersionId ?? "1.23.0";
        if (toProfile is null)
        {
            missing.Add(toReq);
        }

        VsInstallProfile? fromProfile = null;
        string? fromReq = fromVersion;

        if (!string.IsNullOrWhiteSpace(fromVersion))
        {
            fromProfile = TryResolveInstallSafe(fromVersion);
            if (fromProfile is null)
            {
                missing.Add(fromVersion.Trim());
            }
        }
        else if (!string.IsNullOrWhiteSpace(modPath))
        {
            fromReq = "1.22.7";
            fromProfile = TryResolveInstallSafe("1.22.7");
            if (fromProfile is null)
            {
                missing.Add("1.22.7");
            }
        }
        else if (toProfile is not null)
        {
            fromProfile = registered
                .Where(i => !i.VersionId.Equals(toProfile.VersionId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => i.VersionId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (fromProfile is not null)
            {
                fromReq = fromProfile.VersionId;
            }
            else
            {
                fromReq = "1.22.7";
                missing.Add("1.22.7");
            }
        }
        else
        {
            fromReq = "1.22.7";
            missing.Add("1.22.7");
        }

        string? notice = null;
        if (missing.Count > 0)
        {
            var registeredList = registered.Count == 0
                ? "none"
                : string.Join(", ", registered.Select(i => string.IsNullOrWhiteSpace(i.Alias) ? i.VersionId : $"{i.VersionId} ({i.Alias})"));
            notice = $"BR-09 Fallback: Version(s) [{string.Join(", ", missing.Distinct(StringComparer.OrdinalIgnoreCase))}] not registered locally (registered: {registeredList}). " +
                     "Live two-install binary/asset diff awaits vs_register_install; applying built-in static 1.22.7 <-> 1.23.0 migration rules" +
                     (toProfile is not null && !string.IsNullOrWhiteSpace(modPath) ? $" + live target-install checks against {toProfile.VersionId}." : ".");
        }

        return (fromReq, fromProfile, toReq, toProfile, notice);
    }

    private VsInstallProfile? TryResolveInstallSafe(string? versionOrAlias)
    {
        try
        {
            return _registry.ResolveInstall(versionOrAlias);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void DiffTypeHeader(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, BinaryApiSnapshot toSnapshot, List<ApiDiffEntry> diffs)
    {
        var changes = new List<string>();
        var breaking = false;

        if (!string.Equals(fromType.AssemblyName, toType.AssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            if (toSnapshot.HasTypeForwarder(fromType.AssemblyName, toType.FullTypeName))
            {
                changes.Add($"moved assembly {fromType.AssemblyName} -> {toType.AssemblyName} (forwarded)");
            }
            else
            {
                changes.Add($"moved assembly {fromType.AssemblyName} -> {toType.AssemblyName} (no [TypeForwardedTo])");
                breaking = true;
            }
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

        if (!fromType.IsSealed && toType.IsSealed && toType.Kind == "class")
        {
            changes.Add("sealed");
            breaking = true;
        }

        if (!fromType.IsAbstract && toType.IsAbstract && toType.Kind == "class")
        {
            changes.Add("made abstract");
            breaking = true;
        }

        var removedIfaces = fromType.Interfaces.Except(toType.Interfaces, StringComparer.Ordinal).ToList();
        if (removedIfaces.Count > 0)
        {
            changes.Add($"removed interfaces: {string.Join(", ", removedIfaces)}");
            breaking = true;
        }

        if (toType.Obsolete is not null &&
            (fromType.Obsolete is null || (!fromType.Obsolete.IsError && toType.Obsolete.IsError)))
        {
            var errTag = toType.Obsolete.IsError ? " (error: true)" : "";
            var msgTag = string.IsNullOrWhiteSpace(toType.Obsolete.Message) ? "" : $": \"{toType.Obsolete.Message}\"";
            changes.Add($"[Obsolete{errTag}{msgTag}]");
            if (toType.Obsolete.IsError) breaking = true;
        }

        if (changes.Count > 0)
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.TypeChanged,
                toType.AssemblyName,
                toType.FullTypeName,
                null,
                $"{fromType.Kind}{(string.IsNullOrEmpty(fromType.BaseType) ? "" : $" : {fromType.BaseType}")}",
                string.Join("; ", changes),
                breaking));
        }
    }

    private static void DiffTypeMembers(ApiTypeSnapshot fromType, ApiTypeSnapshot toType, List<ApiDiffEntry> diffs)
    {
        var fromMap = fromType.Members.GroupBy(m => m.CanonicalKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var toMap = toType.Members.GroupBy(m => m.CanonicalKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var removed = new List<ApiMemberSnapshot>();
        var added = new List<ApiMemberSnapshot>();

        foreach (var (key, fm) in fromMap)
        {
            if (!toMap.TryGetValue(key, out var tm))
            {
                removed.Add(fm);
                continue;
            }

            // Same canonical key exists in both: inspect return/field type, virtual removal, static flip, or new Obsolete
            var changeNotes = new List<string>();
            var isBreaking = false;

            if (!string.Equals(fm.ReturnOrFieldType, tm.ReturnOrFieldType, StringComparison.Ordinal))
            {
                changeNotes.Add($"type {fm.ReturnOrFieldType} -> {tm.ReturnOrFieldType}");
                isBreaking = true;
            }
            if (fm.IsStatic != tm.IsStatic)
            {
                changeNotes.Add(tm.IsStatic ? "instance -> static" : "static -> instance");
                isBreaking = true;
            }
            if (fm.IsVirtual && !tm.IsVirtual)
            {
                changeNotes.Add("virtual removed");
                isBreaking = true;
            }
            if (fm.MemberKind == "property" && tm.MemberKind == "property")
            {
                if (fm.HasGetter && !tm.HasGetter)
                {
                    changeNotes.Add("getter removed");
                    isBreaking = true;
                }
                if (fm.HasSetter && !tm.HasSetter)
                {
                    changeNotes.Add("setter removed");
                    isBreaking = true;
                }
                if (!fm.HasGetter && tm.HasGetter)
                {
                    changeNotes.Add("getter added");
                }
                if (!fm.HasSetter && tm.HasSetter)
                {
                    changeNotes.Add("setter added");
                }
            }

            if (changeNotes.Count > 0)
            {
                diffs.Add(new ApiDiffEntry(
                    ApiDiffKind.MemberChanged,
                    toType.AssemblyName,
                    toType.FullTypeName,
                    tm.Signature,
                    fm.Signature,
                    string.Join("; ", changeNotes),
                    isBreaking));
            }

            if (tm.Obsolete is not null &&
                (fm.Obsolete is null || (!fm.Obsolete.IsError && tm.Obsolete.IsError)))
            {
                var errTag = tm.Obsolete.IsError ? " (error: true)" : "";
                var msgTag = string.IsNullOrWhiteSpace(tm.Obsolete.Message) ? "" : $": \"{tm.Obsolete.Message}\"";
                diffs.Add(new ApiDiffEntry(
                    ApiDiffKind.MemberObsoleted,
                    toType.AssemblyName,
                    toType.FullTypeName,
                    tm.Signature,
                    fm.Signature,
                    $"[Obsolete{errTag}{msgTag}]",
                    IsBreaking: tm.Obsolete.IsError));
            }
        }

        foreach (var (key, tm) in toMap)
        {
            if (!fromMap.ContainsKey(key))
            {
                added.Add(tm);
            }
        }

        // Pair single-removed + single-added methods/ctors with the same name as MemberChanged
        var pairedRemoved = new HashSet<string>(StringComparer.Ordinal);
        var pairedAdded = new HashSet<string>(StringComparer.Ordinal);

        var removedByName = removed.GroupBy(m => (m.MemberKind, m.Name)).ToDictionary(g => g.Key, g => g.ToList());
        var addedByName = added.GroupBy(m => (m.MemberKind, m.Name)).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (groupKey, remList) in removedByName)
        {
            if (remList.Count == 1 &&
                addedByName.TryGetValue(groupKey, out var addList) &&
                addList.Count == 1)
            {
                var fm = remList[0];
                var tm = addList[0];
                pairedRemoved.Add(fm.CanonicalKey);
                pairedAdded.Add(tm.CanonicalKey);

                diffs.Add(new ApiDiffEntry(
                    ApiDiffKind.MemberChanged,
                    toType.AssemblyName,
                    toType.FullTypeName,
                    tm.Signature,
                    fm.Signature,
                    tm.Signature,
                    IsBreaking: true));
            }
        }

        foreach (var fm in removed.Where(m => !pairedRemoved.Contains(m.CanonicalKey)))
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.MemberRemoved,
                fromType.AssemblyName,
                fromType.FullTypeName,
                fm.Signature,
                fm.Signature,
                null,
                IsBreaking: true));
        }

        foreach (var tm in added.Where(m => !pairedAdded.Contains(m.CanonicalKey)))
        {
            diffs.Add(new ApiDiffEntry(
                ApiDiffKind.MemberAdded,
                toType.AssemblyName,
                toType.FullTypeName,
                tm.Signature,
                null,
                tm.Signature,
                IsBreaking: false));
        }
    }

    private const int CompleteSnippetLimit = 4000;

    private static int GetApiQueryRank(ApiDiffEntry entry, string query)
    {
        if (entry.FullTypeName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        var sep = Math.Max(entry.FullTypeName.LastIndexOf('.'), entry.FullTypeName.LastIndexOf('+'));
        var shortName = sep >= 0 ? entry.FullTypeName[(sep + 1)..] : entry.FullTypeName;
        if (shortName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (entry.FullTypeName.Contains(query, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private IReadOnlyList<AssetDiffEntry> DiffVanillaAssets(
        VsInstallProfile fromProfile,
        VsInstallProfile toProfile,
        string? domainFilter,
        string? categoryFilter,
        string? queryFilter)
    {
        var fromAssets = _assetIndex.LoadVanillaAssetsForDiff(fromProfile, domainFilter, categoryFilter);
        var toAssets = _assetIndex.LoadVanillaAssetsForDiff(toProfile, domainFilter, categoryFilter);
        var isNarrowed = !string.IsNullOrWhiteSpace(domainFilter) || !string.IsNullOrWhiteSpace(categoryFilter) || !string.IsNullOrWhiteSpace(queryFilter);
        var includeLang = string.Equals(categoryFilter?.Trim(), "lang", StringComparison.OrdinalIgnoreCase);
        var hasCategoryFilter = !string.IsNullOrWhiteSpace(categoryFilter);
        var trimmedQuery = string.IsNullOrWhiteSpace(queryFilter) ? null : queryFilter.Trim();

        var diffs = new List<AssetDiffEntry>();

        foreach (var (fullPath, fromInfo) in fromAssets)
        {
            if (!toAssets.TryGetValue(fullPath, out var toInfo))
            {
                diffs.Add(new AssetDiffEntry(AssetDiffKind.AssetRemoved, fullPath, fromInfo.Domain, fromInfo.Category, null));
                continue;
            }

            if (!fromInfo.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!includeLang && fromInfo.Category.Equals("lang", StringComparison.OrdinalIgnoreCase)) continue;

            // Fast RAM path: both snippets hold the complete UTF-8 file text (< 4000 chars) -> zero disk I/O
            var fromComplete = fromInfo.Snippet.Length > 0 && fromInfo.Snippet.Length < CompleteSnippetLimit;
            var toComplete = toInfo.Snippet.Length > 0 && toInfo.Snippet.Length < CompleteSnippetLimit;
            if (fromComplete && toComplete)
            {
                if (string.Equals(fromInfo.Snippet, toInfo.Snippet, StringComparison.Ordinal))
                {
                    continue;
                }

                var ramSummary = SummarizeJsonSchemaDiff(fromInfo.Snippet, toInfo.Snippet);
                if (!string.IsNullOrWhiteSpace(ramSummary))
                {
                    diffs.Add(new AssetDiffEntry(AssetDiffKind.AssetSchemaChanged, fullPath, toInfo.Domain, toInfo.Category, ramSummary));
                }
                continue;
            }

            // Large-file disk fallback: skip bulk geometric/worldgen JSONs unless category or path query targets them
            if (!hasCategoryFilter &&
                (fromInfo.Category.Equals("shapes", StringComparison.OrdinalIgnoreCase) ||
                 fromInfo.Category.Equals("worldgen", StringComparison.OrdinalIgnoreCase)) &&
                (trimmedQuery is null || !fullPath.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!isNarrowed && (fromInfo.SizeBytes > MaxUnfilteredJsonBytes || toInfo.SizeBytes > MaxUnfilteredJsonBytes)) continue;

            if (!File.Exists(fromInfo.OriginPath) || !File.Exists(toInfo.OriginPath)) continue;
            if (AreFilesByteIdentical(fromInfo.OriginPath, toInfo.OriginPath, fromInfo.SizeBytes, toInfo.SizeBytes))
            {
                continue;
            }

            try
            {
                var fromText = File.ReadAllText(fromInfo.OriginPath, Encoding.UTF8);
                var toText = File.ReadAllText(toInfo.OriginPath, Encoding.UTF8);
                var summary = SummarizeJsonSchemaDiff(fromText, toText);
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    diffs.Add(new AssetDiffEntry(AssetDiffKind.AssetSchemaChanged, fullPath, toInfo.Domain, toInfo.Category, summary));
                }
            }
            catch
            {
                // Skip unreadable asset files
            }
        }

        foreach (var (fullPath, toInfo) in toAssets)
        {
            if (fromAssets.ContainsKey(fullPath)) continue;
            diffs.Add(new AssetDiffEntry(AssetDiffKind.AssetAdded, fullPath, toInfo.Domain, toInfo.Category, null));
        }

        return diffs
            .OrderBy(a => a.Kind)
            .ThenBy(a => a.FullAssetPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool AreFilesByteIdentical(string pathA, string pathB, long sizeA, long sizeB)
    {
        if (sizeA != sizeB) return false;
        var bytesA = File.ReadAllBytes(pathA);
        var bytesB = File.ReadAllBytes(pathB);
        return bytesA.AsSpan().SequenceEqual(bytesB);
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

    private static void CompareStringMarker(
        Dictionary<string, JToken> fromKeys,
        Dictionary<string, JToken> toKeys,
        string key,
        List<string> parts)
    {
        if (!fromKeys.TryGetValue(key, out var fv) || !toKeys.TryGetValue(key, out var tv)) return;
        var fs = fv.Type == JTokenType.String ? fv.Value<string>() : null;
        var ts = tv.Type == JTokenType.String ? tv.Value<string>() : null;
        if (!string.Equals(fs, ts, StringComparison.Ordinal))
        {
            parts.Add($"{key}: \"{fs}\" -> \"{ts}\"");
        }
    }

    private static void CompareBehaviorsMarker(
        Dictionary<string, JToken> fromKeys,
        Dictionary<string, JToken> toKeys,
        List<string> parts)
    {
        if (!fromKeys.TryGetValue("behaviors", out var fv) || !toKeys.TryGetValue("behaviors", out var tv)) return;
        if (fv is not JArray fa || tv is not JArray ta) return;

        var fNames = ExtractBehaviorNames(fa);
        var tNames = ExtractBehaviorNames(ta);
        var rem = fNames.Except(tNames, StringComparer.OrdinalIgnoreCase).ToList();
        var add = tNames.Except(fNames, StringComparer.OrdinalIgnoreCase).ToList();
        if (rem.Count > 0) parts.Add($"-behaviors: [{string.Join(", ", rem)}]");
        if (add.Count > 0) parts.Add($"+behaviors: [{string.Join(", ", add)}]");
    }

    private static void CompareVariantGroupsMarker(
        Dictionary<string, JToken> fromKeys,
        Dictionary<string, JToken> toKeys,
        List<string> parts)
    {
        if (!fromKeys.TryGetValue("variantgroups", out var fv) || !toKeys.TryGetValue("variantgroups", out var tv)) return;
        if (fv is not JArray fa || tv is not JArray ta) return;

        var fCodes = fa.OfType<JObject>()
            .Select(o => o.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tCodes = ta.OfType<JObject>()
            .Select(o => o.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rem = fCodes.Except(tCodes, StringComparer.OrdinalIgnoreCase).ToList();
        var add = tCodes.Except(fCodes, StringComparer.OrdinalIgnoreCase).ToList();
        if (rem.Count > 0) parts.Add($"-variantgroups: [{string.Join(", ", rem)}]");
        if (add.Count > 0) parts.Add($"+variantgroups: [{string.Join(", ", add)}]");
    }

    private static List<string> ExtractBehaviorNames(JArray arr)
    {
        var names = new List<string>();
        foreach (var item in arr.OfType<JObject>())
        {
            var n = item.Properties()
                .FirstOrDefault(p => p.Name.Equals("name", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                ?.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(n))
            {
                names.Add(n);
            }
        }
        return names;
    }
}
