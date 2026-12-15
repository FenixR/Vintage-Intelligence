using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class SkillAndPluginPackagingTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VSModToolkit.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate VSModToolkit.slnx from test output directory.");
    }

    [Theory]
    [InlineData("modding-vintage-story", 200)]
    [InlineData("authoring-vs-json-assets", 500)]
    [InlineData("building-vs-code-mods", 500)]
    [InlineData("porting-and-debugging-vs-mods", 500)]
    public void SkillMarkdown_MeetsFrontmatterAndWordBudgetRules(string skillName, int maxWords)
    {
        var path = Path.Combine(RepoRoot, "skills", skillName, "SKILL.md");
        Assert.True(File.Exists(path), $"Missing skill file: {path}");

        var content = File.ReadAllText(path);
        var fmMatch = Regex.Match(content, @"\A---\r?\n(.*?)\r?\n---", RegexOptions.Singleline);
        Assert.True(fmMatch.Success, $"{skillName}/SKILL.md must begin with YAML frontmatter.");

        var frontmatter = fmMatch.Groups[1].Value;
        Assert.True(frontmatter.Length < 1024, $"{skillName} frontmatter exceeds 1024 chars ({frontmatter.Length}).");

        var nameMatch = Regex.Match(frontmatter, @"^name:\s*(.+?)\s*$", RegexOptions.Multiline);
        Assert.True(nameMatch.Success, $"{skillName} frontmatter missing name field.");
        Assert.Equal(skillName, nameMatch.Groups[1].Value);
        Assert.Matches(@"^[a-z0-9-]+$", nameMatch.Groups[1].Value);

        var descMatch = Regex.Match(frontmatter, @"^description:\s*(.+?)\s*$", RegexOptions.Multiline);
        Assert.True(descMatch.Success, $"{skillName} frontmatter missing description field.");
        var desc = descMatch.Groups[1].Value;
        Assert.StartsWith("Use when ", desc);
        Assert.True(desc.Length < 500, $"{skillName} description exceeds 500 chars ({desc.Length}).");

        var wordCount = Regex.Split(content.Trim(), @"\s+").Count(w => w.Length > 0);
        Assert.True(wordCount < maxWords, $"{skillName}/SKILL.md has {wordCount} words (must be < {maxWords}).");
    }

    [Fact]
    public void PluginAndMcpManifests_AreValidAndSelfConsistent()
    {
        var pluginJsonPath = Path.Combine(RepoRoot, "plugin.json");
        var claudePluginJsonPath = Path.Combine(RepoRoot, ".claude-plugin", "plugin.json");
        var mcpConfigPath = Path.Combine(RepoRoot, "mcp_config.json");
        var mcpExamplePath = Path.Combine(RepoRoot, ".mcp.json.example");
        var readmePath = Path.Combine(RepoRoot, "README.md");
        var licensePath = Path.Combine(RepoRoot, "LICENSE");

        foreach (var file in new[] { pluginJsonPath, claudePluginJsonPath, mcpConfigPath, mcpExamplePath, readmePath, licensePath })
        {
            Assert.True(File.Exists(file), $"Missing required packaging file: {file}");
        }

        using var pluginDoc = JsonDocument.Parse(File.ReadAllText(pluginJsonPath));
        Assert.Equal("vsmodtoolkit", pluginDoc.RootElement.GetProperty("name").GetString());
        var logoRel = pluginDoc.RootElement.GetProperty("logo").GetString();
        Assert.False(string.IsNullOrWhiteSpace(logoRel));
        var logoPath = Path.Combine(RepoRoot, logoRel!.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(logoPath), $"plugin.json logo target missing: {logoPath}");
        Assert.Contains("<svg", File.ReadAllText(logoPath), StringComparison.OrdinalIgnoreCase);

        using var claudeDoc = JsonDocument.Parse(File.ReadAllText(claudePluginJsonPath));
        Assert.Equal("vsmodtoolkit", claudeDoc.RootElement.GetProperty("name").GetString());

        using var mcpDoc = JsonDocument.Parse(File.ReadAllText(mcpConfigPath));
        var server = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit");
        Assert.Equal("dotnet", server.GetProperty("command").GetString());

        using var mcpExampleDoc = JsonDocument.Parse(File.ReadAllText(mcpExamplePath));
        var exampleServer = mcpExampleDoc.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit");
        Assert.Equal("dotnet", exampleServer.GetProperty("command").GetString());
    }

    [Fact]
    public void TrackedPackagingAndSkills_ContainZeroHardcodedPersonalPaths()
    {
        var strictFiles = new List<string>
        {
            Path.Combine(RepoRoot, "plugin.json"),
            Path.Combine(RepoRoot, ".claude-plugin", "plugin.json"),
            Path.Combine(RepoRoot, "mcp_config.json"),
            Path.Combine(RepoRoot, ".mcp.json.example"),
            Path.Combine(RepoRoot, "README.md"),
            Path.Combine(RepoRoot, "LICENSE")
        };
        strictFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "skills"), "*.md", SearchOption.AllDirectories));

        var strictForbidden = new Regex(@"(?:[LS]:\\|C:\\Users\\)", RegexOptions.IgnoreCase);
        foreach (var file in strictFiles)
        {
            var text = File.ReadAllText(file);
            Assert.False(strictForbidden.IsMatch(text), $"Hardcoded personal drive/user path found in {file}");
        }

        // AGENTS.md intentionally quotes (`L:\`, `S:\`) in its hard-rule prose; forbid any concrete drive/user path.
        var agentsText = File.ReadAllText(Path.Combine(RepoRoot, "AGENTS.md"));
        Assert.DoesNotMatch(new Regex(@"(?:[LS]:\\\w|C:\\Users\\)", RegexOptions.IgnoreCase), agentsText);
    }
}
