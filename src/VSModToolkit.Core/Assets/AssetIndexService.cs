using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.InstallRegistry;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.Assets;

public sealed class AssetIndexService(InstallRegistryService _registry)
{
    private const int MaxJsonSnippetBytes = 128 * 1024;
    private const int MaxSnippetChars = 4000;
    private static readonly HashSet<string> BinaryAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico",
        ".ogg", ".wav", ".mp3", ".flac",
        ".ttf", ".otf", ".woff", ".woff2",
        ".dll", ".exe", ".pdb", ".zip", ".vcdbs"
    };
    private static readonly ConcurrentDictionary<string, object> CacheLocks = new(StringComparer.OrdinalIgnoreCase);

    public AssetIndexStats BuildOrRefreshIndex(VsInstallProfile profile, bool includeModPaths = false)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(_registry.Paths.CacheDirectory);
        var dbPath = _registry.Paths.GetAssetsCachePath(profile.VersionId);
        var cacheLock = CacheLocks.GetOrAdd(dbPath, _ => new object());

        lock (cacheLock)
        {
            using var fileLock = CrossProcessFileLock.Acquire(dbPath + ".lock");
            var tmpDbPath = $"{dbPath}.{Guid.NewGuid():N}.building.db";
            TryDeleteFile(tmpDbPath);

            int totalAssets = 0;
            int jsonAssets = 0;
            int modZips = 0;

            using (var conn = OpenConnection(tmpDbPath))
            {
                SqliteHelper.ExecuteNonQuery(conn, SchemaSql);
                using var tx = conn.BeginTransaction();
                using var insertAsset = conn.CreateCommand();
                insertAsset.Transaction = tx;
                insertAsset.CommandText = """
                    INSERT INTO assets (domain, category, rel_path, full_asset_path, source_mod_id, origin_type, origin_path, entry_path, extension, size_bytes, snippet)
                    VALUES ($domain, $category, $relPath, $fullPath, $sourceModId, $originType, $originPath, $entryPath, $ext, $size, $snippet);
                    """;
                var pDomain = insertAsset.Parameters.Add("$domain", SqliteType.Text);
                var pCategory = insertAsset.Parameters.Add("$category", SqliteType.Text);
                var pRelPath = insertAsset.Parameters.Add("$relPath", SqliteType.Text);
                var pFullPath = insertAsset.Parameters.Add("$fullPath", SqliteType.Text);
                var pModId = insertAsset.Parameters.Add("$sourceModId", SqliteType.Text);
                var pOriginType = insertAsset.Parameters.Add("$originType", SqliteType.Text);
                var pOriginPath = insertAsset.Parameters.Add("$originPath", SqliteType.Text);
                var pEntryPath = insertAsset.Parameters.Add("$entryPath", SqliteType.Text);
                var pExt = insertAsset.Parameters.Add("$ext", SqliteType.Text);
                var pSize = insertAsset.Parameters.Add("$size", SqliteType.Integer);
                var pSnippet = insertAsset.Parameters.Add("$snippet", SqliteType.Text);

                void AddRow(string domain, string category, string relPath, string sourceModId, string originType, string originPath, string entryPath, string ext, long size, string snippet)
                {
                    pDomain.Value = domain;
                    pCategory.Value = category;
                    pRelPath.Value = relPath;
                    pFullPath.Value = $"{domain}:{relPath}";
                    pModId.Value = sourceModId;
                    pOriginType.Value = originType;
                    pOriginPath.Value = originPath;
                    pEntryPath.Value = entryPath;
                    pExt.Value = ext;
                    pSize.Value = size;
                    pSnippet.Value = snippet;
                    insertAsset.ExecuteNonQuery();
                    totalAssets++;
                    if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase)) jsonAssets++;
                }

                // 1. Index vanilla game assets/<domain>/...
                var vanillaAssetsRoot = Path.Combine(profile.GamePath, "assets");
                if (Directory.Exists(vanillaAssetsRoot))
                {
                    IndexAssetsDirectory(vanillaAssetsRoot, "vanilla", AddRow);
                }

                // 2. Optionally index ModPaths (*.zip and unpacked mod folders)
                if (includeModPaths)
                {
                    foreach (var modDir in profile.ModPaths.Where(Directory.Exists))
                    {
                        foreach (var zipFile in Directory.EnumerateFiles(modDir, "*.zip", SearchOption.TopDirectoryOnly))
                        {
                            modZips++;
                            IndexModZip(zipFile, AddRow);
                        }

                        foreach (var subDir in Directory.EnumerateDirectories(modDir))
                        {
                            var subAssets = Path.Combine(subDir, "assets");
                            if (!Directory.Exists(subAssets)) continue;
                            var modId = TryReadModIdFromFolder(subDir) ?? Path.GetFileName(subDir).ToLowerInvariant();
                            IndexAssetsDirectory(subAssets, modId, AddRow);
                        }
                    }
                }

                using (var metaCmd = conn.CreateCommand())
                {
                    metaCmd.Transaction = tx;
                    metaCmd.CommandText = """
                        INSERT INTO metadata (key, value) VALUES ('version_id', $v), ('include_mod_paths', $m), ('indexed_at_utc', $t);
                        """;
                    metaCmd.Parameters.AddWithValue("$v", profile.VersionId);
                    metaCmd.Parameters.AddWithValue("$m", includeModPaths ? "1" : "0");
                    metaCmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
                    metaCmd.ExecuteNonQuery();
                }

                using (var ftsCmd = conn.CreateCommand())
                {
                    ftsCmd.Transaction = tx;
                    ftsCmd.CommandText = "INSERT INTO assets_fts(rowid, full_asset_path, snippet) SELECT id, full_asset_path, snippet FROM assets;";
                    ftsCmd.ExecuteNonQuery();
                }

                tx.Commit();
            }

            SqliteConnection.ClearAllPools();
            File.Move(tmpDbPath, dbPath, overwrite: true);
            _registry.UpdateIndexedTimestamp(profile.VersionId, DateTimeOffset.UtcNow);
            new StorageHygieneService(_registry.Paths).PruneIfNeeded(protectedPaths: [dbPath]);

            sw.Stop();
            return new AssetIndexStats(profile.VersionId, totalAssets, jsonAssets, modZips, sw.ElapsedMilliseconds, dbPath);
        }
    }

    public AssetSearchResult SearchAssets(
        VsInstallProfile profile,
        string? query = null,
        string? domain = null,
        string? category = null,
        string? sourceModId = null,
        int limit = 25,
        bool countOnly = false,
        bool includeModPathsIfBuilding = false)
    {
        var dbPath = EnsureIndexExists(profile, includeModPathsIfBuilding);
        limit = Math.Clamp(limit, 1, 200);
        using var conn = OpenConnection(dbPath, readOnly: true);

        var (whereSql, parameters, useFts) = BuildSearchFilters(query, domain, category, sourceModId, forceLike: false);
        try
        {
            return ExecuteSearch(conn, profile.VersionId, query, domain, category, whereSql, parameters, limit, countOnly);
        }
        catch (SqliteException) when (useFts)
        {
            // Fallback to LIKE if FTS syntax cannot parse special tokens
            var (likeWhere, likeParams, _) = BuildSearchFilters(query, domain, category, sourceModId, forceLike: true);
            return ExecuteSearch(conn, profile.VersionId, query, domain, category, likeWhere, likeParams, limit, countOnly);
        }
    }

    private static (string WhereSql, List<(string Name, object Value)> Parameters, bool UseFts) BuildSearchFilters(
        string? query,
        string? domain,
        string? category,
        string? sourceModId,
        bool forceLike)
    {
        var where = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        AddFilterIfPresent(where, parameters, "a.domain = $domain", "$domain", domain);
        AddFilterIfPresent(where, parameters, "a.category = $category", "$category", category);
        AddFilterIfPresent(where, parameters, "a.source_mod_id = $sourceModId", "$sourceModId", sourceModId);

        if (string.IsNullOrWhiteSpace(query))
        {
            return (FormatWhere(where), parameters, false);
        }

        var trimmed = query.Trim();
        var useLike = forceLike || RequiresLikeQuery(trimmed);
        if (useLike)
        {
            var pattern = forceLike
                ? "%" + EscapeLike(trimmed) + "%"
                : "%" + string.Join("%", trimmed.Split('*').Select(EscapeLike)) + "%";
            where.Add("(a.full_asset_path LIKE $likeQ ESCAPE '\\' OR a.snippet LIKE $likeQ ESCAPE '\\')");
            parameters.Add(("$likeQ", pattern));
            return (FormatWhere(where), parameters, false);
        }

        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var escaped = string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
        where.Add("a.id IN (SELECT rowid FROM assets_fts WHERE assets_fts MATCH $ftsQ)");
        parameters.Add(("$ftsQ", escaped));
        return (FormatWhere(where), parameters, true);
    }

    private static void AddFilterIfPresent(
        List<string> where,
        List<(string Name, object Value)> parameters,
        string clause,
        string paramName,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        where.Add(clause);
        parameters.Add((paramName, value.Trim().ToLowerInvariant()));
    }

    private static bool RequiresLikeQuery(string trimmed) =>
        trimmed.IndexOfAny(['*', '/', ':', '.', '$']) >= 0;

    private static string FormatWhere(List<string> where) =>
        where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);

    private static AssetSearchResult ExecuteSearch(
        SqliteConnection conn,
        string versionId,
        string? query,
        string? domain,
        string? category,
        string whereSql,
        List<(string Name, object Value)> parameters,
        int limit,
        bool countOnly)
    {
        int total;
        using (var countCmd = conn.CreateCommand())
        {
            // safe-anything:ignore code.sql-injection -- whereSql holds hardcoded clauses with $ parameters
            countCmd.CommandText = $"SELECT COUNT(*) FROM assets a {whereSql};";
            foreach (var (n, v) in parameters) countCmd.Parameters.AddWithValue(n, v);
            total = Convert.ToInt32(countCmd.ExecuteScalar());
        }

        var items = (!countOnly && total > 0)
            ? ReadSearchItems(conn, whereSql, parameters, limit)
            : new List<AssetSummary>();

        var domains = total == 0 ? ReadDistinctColumn(conn, "domain", 20) : Array.Empty<string>();
        var categories = total == 0 ? ReadDistinctColumn(conn, "category", 20) : Array.Empty<string>();
        var suggestions = total == 0 && !string.IsNullOrWhiteSpace(query)
            ? FindNearestAssetPaths(conn, query, domain, category)
            : Array.Empty<string>();

        return new AssetSearchResult(versionId, total, items, domains, categories, suggestions);
    }

    private static List<AssetSummary> ReadSearchItems(
        SqliteConnection conn,
        string whereSql,
        List<(string Name, object Value)> parameters,
        int limit)
    {
        var items = new List<AssetSummary>();
        using var selectCmd = conn.CreateCommand();
        selectCmd.CommandText = $"""
            SELECT a.domain, a.category, a.rel_path, a.full_asset_path, a.source_mod_id, a.origin_type, a.size_bytes
            FROM assets a
            {whereSql}
            ORDER BY CASE WHEN a.source_mod_id = 'vanilla' THEN 0 ELSE 1 END, a.full_asset_path
            LIMIT $limit;
            """;
        foreach (var (n, v) in parameters) selectCmd.Parameters.AddWithValue(n, v);
        selectCmd.Parameters.AddWithValue("$limit", limit);

        using var reader = selectCmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new AssetSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6)));
        }
        return items;
    }

    private static readonly string[] GameDomainAliases = ["game", "survival", "creative"];

    private static IReadOnlyList<string> ExpandDomainAliases(string domain)
    {
        var d = domain.Trim().ToLowerInvariant();
        return d == "game" ? GameDomainAliases : [d];
    }

    private static IReadOnlyList<string> ExpandAssetPathAliases(string normalizedPath)
    {
        if (!normalizedPath.StartsWith("game:", StringComparison.OrdinalIgnoreCase))
        {
            return [normalizedPath];
        }
        var rel = normalizedPath["game:".Length..];
        return [$"game:{rel}", $"survival:{rel}", $"creative:{rel}"];
    }

    private static string AddInParameters(SqliteCommand cmd, string prefix, IReadOnlyList<string> values)
    {
        var names = new string[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            names[i] = $"{prefix}{i}";
            cmd.Parameters.AddWithValue(names[i], values[i]);
        }
        return string.Join(", ", names);
    }

    public IReadOnlyList<string> ListJsonAssetPathsByPrefix(
        VsInstallProfile profile,
        string domain,
        string relPathPrefix,
        string? sourceModId = "vanilla")
    {
        var dbPath = EnsureIndexExists(profile, includeModPaths: false);
        using var conn = OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();

        var domainIn = AddInParameters(cmd, "$d", ExpandDomainAliases(domain));
        var escapedPrefix = EscapeLike(relPathPrefix.TrimStart('/').Replace('\\', '/').ToLowerInvariant()) + "%";
        if (string.IsNullOrWhiteSpace(sourceModId))
        {
            cmd.CommandText = $"""
                SELECT DISTINCT full_asset_path
                FROM assets
                WHERE domain IN ({domainIn}) AND extension = '.json' AND lower(rel_path) LIKE $prefix ESCAPE '\'
                ORDER BY full_asset_path;
                """;
        }
        else
        {
            cmd.CommandText = $"""
                SELECT DISTINCT full_asset_path
                FROM assets
                WHERE domain IN ({domainIn}) AND extension = '.json' AND lower(source_mod_id) = lower($mod) AND lower(rel_path) LIKE $prefix ESCAPE '\'
                ORDER BY full_asset_path;
                """;
            cmd.Parameters.AddWithValue("$mod", sourceModId.Trim());
        }

        cmd.Parameters.AddWithValue("$prefix", escapedPrefix);

        var results = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(reader.GetString(0));
        }
        return results;
    }

    public bool AssetExists(VsInstallProfile profile, string fullAssetPath, string? sourceModId = "vanilla")
    {
        var dbPath = EnsureIndexExists(profile, includeModPaths: false);
        using var conn = OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();
        var normalized = fullAssetPath.Trim().Replace('\\', '/');
        var pathIn = AddInParameters(cmd, "$p", ExpandAssetPathAliases(normalized).Select(p => p.ToLowerInvariant()).ToArray());
        if (string.IsNullOrWhiteSpace(sourceModId))
        {
            // safe-anything:ignore code.sql-injection -- pathIn is generated $p0..$pN placeholders
            cmd.CommandText = $"SELECT 1 FROM assets WHERE lower(full_asset_path) IN ({pathIn}) LIMIT 1;";
        }
        else
        {
            // safe-anything:ignore code.sql-injection -- pathIn is generated $p0..$pN placeholders
            cmd.CommandText = $"SELECT 1 FROM assets WHERE lower(full_asset_path) IN ({pathIn}) AND lower(source_mod_id) = lower($mod) LIMIT 1;";
            cmd.Parameters.AddWithValue("$mod", sourceModId.Trim());
        }
        return cmd.ExecuteScalar() is not null;
    }

    public bool AssetExistsByPrefix(
        VsInstallProfile profile,
        string domain,
        string relPathPrefix,
        string extension,
        string? sourceModId = "vanilla")
    {
        var dbPath = EnsureIndexExists(profile, includeModPaths: false);
        using var conn = OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();
        var domainIn = AddInParameters(cmd, "$d", ExpandDomainAliases(domain));
        var escapedPrefix = EscapeLike(relPathPrefix.TrimStart('/').Replace('\\', '/').ToLowerInvariant()) + "%";
        if (string.IsNullOrWhiteSpace(sourceModId))
        {
            // safe-anything:ignore code.sql-injection -- domainIn is generated $d0..$dN placeholders
            cmd.CommandText = $"SELECT 1 FROM assets WHERE domain IN ({domainIn}) AND extension = $ext AND lower(rel_path) LIKE $prefix ESCAPE '\\' LIMIT 1;";
        }
        else
        {
            // safe-anything:ignore code.sql-injection -- domainIn is generated $d0..$dN placeholders
            cmd.CommandText = $"SELECT 1 FROM assets WHERE domain IN ({domainIn}) AND extension = $ext AND lower(source_mod_id) = lower($mod) AND lower(rel_path) LIKE $prefix ESCAPE '\\' LIMIT 1;";
            cmd.Parameters.AddWithValue("$mod", sourceModId.Trim());
        }
        cmd.Parameters.AddWithValue("$ext", extension.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$prefix", escapedPrefix);
        return cmd.ExecuteScalar() is not null;
    }

    public Dictionary<string, VanillaAssetDiffRow> LoadVanillaAssetsForDiff(
        VsInstallProfile profile,
        string? domainFilter = null,
        string? categoryFilter = null)
    {
        var dbPath = EnsureIndexExists(profile, includeModPaths: false);
        using var conn = OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();

        var where = new List<string> { "source_mod_id = 'vanilla'" };
        if (!string.IsNullOrWhiteSpace(domainFilter))
        {
            where.Add("domain = $domain");
            cmd.Parameters.AddWithValue("$domain", domainFilter.Trim().ToLowerInvariant());
        }
        if (!string.IsNullOrWhiteSpace(categoryFilter))
        {
            where.Add("category = $category");
            cmd.Parameters.AddWithValue("$category", categoryFilter.Trim().ToLowerInvariant());
        }

        cmd.CommandText = $"""
            SELECT full_asset_path, domain, category, origin_path, extension, size_bytes, snippet
            FROM assets
            WHERE {string.Join(" AND ", where)};
            """;

        var map = new Dictionary<string, VanillaAssetDiffRow>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fullPath = reader.GetString(0);
            map[fullPath] = new VanillaAssetDiffRow(
                fullPath,
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                reader.GetString(6));
        }

        return map;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public AssetReadResult ReadAsset(
        VsInstallProfile profile,
        string assetPath,
        string? sourceModId = null,
        int? startLine = null,
        int? endLine = null,
        bool normalizeJson = false)
    {
        var normalized = NormalizeAssetPath(assetPath);
        var dbPath = EnsureIndexExists(profile, includeModPaths: false);
        using var conn = OpenConnection(dbPath, readOnly: true);

        var row = LookupAssetRow(conn, normalized, sourceModId, profile.VersionId);
        if (BinaryAssetExtensions.Contains(row.Extension))
        {
            throw new InvalidOperationException(
                $"Asset '{row.FullAssetPath}' is a binary '{row.Extension}' asset ({row.SizeBytes} bytes, source: {row.SourceModId}, {row.OriginType}) and cannot be read as UTF-8 text by vs_read_asset.");
        }

        var rawContent = ReadRawAssetContent(row.OriginType, row.OriginPath, row.EntryPath);
        if (normalizeJson && row.FullAssetPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            rawContent = RelaxedJsonParser.NormalizeToStrictJson(rawContent, indented: true);
        }

        var (totalLines, start, end, sliced) = SliceLines(rawContent, startLine, endLine);
        return new AssetReadResult(profile.VersionId, row.FullAssetPath, row.SourceModId, row.OriginType, row.OriginPath, totalLines, start, end, sliced);
    }

    private sealed record AssetLookupRow(
        string FullAssetPath,
        string SourceModId,
        string OriginType,
        string OriginPath,
        string EntryPath,
        string Extension,
        long SizeBytes);

    private static string NormalizeAssetPath(string assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
        {
            throw new InvalidOperationException("assetPath must not be empty (expected format like 'survival:patches/fallingblocks.json').");
        }

        var normalized = assetPath.Trim().Replace('\\', '/');
        return normalized.Contains(':') ? normalized : "game:" + normalized.TrimStart('/');
    }

    private static AssetLookupRow LookupAssetRow(SqliteConnection conn, string normalized, string? sourceModId, string versionId)
    {
        using var cmd = conn.CreateCommand();
        var pathIn = AddInParameters(cmd, "$p", ExpandAssetPathAliases(normalized).Select(p => p.ToLowerInvariant()).ToArray());
        if (!string.IsNullOrWhiteSpace(sourceModId))
        {
            cmd.CommandText = $"""
                SELECT full_asset_path, source_mod_id, origin_type, origin_path, entry_path, extension, size_bytes
                FROM assets
                WHERE lower(full_asset_path) IN ({pathIn}) AND lower(source_mod_id) = lower($mod)
                ORDER BY CASE WHEN domain = 'game' THEN 0 WHEN domain = 'survival' THEN 1 ELSE 2 END
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$mod", sourceModId.Trim());
        }
        else
        {
            cmd.CommandText = $"""
                SELECT full_asset_path, source_mod_id, origin_type, origin_path, entry_path, extension, size_bytes
                FROM assets
                WHERE lower(full_asset_path) IN ({pathIn})
                ORDER BY CASE WHEN source_mod_id = 'vanilla' THEN 0 ELSE 1 END,
                         CASE WHEN domain = 'game' THEN 0 WHEN domain = 'survival' THEN 1 ELSE 2 END
                LIMIT 1;
                """;
        }

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            throw new FileNotFoundException(
                $"Asset '{normalized}' (sourceModId: {sourceModId ?? "any"}) not found in index for VS {versionId}. " +
                "Call vs_search_assets to find the exact domain:path.");
        }

        return new AssetLookupRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6));
    }

    private static string ReadRawAssetContent(string originType, string originPath, string entryPath)
    {
        if (originType != "zip")
        {
            return File.ReadAllText(originPath, Encoding.UTF8);
        }

        using var zip = ZipFile.OpenRead(originPath);
        var entry = zip.GetEntry(entryPath)
            ?? throw new FileNotFoundException($"Zip entry '{entryPath}' missing in '{originPath}'.");
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    private static (int TotalLines, int Start, int End, string Content) SliceLines(string rawContent, int? startLine, int? endLine)
    {
        var lines = rawContent.Replace("\r\n", "\n").Split('\n');
        var totalLines = lines.Length;
        var s = Math.Clamp(startLine ?? 1, 1, Math.Max(1, totalLines));
        var e = Math.Clamp(endLine ?? Math.Min(totalLines, s + 249), s, Math.Max(1, totalLines));
        return (totalLines, s, e, string.Join('\n', lines.Skip(s - 1).Take(e - s + 1)));
    }

    private static IReadOnlyList<string> FindNearestAssetPaths(SqliteConnection conn, string query, string? domain, string? category)
    {
        var candidates = new List<string>();
        using var cmd = conn.CreateCommand();
        var where = new List<string>();
        if (!string.IsNullOrWhiteSpace(domain)) { where.Add("domain = $d"); cmd.Parameters.AddWithValue("$d", domain.Trim().ToLowerInvariant()); }
        if (!string.IsNullOrWhiteSpace(category)) { where.Add("category = $c"); cmd.Parameters.AddWithValue("$c", category.Trim().ToLowerInvariant()); }
        var whereSql = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);
        // safe-anything:ignore code.sql-injection -- whereSql holds hardcoded clauses with $d/$c parameters
        cmd.CommandText = $"SELECT DISTINCT full_asset_path FROM assets {whereSql} LIMIT 25000;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) candidates.Add(r.GetString(0));
        return FuzzySuggester.Suggest(query, candidates, 5);
    }

    private string EnsureIndexExists(VsInstallProfile profile, bool includeModPaths)
    {
        var dbPath = _registry.Paths.GetAssetsCachePath(profile.VersionId);
        if (!File.Exists(dbPath))
        {
            BuildOrRefreshIndex(profile, includeModPaths);
            return dbPath;
        }

        if (includeModPaths && !CacheIncludesModPaths(dbPath))
        {
            BuildOrRefreshIndex(profile, includeModPaths: true);
        }

        return dbPath;
    }

    private static bool CacheIncludesModPaths(string dbPath)
    {
        try
        {
            using var conn = OpenConnection(dbPath, readOnly: true);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE key = 'include_mod_paths' LIMIT 1;";
            return string.Equals(cmd.ExecuteScalar() as string, "1", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void IndexAssetsDirectory(
        string assetsRoot,
        string sourceModId,
        Action<string, string, string, string, string, string, string, string, long, string> addRow)
    {
        foreach (var domainDir in Directory.EnumerateDirectories(assetsRoot))
        {
            var domain = Path.GetFileName(domainDir).ToLowerInvariant();
            foreach (var file in Directory.EnumerateFiles(domainDir, "*", SearchOption.AllDirectories))
            {
                var relPath = Path.GetRelativePath(domainDir, file).Replace('\\', '/');
                var slashIdx = relPath.IndexOf('/');
                var category = slashIdx > 0 ? relPath[..slashIdx].ToLowerInvariant() : "root";
                var ext = Path.GetExtension(file).ToLowerInvariant();
                var fi = new FileInfo(file);
                var snippet = ReadSnippetIfJson(file, ext, fi.Length);
                addRow(domain, category, relPath, sourceModId, "folder", file, "", ext, fi.Length, snippet);
            }
        }
    }

    private static void IndexModZip(
        string zipPath,
        Action<string, string, string, string, string, string, string, string, long, string> addRow)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var modId = TryReadModIdFromZip(zip) ?? Path.GetFileNameWithoutExtension(zipPath).ToLowerInvariant();

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (!norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;

                var afterAssets = norm["assets/".Length..];
                var firstSlash = afterAssets.IndexOf('/');
                if (firstSlash <= 0) continue;

                var domain = afterAssets[..firstSlash].ToLowerInvariant();
                var relPath = afterAssets[(firstSlash + 1)..];
                if (string.IsNullOrEmpty(relPath)) continue;

                var secondSlash = relPath.IndexOf('/');
                var category = secondSlash > 0 ? relPath[..secondSlash].ToLowerInvariant() : "root";
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                var snippet = ReadSnippetIfJson(entry, ext);

                addRow(domain, category, relPath, modId, "zip", zipPath, entry.FullName, ext, entry.Length, snippet);
            }
        }
        catch
        {
            // Skip unreadable/corrupt archives cleanly without failing the full index
        }
    }

    private static string? TryReadModIdFromZip(ZipArchive zip)
    {
        var modInfoEntry = zip.Entries.FirstOrDefault(e => e.FullName.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase));
        if (modInfoEntry is null) return null;
        try
        {
            using var sr = new StreamReader(modInfoEntry.Open(), Encoding.UTF8, true);
            var tok = RelaxedJsonParser.Parse(sr.ReadToEnd());
            var id = tok["modid"]?.Value<string>() ?? tok["ModID"]?.Value<string>() ?? tok["modId"]?.Value<string>();
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();
        }
        catch { return null; }
    }

    private static string? TryReadModIdFromFolder(string modDir)
    {
        var path = Path.Combine(modDir, "modinfo.json");
        if (!File.Exists(path)) return null;
        try
        {
            var tok = RelaxedJsonParser.Parse(File.ReadAllText(path, Encoding.UTF8));
            var id = tok["modid"]?.Value<string>() ?? tok["ModID"]?.Value<string>() ?? tok["modId"]?.Value<string>();
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();
        }
        catch { return null; }
    }

    private static string ReadSnippetIfJson(string filePath, string ext, long sizeBytes)
    {
        if (ext != ".json" || sizeBytes > MaxJsonSnippetBytes) return "";
        try
        {
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            return text.Length <= MaxSnippetChars ? text : text[..MaxSnippetChars];
        }
        catch { return ""; }
    }

    private static string ReadSnippetIfJson(ZipArchiveEntry entry, string ext)
    {
        if (ext != ".json" || entry.Length > MaxJsonSnippetBytes) return "";
        try
        {
            using var sr = new StreamReader(entry.Open(), Encoding.UTF8, true);
            var buf = new char[MaxSnippetChars];
            var read = sr.ReadBlock(buf, 0, buf.Length);
            return new string(buf, 0, read);
        }
        catch { return ""; }
    }

    private static IReadOnlyList<string> ReadDistinctColumn(SqliteConnection conn, string column, int limit)
    {
        var sql = column switch
        {
            "domain" => "SELECT DISTINCT domain FROM assets ORDER BY domain LIMIT $limit;",
            "category" => "SELECT DISTINCT category FROM assets ORDER BY category LIMIT $limit;",
            _ => throw new ArgumentOutOfRangeException(nameof(column), column, "Unsupported column.")
        };
        var list = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly = false) =>
        SqliteHelper.OpenConnection(dbPath, readOnly);

    private const string SchemaSql = """
        CREATE TABLE metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE assets (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            domain TEXT NOT NULL,
            category TEXT NOT NULL,
            rel_path TEXT NOT NULL,
            full_asset_path TEXT NOT NULL,
            source_mod_id TEXT NOT NULL,
            origin_type TEXT NOT NULL,
            origin_path TEXT NOT NULL,
            entry_path TEXT NOT NULL,
            extension TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            snippet TEXT NOT NULL
        );
        CREATE INDEX idx_assets_domain_cat ON assets(domain, category);
        CREATE INDEX idx_assets_full_path ON assets(lower(full_asset_path));
        CREATE INDEX idx_assets_mod ON assets(source_mod_id);
        CREATE VIRTUAL TABLE assets_fts USING fts5(full_asset_path, snippet, content='');
        """;

    private static void TryDeleteFile(string path) => FileSystemHelpers.TryDeleteFile(path);
}
