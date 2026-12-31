using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VSModToolkit.Core.DebugBridge;

public sealed record CloneMapEntry(
    [property: JsonProperty("source")] string Source,
    [property: JsonProperty("clone")] string CloneCode,
    [property: JsonProperty("tier")] string? Tier = null,
    [property: JsonProperty("expectedScale")] double? ExpectedScale = null,
    [property: JsonProperty("expectedNutritionMul")] double? ExpectedNutritionMul = null,
    [property: JsonProperty("ignoredFields")] string[]? IgnoredFields = null);

public sealed record CloneParityIssue(
    string Severity,
    string Category,
    string Source,
    string CloneCode,
    string Field,
    string Expected,
    string Actual,
    string Note);

public sealed record CloneParityReport(
    string ModDomain,
    string VsVersion,
    IReadOnlyList<string> ModsLoaded,
    int PairsAudited,
    IReadOnlyDictionary<string, int> CountsBySeverity,
    IReadOnlyDictionary<string, int> CountsByCategory,
    IReadOnlyList<CloneParityIssue> Issues);

public static class CloneParityPairMatcher
{
    public const string DefaultAutoPattern = @"^(?<kind>seeds|prod|crop)-(?<tier>wild|superb)-(?<rest>.+)$";

    public static IReadOnlyList<CloneMapEntry> LoadCloneMap(string? cloneMapPath)
    {
        if (string.IsNullOrWhiteSpace(cloneMapPath))
            return [];

        if (!File.Exists(cloneMapPath))
            throw new FileNotFoundException($"Clone map file not found: {cloneMapPath}", cloneMapPath);

        var raw = File.ReadAllText(cloneMapPath);
        var entries = JsonConvert.DeserializeObject<List<CloneMapEntry>>(raw)
            ?? throw new InvalidDataException($"Clone map JSON in '{cloneMapPath}' did not deserialize to an array.");

        var validated = new List<CloneMapEntry>(entries.Count);
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Source) || string.IsNullOrWhiteSpace(e.CloneCode))
                throw new InvalidDataException($"Every clone-map entry must have non-empty 'source' and 'clone' fields.");
            validated.Add(e);
        }

        return validated;
    }

    public static bool IsValidAutoPattern(string pattern, out string? error)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static CloneParityReport ParseBridgeReport(string modDomain, JObject data)
    {
        var vsVersion = data.Value<string>("vsVersion") ?? "unknown";
        var modsLoaded = data["modsLoaded"]?.Values<string>()?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? [];
        var pairsAudited = data.Value<int?>("pairsAudited") ?? 0;

        var issues = (data["issues"] as JArray)?.OfType<JObject>().Select(ParseIssue).ToList() ?? [];
        var countsBySeverity = BuildSeverityCounts(issues);
        var countsByCategory = BuildCategoryCounts(issues);

        return new CloneParityReport(modDomain, vsVersion, modsLoaded, pairsAudited, countsBySeverity, countsByCategory, issues);
    }

    private static CloneParityIssue ParseIssue(JObject tok) => new(
        Severity: tok.Value<string>("severity") ?? "INFO",
        Category: tok.Value<string>("category") ?? "unknown",
        Source: tok.Value<string>("source") ?? "",
        CloneCode: tok.Value<string>("clone") ?? "",
        Field: tok.Value<string>("field") ?? "",
        Expected: tok.Value<string>("expected") ?? "",
        Actual: tok.Value<string>("actual") ?? "",
        Note: tok.Value<string>("note") ?? "");

    private static Dictionary<string, int> BuildSeverityCounts(IReadOnlyList<CloneParityIssue> issues) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ERROR"] = issues.Count(i => string.Equals(i.Severity, "ERROR", StringComparison.OrdinalIgnoreCase)),
            ["WARN"] = issues.Count(i => string.Equals(i.Severity, "WARN", StringComparison.OrdinalIgnoreCase)),
            ["INFO"] = issues.Count(i => string.Equals(i.Severity, "INFO", StringComparison.OrdinalIgnoreCase))
        };

    private static Dictionary<string, int> BuildCategoryCounts(IReadOnlyList<CloneParityIssue> issues)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["textures"] = 0,
            ["translations"] = 0,
            ["properties"] = 0,
            ["recipes_handbook"] = 0,
            ["transforms"] = 0
        };
        foreach (var issue in issues)
        {
            counts[issue.Category] = counts.TryGetValue(issue.Category, out var c) ? c + 1 : 1;
        }
        return counts;
    }
}

public static class CloneParityReportFormatter
{
    public static string ResolveReportPath(string? outputDir, string modDomain, string vsVersion, DateTime utcNow)
    {
        var baseDir = string.IsNullOrWhiteSpace(outputDir)
            ? Path.Combine(Directory.GetCurrentDirectory(), "reports")
            : Path.GetFullPath(outputDir);
        Directory.CreateDirectory(baseDir);

        var safeMod = SanitizeToken(modDomain.Replace(',', '-'));
        var safeVer = SanitizeToken(vsVersion);
        var stamp = utcNow.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(baseDir, $"clone-parity-audit-{safeMod}-{safeVer}-{stamp}.md");
    }

    public static string FormatMarkdown(CloneParityReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Clone-Parity Audit: `{report.ModDomain}` ({report.VsVersion})");
        sb.AppendLine();
        sb.AppendLine("```yaml");
        sb.AppendLine($"vsVersion: {YamlScalar(report.VsVersion)}");
        sb.AppendLine($"modDomain: {YamlScalar(report.ModDomain)}");
        sb.AppendLine($"pairsAudited: {report.PairsAudited}");
        sb.AppendLine("modsLoaded:");
        foreach (var mod in report.ModsLoaded)
            sb.AppendLine($"  - {YamlScalar(mod)}");
        sb.AppendLine("countsBySeverity:");
        foreach (var kv in report.CountsBySeverity)
            sb.AppendLine($"  {kv.Key}: {kv.Value}");
        sb.AppendLine("countsByCategory:");
        foreach (var kv in report.CountsByCategory)
            sb.AppendLine($"  {kv.Key}: {kv.Value}");
        sb.AppendLine("```");
        sb.AppendLine();

        if (report.Issues.Count == 0)
        {
            sb.AppendLine("No parity issues found.");
            return sb.ToString();
        }

        sb.AppendLine("## Findings");
        sb.AppendLine();
        sb.AppendLine("| Severity | Category | Source | Clone | Field | Expected | Actual | Note |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
        foreach (var i in report.Issues)
        {
            sb.AppendLine($"| {MdCell(i.Severity)} | {MdCell(i.Category)} | `{MdCell(i.Source)}` | `{MdCell(i.CloneCode)}` | `{MdCell(i.Field)}` | {MdCell(i.Expected)} | {MdCell(i.Actual)} | {MdCell(i.Note)} |");
        }

        return sb.ToString();
    }

    private static string SanitizeToken(string value)
    {
        var chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        return string.IsNullOrEmpty(s) ? "unknown" : s;
    }

    private static string YamlScalar(string value)
    {
        var escaped = (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        return $"\"{escaped}\"";
    }

    private static string MdCell(string value) =>
        (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
