using Newtonsoft.Json.Linq;
using VSModToolkit.Core.DebugBridge;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class CloneParityAuditTests
{
    [Fact]
    public void LoadCloneMap_NullOrWhitespace_ReturnsEmpty()
    {
        Assert.Empty(CloneParityPairMatcher.LoadCloneMap(null));
        Assert.Empty(CloneParityPairMatcher.LoadCloneMap("   "));
    }

    [Fact]
    public void LoadCloneMap_MissingFile_ThrowsFileNotFound()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-clone-map-{Guid.NewGuid():N}.json");
        Assert.Throws<FileNotFoundException>(() => CloneParityPairMatcher.LoadCloneMap(missing));
    }

    [Fact]
    public void LoadCloneMap_ValidJson_LoadsEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), $"clone-map-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                [
                  { "source": "game:seeds-flax", "clone": "mymod:seeds-wild-flax", "tier": "wild", "expectedNutritionMul": 0.8, "ignoredFields": ["GuiTransform"] }
                ]
                """);
            var entries = CloneParityPairMatcher.LoadCloneMap(path);
            var e = Assert.Single(entries);
            Assert.Equal("game:seeds-flax", e.Source);
            Assert.Equal("mymod:seeds-wild-flax", e.CloneCode);
            Assert.Equal("wild", e.Tier);
            Assert.Equal(0.8, e.ExpectedNutritionMul);
            Assert.Equal(["GuiTransform"], e.IgnoredFields!);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void LoadCloneMap_MissingRequiredFields_ThrowsInvalidData()
    {
        var path = Path.Combine(Path.GetTempPath(), $"clone-map-bad-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """[{ "source": "game:seeds-flax", "clone": "" }]""");
            Assert.Throws<InvalidDataException>(() => CloneParityPairMatcher.LoadCloneMap(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void IsValidAutoPattern_ValidatesRegex()
    {
        Assert.True(CloneParityPairMatcher.IsValidAutoPattern(CloneParityPairMatcher.DefaultAutoPattern, out var okErr));
        Assert.Null(okErr);

        Assert.False(CloneParityPairMatcher.IsValidAutoPattern("[unclosed", out var badErr));
        Assert.False(string.IsNullOrWhiteSpace(badErr));
    }

    [Fact]
    public void ParseBridgeReport_And_FormatMarkdown_ProducesYamlHeaderAndTable()
    {
        var data = JObject.Parse("""
            {
              "vsVersion": "1.23.0-rc.1",
              "modsLoaded": ["game@1.23.0-rc.1", "wildwildcrops@1.0.0"],
              "pairsAudited": 2,
              "issues": [
                {
                  "severity": "ERROR",
                  "category": "properties",
                  "source": "dar:oil",
                  "clone": "wwc:oil-wild",
                  "field": "waterTightContainerProps.whenSpilled.stack.code",
                  "expected": "rewritten",
                  "actual": "dar:oil",
                  "note": "Unrewritten | target"
                },
                {
                  "severity": "WARN",
                  "category": "transforms",
                  "source": "dar:oil",
                  "clone": "wwc:oil-wild",
                  "field": "TpHandTransform",
                  "expected": "(0,0,0)",
                  "actual": "(0,0.1,0)",
                  "note": "Drift > 0.01"
                },
                {
                  "severity": "INFO",
                  "category": "custom_cat",
                  "source": "dar:oil",
                  "clone": "wwc:oil-wild",
                  "field": "extra",
                  "expected": "a",
                  "actual": "b",
                  "note": "custom"
                }
              ]
            }
            """);

        var report = CloneParityPairMatcher.ParseBridgeReport("wildwildcrops", data);
        Assert.Equal("1.23.0-rc.1", report.VsVersion);
        Assert.Equal(2, report.PairsAudited);
        Assert.Equal(1, report.CountsBySeverity["ERROR"]);
        Assert.Equal(1, report.CountsBySeverity["WARN"]);
        Assert.Equal(1, report.CountsBySeverity["INFO"]);
        Assert.Equal(1, report.CountsByCategory["properties"]);
        Assert.Equal(1, report.CountsByCategory["transforms"]);
        Assert.Equal(0, report.CountsByCategory["textures"]);
        Assert.Equal(0, report.CountsByCategory["translations"]);
        Assert.Equal(0, report.CountsByCategory["recipes_handbook"]);
        Assert.Equal(1, report.CountsByCategory["custom_cat"]);

        var md = CloneParityReportFormatter.FormatMarkdown(report);
        Assert.Contains("```yaml", md);
        Assert.Contains("vsVersion: \"1.23.0-rc.1\"", md);
        Assert.Contains("pairsAudited: 2", md);
        Assert.Contains("ERROR: 1", md);
        Assert.Contains("WARN: 1", md);
        Assert.Contains("Unrewritten \\| target", md);
    }

    [Fact]
    public void FormatMarkdown_NoIssues_PrintsCleanMessage()
    {
        var report = CloneParityPairMatcher.ParseBridgeReport("testmod", new JObject
        {
            ["vsVersion"] = "1.22.8",
            ["issues"] = new JArray()
        });
        Assert.Equal(0, report.PairsAudited);
        Assert.Equal(0, report.CountsByCategory["textures"]);
        Assert.Equal(0, report.CountsByCategory["translations"]);
        Assert.Equal(0, report.CountsByCategory["recipes_handbook"]);
        var md = CloneParityReportFormatter.FormatMarkdown(report);
        Assert.Contains("No parity issues found.", md);
    }

    [Fact]
    public void ResolveReportPath_CreatesDirectoryAndSanitizesName()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"clone-parity-out-{Guid.NewGuid():N}");
        try
        {
            var path = CloneParityReportFormatter.ResolveReportPath(dir, "my/mod,other", "1.23.0-rc.1", new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc));
            Assert.True(Directory.Exists(dir));
            Assert.EndsWith("clone-parity-audit-my_mod-other-1.23.0-rc.1-20261230-120000.md", path);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
