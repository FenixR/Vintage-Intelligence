using System.Reflection;
using System.Reflection.Metadata;
using System.Security;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;

namespace VSModToolkit.Core.Shared;

internal static class SqliteHelper
{
    public static SqliteConnection OpenConnection(string dbPath, bool readOnly = false)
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

    public static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

internal static class FileSystemHelpers
{
    public static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    public static bool TryDeleteDirectoryWithResult(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal static class MetadataNameHelpers
{
    public static string DetermineKind(TypeAttributes attrs, string baseType)
    {
        if ((attrs & TypeAttributes.Interface) != 0) return "interface";
        if (baseType == "System.Enum") return "enum";
        if (baseType == "System.ValueType") return "struct";
        return "class";
    }

    public static string GetTypeFullName(MetadataReader mr, TypeDefinition td)
    {
        var name = mr.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return $"{GetTypeFullName(mr, mr.GetTypeDefinition(declaring))}+{name}";
        }
        var ns = mr.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    public static string GetTypeRefFullName(MetadataReader mr, TypeReference tr)
    {
        var name = mr.GetString(tr.Name);
        var ns = mr.GetString(tr.Namespace);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var outer = GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)tr.ResolutionScope));
            return $"{outer}+{name}";
        }
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    public static string ResolveHandleTypeName(
        MetadataReader mr,
        EntityHandle handle,
        Func<MetadataReader, TypeSpecificationHandle, string> decodeTypeSpec)
    {
        if (handle.IsNil) return "";
        return handle.Kind switch
        {
            HandleKind.TypeReference => GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)handle)),
            HandleKind.TypeDefinition => GetTypeFullName(mr, mr.GetTypeDefinition((TypeDefinitionHandle)handle)),
            HandleKind.TypeSpecification => decodeTypeSpec(mr, (TypeSpecificationHandle)handle),
            _ => ""
        };
    }
}

internal static class ModTemplateHelpers
{
    public static string BuildCsproj(VsInstallProfile profile, string assemblyName)
    {
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var gamePath = EscapeXml(profile.GamePath);
        var newtonsoftPath = Path.Combine(profile.GamePath, "Lib", "Newtonsoft.Json.dll");
        var newtonsoftRef = File.Exists(newtonsoftPath)
            ? $"""
                <Reference Include="Newtonsoft.Json">
                  <HintPath>{EscapeXml(newtonsoftPath)}</HintPath>
                  <Private>false</Private>
                </Reference>
              """
            : "";

        return $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{EscapeXml(tfm)}</TargetFramework>
                <LangVersion>latest</LangVersion>
                <Nullable>disable</Nullable>
                <ImplicitUsings>false</ImplicitUsings>
                <AssemblyName>{assemblyName}</AssemblyName>
                <EnableDynamicLoading>true</EnableDynamicLoading>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="VintagestoryAPI">
                  <HintPath>{gamePath}\VintagestoryAPI.dll</HintPath>
                  <Private>false</Private>
                </Reference>
            {newtonsoftRef}
              </ItemGroup>
            </Project>
            """;
    }

    public static string EscapeXml(string value) => SecurityElement.Escape(value) ?? value;

    public static string EscapeMarkdownCell(string text) =>
        text.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");

    public static string FormatEmptySearch(
        string versionId,
        string description,
        IReadOnlyList<string> suggestions,
        params (string Label, IReadOnlyList<string> Values)[] availableLists)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[Version: {versionId} | Total: 0 | Returned: 0]");
        sb.AppendLine(description);
        if (suggestions.Count > 0)
            sb.AppendLine($"Did you mean: {string.Join(", ", suggestions)}");
        foreach (var (label, values) in availableLists)
        {
            if (values.Count > 0)
                sb.AppendLine($"{label}: {string.Join(", ", values)}");
        }
        return sb.ToString().TrimEnd();
    }
}

internal static class EntityMultiplyWalker
{
    private static readonly string[] CodeFields =
    [
        "requiresNearbyEntityCodes",
        "spawnEntityCodes",
        "spawnEntityCode"
    ];

    public static void Walk(JToken token, Action<JObject, string> checkField)
    {
        if (token is JObject obj)
        {
            var code = obj.Properties().FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
            if (string.Equals(code, "multiply", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var field in CodeFields)
                {
                    checkField(obj, field);
                }
            }

            foreach (var p in obj.Properties())
            {
                Walk(p.Value, checkField);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                Walk(item, checkField);
            }
        }
    }
}

internal static class ServiceInternalExtensions
{
    public static LogAnalysisReport? AnalyzeLogsIfPresent(this LogAnalyzerService analyzer, string logDir, string? modId) =>
        Directory.Exists(logDir) && Directory.EnumerateFiles(logDir, "*.log", SearchOption.TopDirectoryOnly).Any()
            ? analyzer.AnalyzeLogs(logDir, targetModId: modId, includeWarnings: true)
            : null;

    public static VsInstallProfile? TryResolveInstall(this InstallRegistryService registry, string? versionOrAlias)
    {
        try
        {
            return registry.ResolveInstall(versionOrAlias);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
