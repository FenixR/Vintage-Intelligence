using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Data.Sqlite;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.ApiIndex;

public sealed class ApiIndexService
{
    private static readonly ConcurrentDictionary<string, object> CacheLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly InstallRegistryService _registry;

    public ApiIndexService(InstallRegistryService registry)
    {
        _registry = registry;
    }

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
            var tmpDbPath = $"{dbPath}.{Guid.NewGuid():N}.building.db";
            TryDeleteFile(tmpDbPath);

            var assemblies = GetCoreAssemblyPaths(profile);
            int assembliesIndexed = 0;
            int totalTypes = 0;
            int totalMembers = 0;
            int xmlDocsLoaded = 0;

            using (var conn = OpenConnection(tmpDbPath))
            {
                CreateSchema(conn);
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
                    var xmlPath = Path.ChangeExtension(dllPath, ".xml");
                    Dictionary<string, string> xmlDocs;
                    try
                    {
                        xmlDocs = XmlDocReader.LoadFromFile(xmlPath);
                    }
                    catch
                    {
                        xmlDocs = new Dictionary<string, string>(StringComparer.Ordinal);
                    }
                    xmlDocsLoaded += xmlDocs.Count;

                    try
                    {
                        using var fs = File.OpenRead(dllPath);
                        using var pe = new PEReader(fs);
                        if (!pe.HasMetadata) continue;
                        var mr = pe.GetMetadataReader();
                        var asmName = mr.GetString(mr.GetAssemblyDefinition().Name);
                        assembliesIndexed++;

                        foreach (var tdHandle in mr.TypeDefinitions)
                        {
                            var td = mr.GetTypeDefinition(tdHandle);
                            var vis = td.Attributes & TypeAttributes.VisibilityMask;
                            if (vis is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily))
                            {
                                continue;
                            }

                            var typeName = mr.GetString(td.Name);
                            if (typeName.StartsWith('<') || typeName == "<Module>") continue;

                            var (ns, fullName, xmlDocKey) = BuildFullTypeName(mr, td);
                            if (fullName.Contains('<')) continue;
                            var baseType = ResolveBaseTypeName(mr, td.BaseType);
                            var kind = DetermineKind(td.Attributes, baseType);

                            var members = new List<string>();
                            foreach (var mdh in td.GetMethods())
                            {
                                var md = mr.GetMethodDefinition(mdh);
                                var mVis = md.Attributes & MethodAttributes.MemberAccessMask;
                                if (mVis is not (MethodAttributes.Public or MethodAttributes.Family)) continue;
                                var mName = mr.GetString(md.Name);
                                if (mName.StartsWith("get_", StringComparison.Ordinal) ||
                                    mName.StartsWith("set_", StringComparison.Ordinal) ||
                                    mName.StartsWith("add_", StringComparison.Ordinal) ||
                                    mName.StartsWith("remove_", StringComparison.Ordinal) ||
                                    mName.StartsWith('.'))
                                {
                                    continue;
                                }
                                members.Add(mName);
                                totalMembers++;
                            }

                            foreach (var pdh in td.GetProperties())
                            {
                                var pd = mr.GetPropertyDefinition(pdh);
                                members.Add(mr.GetString(pd.Name));
                                totalMembers++;
                            }

                            foreach (var fdh in td.GetFields())
                            {
                                var fd = mr.GetFieldDefinition(fdh);
                                var fVis = fd.Attributes & FieldAttributes.FieldAccessMask;
                                if (fVis is not (FieldAttributes.Public or FieldAttributes.Family)) continue;
                                var fName = mr.GetString(fd.Name);
                                if (fName.StartsWith('<') || fName == "value__") continue;
                                members.Add(fName);
                                totalMembers++;
                            }

                            var distinctMembers = members.Distinct(StringComparer.Ordinal).Take(80).ToList();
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
                    }
                    catch
                    {
                        // Skip unreadable native/mixed DLLs gracefully
                    }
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
        var baseWhere = new List<string>();
        var baseParameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            baseWhere.Add("lower(t.assembly_name) = lower($asm)");
            baseParameters.Add(("$asm", assemblyName.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(baseType))
        {
            baseWhere.Add("t.base_type LIKE $baseType ESCAPE '\\'");
            baseParameters.Add(("$baseType", "%" + EscapeLike(baseType.Trim()) + "%"));
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            baseWhere.Add("lower(t.kind) = lower($kind)");
            baseParameters.Add(("$kind", kind.Trim()));
        }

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

        if (trimmedQuery is not null)
        {
            if (useFts)
            {
                var tokens = trimmedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var ftsQuery = string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
                where.Add("t.id IN (SELECT rowid FROM api_fts WHERE api_fts MATCH $ftsQ)");
                parameters.Add(("$ftsQ", ftsQuery));
            }
            else
            {
                var tokens = trimmedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < tokens.Length; i++)
                {
                    var pName = $"$likeQ{i}";
                    var likePattern = "%" + string.Join("%", tokens[i].Split('*').Select(EscapeLike)) + "%";
                    where.Add($"(t.full_type_name LIKE {pName} ESCAPE '\\' OR t.base_type LIKE {pName} ESCAPE '\\' OR t.summary LIKE {pName} ESCAPE '\\' OR t.members_text LIKE {pName} ESCAPE '\\')");
                    parameters.Add((pName, likePattern));
                }
            }
        }

        var whereSql = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);

        int total;
        using (var countCmd = conn.CreateCommand())
        {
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

        var items = new List<ApiTypeSummary>();
        if (!countOnly && total > 0)
        {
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
        }

        return (total, items);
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

    private static string DetermineKind(TypeAttributes attrs, string baseType)
    {
        if ((attrs & TypeAttributes.Interface) != 0) return "interface";
        if (baseType == "System.Enum") return "enum";
        if (baseType == "System.ValueType") return "struct";
        return "class";
    }

    private static IReadOnlyList<string> ReadDistinctAssemblies(SqliteConnection conn)
    {
        var list = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT assembly_name FROM api_types ORDER BY assembly_name;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly = false)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ConnectionString);
        conn.Open();
        if (!readOnly)
        {
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA temp_store=MEMORY;";
            pragma.ExecuteNonQuery();
        }
        return conn;
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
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
        cmd.ExecuteNonQuery();
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
