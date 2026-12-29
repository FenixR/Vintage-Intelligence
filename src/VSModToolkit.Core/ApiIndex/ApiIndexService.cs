using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Data.Sqlite;
using VSModToolkit.Core.InstallRegistry;

using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.ApiIndex;

public sealed class ApiIndexService(InstallRegistryService _registry)
{
    private static readonly ConcurrentDictionary<string, object> CacheLocks = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> GetCoreAssemblyPaths(VsInstallProfile profile)
    {
        var candidates = new[]
        {
            Path.Combine(profile.GamePath, "VintagestoryAPI.dll"),
            Path.Combine(profile.GamePath, "VintagestoryLib.dll"),
            Path.Combine(profile.GamePath, "Mods", "VSEssentials.dll"),
            Path.Combine(profile.GamePath, "Mods", "VSSurvivalMod.dll"),
            Path.Combine(profile.GamePath, "Mods", "VSCreativeMod.dll"),
            Path.Combine(profile.GamePath, "Lib", "0Harmony.dll"),
            Path.Combine(profile.GamePath, "Lib", "protobuf-net.dll")
        };

        return candidates.Where(File.Exists).ToList();
    }

    public ApiIndexStats BuildOrRefreshIndex(VsInstallProfile profile)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(_registry.Paths.CacheDirectory);
        var dbPath = _registry.Paths.GetApiCachePath(profile.VersionId);
        var cacheLock = CacheLocks.GetOrAdd(dbPath, _ => new object());

        lock (cacheLock)
        {
            using var fileLock = CrossProcessFileLock.Acquire(dbPath + ".lock");
            var tmpDbPath = $"{dbPath}.{Guid.NewGuid():N}.building.db";
            TryDeleteFile(tmpDbPath);

            var assemblies = GetCoreAssemblyPaths(profile);
            int assembliesIndexed = 0;
            int totalTypes = 0;
            int totalMembers = 0;
            int xmlDocsLoaded = 0;

            using (var conn = OpenConnection(tmpDbPath))
            {
                SqliteHelper.ExecuteNonQuery(conn, SchemaSql);
                using var tx = conn.BeginTransaction();
                using var insertType = conn.CreateCommand();
                insertType.Transaction = tx;
                insertType.CommandText = """
                    INSERT INTO api_types (assembly_name, assembly_path, namespace, type_name, full_type_name, kind, base_type, summary, members_text)
                    VALUES ($asm, $asmPath, $ns, $name, $full, $kind, $baseType, $summary, $members);
                    """;
                var pAsm = insertType.Parameters.Add("$asm", SqliteType.Text);
                var pAsmPath = insertType.Parameters.Add("$asmPath", SqliteType.Text);
                var pNs = insertType.Parameters.Add("$ns", SqliteType.Text);
                var pName = insertType.Parameters.Add("$name", SqliteType.Text);
                var pFull = insertType.Parameters.Add("$full", SqliteType.Text);
                var pKind = insertType.Parameters.Add("$kind", SqliteType.Text);
                var pBase = insertType.Parameters.Add("$baseType", SqliteType.Text);
                var pSummary = insertType.Parameters.Add("$summary", SqliteType.Text);
                var pMembers = insertType.Parameters.Add("$members", SqliteType.Text);

                foreach (var dllPath in assemblies)
                {
                    var xmlDocs = LoadXmlDocsSafe(Path.ChangeExtension(dllPath, ".xml"));
                    xmlDocsLoaded += xmlDocs.Count;
                    var (indexed, tCount, mCount) = IndexAssemblyIntoDb(dllPath, xmlDocs, insertType, pAsm, pAsmPath, pNs, pName, pFull, pKind, pBase, pSummary, pMembers);
                    if (indexed) assembliesIndexed++;
                    totalTypes += tCount;
                    totalMembers += mCount;
                }

                using (var fts = conn.CreateCommand())
                {
                    fts.Transaction = tx;
                    fts.CommandText = """
                        INSERT INTO api_fts(rowid, full_type_name, base_type, summary, members_text)
                        SELECT id, full_type_name, base_type, summary, members_text FROM api_types;
                        """;
                    fts.ExecuteNonQuery();
                }

                tx.Commit();
            }

            SqliteConnection.ClearAllPools();
            File.Move(tmpDbPath, dbPath, overwrite: true);
            new StorageHygieneService(_registry.Paths).PruneIfNeeded(protectedPaths: [dbPath]);
            sw.Stop();
            return new ApiIndexStats(profile.VersionId, assembliesIndexed, totalTypes, totalMembers, xmlDocsLoaded, sw.ElapsedMilliseconds, dbPath);
        }
    }

    public ApiSearchResult SearchApi(
        VsInstallProfile profile,
        string? query = null,
        string? assemblyName = null,
        string? baseType = null,
        string? kind = null,
        int limit = 25,
        bool countOnly = false)
    {
        var dbPath = EnsureIndexExists(profile);
        limit = Math.Clamp(limit, 1, 200);

        using var conn = OpenConnection(dbPath, readOnly: true);
        var (baseWhere, baseParameters) = BuildBaseApiFilters(assemblyName, baseType, kind);
        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var useFts = trimmedQuery is not null && CanUseApiFts(trimmedQuery);

        var (total, items) = ExecuteApiSearchQuery(conn, baseWhere, baseParameters, trimmedQuery, useFts, limit, countOnly);
        if (total == 0 && useFts && trimmedQuery is not null)
        {
            // Fallback to substring LIKE so mid-word CamelCase suffixes (e.g. "AmbientManager" in "IAmbientManager") still match
            (total, items) = ExecuteApiSearchQuery(conn, baseWhere, baseParameters, trimmedQuery, useFts: false, limit, countOnly);
        }

        var assemblies = total == 0 ? ReadDistinctAssemblies(conn) : Array.Empty<string>();
        var suggestions = total == 0 && !string.IsNullOrWhiteSpace(query)
            ? FindNearestTypes(conn, query, assemblyName)
            : Array.Empty<string>();
        return new ApiSearchResult(profile.VersionId, total, items, assemblies, suggestions);
    }

    private static (List<string> Where, List<(string Name, object Value)> Parameters) BuildBaseApiFilters(
        string? assemblyName, string? baseType, string? kind)
    {
        var where = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            where.Add("lower(t.assembly_name) = lower($asm)");
            parameters.Add(("$asm", assemblyName.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(baseType))
        {
            where.Add("t.base_type LIKE $baseType ESCAPE '\\'");
            parameters.Add(("$baseType", "%" + EscapeLike(baseType.Trim()) + "%"));
        }
        if (!string.IsNullOrWhiteSpace(kind))
        {
            where.Add("lower(t.kind) = lower($kind)");
            parameters.Add(("$kind", kind.Trim()));
        }
        return (where, parameters);
    }

    private static void AppendQueryFilters(List<string> where, List<(string Name, object Value)> parameters, string? trimmedQuery, bool useFts)
    {
        if (trimmedQuery is null) return;
        var tokens = trimmedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (useFts)
        {
            var ftsQuery = string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
            where.Add("t.id IN (SELECT rowid FROM api_fts WHERE api_fts MATCH $ftsQ)");
            parameters.Add(("$ftsQ", ftsQuery));
            return;
        }

        for (int i = 0; i < tokens.Length; i++)
        {
            var pName = $"$likeQ{i}";
            var likePattern = "%" + string.Join("%", tokens[i].Split('*').Select(EscapeLike)) + "%";
            where.Add($"(t.full_type_name LIKE {pName} ESCAPE '\\' OR t.base_type LIKE {pName} ESCAPE '\\' OR t.summary LIKE {pName} ESCAPE '\\' OR t.members_text LIKE {pName} ESCAPE '\\')");
            parameters.Add((pName, likePattern));
        }
    }

    private static (int Total, List<ApiTypeSummary> Items) ExecuteApiSearchQuery(
        SqliteConnection conn,
        List<string> baseWhere,
        List<(string Name, object Value)> baseParameters,
        string? trimmedQuery,
        bool useFts,
        int limit,
        bool countOnly)
    {
        var where = new List<string>(baseWhere);
        var parameters = new List<(string Name, object Value)>(baseParameters);
        AppendQueryFilters(where, parameters, trimmedQuery, useFts);

        var whereSql = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);

        int total;
        using (var countCmd = conn.CreateCommand())
        {
            // safe-anything:ignore code.sql-injection -- whereSql holds hardcoded clauses with $ parameters
            countCmd.CommandText = $"SELECT COUNT(*) FROM api_types t {whereSql};";
            foreach (var (n, v) in parameters) countCmd.Parameters.AddWithValue(n, v);
            try
            {
                total = Convert.ToInt32(countCmd.ExecuteScalar());
            }
            catch (SqliteException) when (useFts)
            {
                return (0, new List<ApiTypeSummary>());
            }
        }

        var items = countOnly || total <= 0
            ? new List<ApiTypeSummary>()
            : QueryApiSearchItems(conn, whereSql, parameters, trimmedQuery, limit);

        return (total, items);
    }

    private static List<ApiTypeSummary> QueryApiSearchItems(
        SqliteConnection conn,
        string whereSql,
        List<(string Name, object Value)> parameters,
        string? trimmedQuery,
        int limit)
    {
        var items = new List<ApiTypeSummary>();
        using var selectCmd = conn.CreateCommand();
        var orderBoost = trimmedQuery is null
            ? "t.full_type_name"
            : "CASE WHEN lower(t.type_name) = lower($exactQ) THEN 0 WHEN lower(t.full_type_name) = lower($exactQ) THEN 1 WHEN t.type_name LIKE $prefixQ ESCAPE '\\' THEN 2 ELSE 3 END, t.full_type_name";

        selectCmd.CommandText = $"""
            SELECT t.assembly_name, t.namespace, t.type_name, t.full_type_name, t.kind, t.base_type, t.summary, t.members_text
            FROM api_types t
            {whereSql}
            ORDER BY {orderBoost}
            LIMIT $limit;
            """;
        foreach (var (n, v) in parameters) selectCmd.Parameters.AddWithValue(n, v);
        if (trimmedQuery is not null)
        {
            selectCmd.Parameters.AddWithValue("$exactQ", trimmedQuery);
            selectCmd.Parameters.AddWithValue("$prefixQ", EscapeLike(trimmedQuery) + "%");
        }
        selectCmd.Parameters.AddWithValue("$limit", limit);

        using var reader = selectCmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new ApiTypeSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7)));
        }

        return items;
    }

    private static bool CanUseApiFts(string trimmedQuery)
    {
        foreach (var ch in trimmedQuery)
        {
            if (ch is '.' or '+' or '*' or ':' or '$' or '<' or '>' or '_' or '%' or '\\' or '"' or '\'' or '(' or ')' or '[' or ']' or '-' or '`')
            {
                return false;
            }
        }
        return true;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public (string AssemblyPath, string CanonicalFullTypeName)? FindTypeLocation(VsInstallProfile profile, string typeOrFullName)
    {
        var dbPath = EnsureIndexExists(profile);
        using var conn = OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT assembly_path, full_type_name FROM api_types
            WHERE lower(full_type_name) = lower($full) OR lower(type_name) = lower($full)
            ORDER BY CASE WHEN lower(full_type_name) = lower($full) THEN 0 ELSE 1 END
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$full", typeOrFullName.Trim());
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    private static IReadOnlyList<string> FindNearestTypes(SqliteConnection conn, string query, string? assemblyName)
    {
        var candidates = new List<string>();
        using var cmd = conn.CreateCommand();
        var whereSql = string.IsNullOrWhiteSpace(assemblyName) ? "" : "WHERE lower(assembly_name) = lower($asm)";
        if (!string.IsNullOrWhiteSpace(assemblyName)) cmd.Parameters.AddWithValue("$asm", assemblyName.Trim());
        // safe-anything:ignore code.sql-injection -- whereSql is empty or a static $asm predicate
        cmd.CommandText = $"SELECT DISTINCT full_type_name FROM api_types {whereSql} LIMIT 25000;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) candidates.Add(r.GetString(0));
        return FuzzySuggester.Suggest(query, candidates, 5);
    }

    internal static (string Namespace, string FullName, string XmlDocKey) BuildFullTypeName(MetadataReader mr, TypeDefinition td)
    {
        var chain = new Stack<string>();
        var cur = td;
        string rootNs;

        while (true)
        {
            chain.Push(mr.GetString(cur.Name));
            var declaring = cur.GetDeclaringType();
            if (declaring.IsNil)
            {
                rootNs = mr.GetString(cur.Namespace);
                break;
            }
            cur = mr.GetTypeDefinition(declaring);
        }

        var nestedReflection = string.Join("+", chain);
        var nestedXml = string.Join(".", chain);
        var fullName = string.IsNullOrEmpty(rootNs) ? nestedReflection : $"{rootNs}.{nestedReflection}";
        var xmlKey = string.IsNullOrEmpty(rootNs) ? $"T:{nestedXml}" : $"T:{rootNs}.{nestedXml}";
        return (rootNs, fullName, xmlKey);
    }

    private string EnsureIndexExists(VsInstallProfile profile)
    {
        var dbPath = _registry.Paths.GetApiCachePath(profile.VersionId);
        if (!File.Exists(dbPath))
        {
            BuildOrRefreshIndex(profile);
        }
        return dbPath;
    }

    private static string ResolveBaseTypeName(MetadataReader mr, EntityHandle baseTypeHandle)
    {
        if (baseTypeHandle.IsNil) return "";
        return baseTypeHandle.Kind switch
        {
            HandleKind.TypeReference => FormatName(
                mr.GetString(mr.GetTypeReference((TypeReferenceHandle)baseTypeHandle).Namespace),
                mr.GetString(mr.GetTypeReference((TypeReferenceHandle)baseTypeHandle).Name)),
            HandleKind.TypeDefinition => BuildFullTypeName(mr, mr.GetTypeDefinition((TypeDefinitionHandle)baseTypeHandle)).FullName,
            HandleKind.TypeSpecification => "GenericType",
            _ => ""
        };
    }

    private static string FormatName(string ns, string name) =>
        string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

    private static string DetermineKind(TypeAttributes attrs, string baseType) =>
        MetadataNameHelpers.DetermineKind(attrs, baseType);

    private static IReadOnlyList<string> ReadDistinctAssemblies(SqliteConnection conn)
    {
        var list = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT assembly_name FROM api_types ORDER BY assembly_name;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly = false) =>
        SqliteHelper.OpenConnection(dbPath, readOnly);

    private const string SchemaSql = """
        CREATE TABLE api_types (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            assembly_name TEXT NOT NULL,
            assembly_path TEXT NOT NULL,
            namespace TEXT NOT NULL,
            type_name TEXT NOT NULL,
            full_type_name TEXT NOT NULL,
            kind TEXT NOT NULL,
            base_type TEXT NOT NULL,
            summary TEXT NOT NULL,
            members_text TEXT NOT NULL
        );
        CREATE INDEX idx_api_full ON api_types(lower(full_type_name));
        CREATE INDEX idx_api_type ON api_types(lower(type_name));
        CREATE INDEX idx_api_asm ON api_types(lower(assembly_name));
        CREATE VIRTUAL TABLE api_fts USING fts5(full_type_name, base_type, summary, members_text, content='');
        """;

    private static Dictionary<string, string> LoadXmlDocsSafe(string xmlPath)
    {
        try { return XmlDocReader.LoadFromFile(xmlPath); }
        catch { return new Dictionary<string, string>(StringComparer.Ordinal); }
    }

    private static (bool Indexed, int Types, int Members) IndexAssemblyIntoDb(
        string dllPath,
        Dictionary<string, string> xmlDocs,
        SqliteCommand insertType,
        SqliteParameter pAsm,
        SqliteParameter pAsmPath,
        SqliteParameter pNs,
        SqliteParameter pName,
        SqliteParameter pFull,
        SqliteParameter pKind,
        SqliteParameter pBase,
        SqliteParameter pSummary,
        SqliteParameter pMembers)
    {
        int totalTypes = 0, totalMembers = 0;
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return (false, 0, 0);
            var mr = pe.GetMetadataReader();
            var asmName = mr.GetString(mr.GetAssemblyDefinition().Name);

            foreach (var tdHandle in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(tdHandle);
                var vis = td.Attributes & TypeAttributes.VisibilityMask;
                if (vis is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily)) continue;

                var typeName = mr.GetString(td.Name);
                if (typeName.StartsWith('<') || typeName == "<Module>") continue;

                var (ns, fullName, xmlDocKey) = BuildFullTypeName(mr, td);
                if (fullName.Contains('<')) continue;
                var baseType = ResolveBaseTypeName(mr, td.BaseType);
                var kind = DetermineKind(td.Attributes, baseType);
                var (distinctMembers, memberCount) = CollectPublicMembers(mr, td);
                totalMembers += memberCount;
                xmlDocs.TryGetValue(xmlDocKey, out var summary);

                pAsm.Value = asmName;
                pAsmPath.Value = dllPath;
                pNs.Value = ns;
                pName.Value = typeName;
                pFull.Value = fullName;
                pKind.Value = kind;
                pBase.Value = baseType;
                pSummary.Value = summary ?? "";
                pMembers.Value = string.Join(", ", distinctMembers);
                insertType.ExecuteNonQuery();
                totalTypes++;
            }
            return (true, totalTypes, totalMembers);
        }
        catch
        {
            // Skip unreadable native/mixed DLLs gracefully
            return (false, totalTypes, totalMembers);
        }
    }

    private static (List<string> DistinctMembers, int TotalCount) CollectPublicMembers(MetadataReader mr, TypeDefinition td)
    {
        var members = new List<string>();
        int total = 0;
        foreach (var mdh in td.GetMethods())
        {
            var md = mr.GetMethodDefinition(mdh);
            if ((md.Attributes & MethodAttributes.MemberAccessMask) is not (MethodAttributes.Public or MethodAttributes.Family)) continue;
            var mName = mr.GetString(md.Name);
            if (IsPropertyOrEventAccessorOrCtor(mName)) continue;
            members.Add(mName);
            total++;
        }

        foreach (var pdh in td.GetProperties())
        {
            members.Add(mr.GetString(mr.GetPropertyDefinition(pdh).Name));
            total++;
        }

        foreach (var fdh in td.GetFields())
        {
            var fd = mr.GetFieldDefinition(fdh);
            if ((fd.Attributes & FieldAttributes.FieldAccessMask) is not (FieldAttributes.Public or FieldAttributes.Family)) continue;
            var fName = mr.GetString(fd.Name);
            if (fName.StartsWith('<') || fName == "value__") continue;
            members.Add(fName);
            total++;
        }
        return (members.Distinct(StringComparer.Ordinal).Take(80).ToList(), total);
    }

    private static bool IsPropertyOrEventAccessorOrCtor(string mName) =>
        mName.StartsWith("get_", StringComparison.Ordinal) ||
        mName.StartsWith("set_", StringComparison.Ordinal) ||
        mName.StartsWith("add_", StringComparison.Ordinal) ||
        mName.StartsWith("remove_", StringComparison.Ordinal) ||
        mName.StartsWith('.');

    private static void TryDeleteFile(string path) => FileSystemHelpers.TryDeleteFile(path);
}
