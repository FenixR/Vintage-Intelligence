using System.Diagnostics;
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
        Assert.Equal(pluginDoc.RootElement.GetProperty("version").GetString(), claudeDoc.RootElement.GetProperty("version").GetString());
        Assert.Equal(pluginDoc.RootElement.GetProperty("license").GetString(), claudeDoc.RootElement.GetProperty("license").GetString());
        Assert.Equal(
            pluginDoc.RootElement.GetProperty("author").GetProperty("name").GetString(),
            claudeDoc.RootElement.GetProperty("author").GetProperty("name").GetString());
        var pluginKeywords = pluginDoc.RootElement.GetProperty("keywords").EnumerateArray().Select(e => e.GetString()).ToArray();
        var claudeKeywords = claudeDoc.RootElement.GetProperty("keywords").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(pluginKeywords, claudeKeywords);

        using var mcpDoc = JsonDocument.Parse(File.ReadAllText(mcpConfigPath));
        var server = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit");
        Assert.Equal("dotnet", server.GetProperty("command").GetString());
        var mcpArgs = server.GetProperty("args").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        Assert.Equal(["${PLUGIN_ROOT}/publish/mcp/VSModToolkit.MCP.dll"], mcpArgs);

        using var mcpExampleDoc = JsonDocument.Parse(File.ReadAllText(mcpExamplePath));
        var exampleServer = mcpExampleDoc.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit");
        Assert.Equal("dotnet", exampleServer.GetProperty("command").GetString());
        var exampleArgs = exampleServer.GetProperty("args").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        Assert.Equal(["./publish/mcp/VSModToolkit.MCP.dll"], exampleArgs);

        // Both LICENSE and AGENTS.md must list assets/ under CC BY-NC-SA 4.0
        var licenseText = File.ReadAllText(licensePath);
        Assert.Contains("assets/", licenseText);
        Assert.Contains("Anego Studios SIA", licenseText);
        Assert.Contains("mods.vintagestory.at", licenseText);
        Assert.Contains("assets/", File.ReadAllText(Path.Combine(RepoRoot, "AGENTS.md")));

        var modDbDescPath = Path.Combine(RepoRoot, "moddb", "ModDBDescription.html");
        var modDbMetaPath = Path.Combine(RepoRoot, "moddb", "ModDBMeta.html");
        Assert.True(File.Exists(modDbDescPath), $"Missing ModDB description doc: {modDbDescPath}");
        Assert.True(File.Exists(modDbMetaPath), $"Missing ModDB metadata doc: {modDbMetaPath}");

        var modDbDesc = File.ReadAllText(modDbDescPath);
        var modDbMeta = File.ReadAllText(modDbMetaPath);
        Assert.Contains("External Tool", modDbDesc);
        Assert.Contains("not affiliated with", modDbDesc);
        Assert.Contains("External Tool", modDbMeta);
        Assert.Contains("not affiliated with", modDbMeta);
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
        strictFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "scripts"), "*.ps1", SearchOption.AllDirectories));
        var binaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".ico" };
        strictFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "assets"), "*", SearchOption.AllDirectories)
            .Where(f => !binaryExts.Contains(Path.GetExtension(f))));
        strictFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "templates"), "*", SearchOption.AllDirectories));

        var strictForbidden = new Regex(@"(?:(?<![A-Za-z])[LS]:[\\/]|(?<![A-Za-z])[A-Za-z]:[\\/]Users[\\/]|/Users/)", RegexOptions.IgnoreCase);
        foreach (var file in strictFiles)
        {
            var text = File.ReadAllText(file);
            Assert.False(strictForbidden.IsMatch(text), $"Hardcoded personal drive/user path found in {file}");
        }

        // AGENTS.md, moddb/, and Specs.MD intentionally quote (`L:\`, `S:\`) in rule prose; forbid any concrete drive/user path.
        var concreteFiles = new List<string>
        {
            Path.Combine(RepoRoot, "AGENTS.md"),
            Path.Combine(RepoRoot, "Specs.MD")
        };
        var modDbDir = Path.Combine(RepoRoot, "moddb");
        if (Directory.Exists(modDbDir))
        {
            concreteFiles.AddRange(Directory.GetFiles(modDbDir, "*.html", SearchOption.AllDirectories));
        }
        var concreteForbidden = new Regex(@"(?:(?<![A-Za-z])[LS]:[\\/]\w|(?<![A-Za-z])[A-Za-z]:[\\/]Users[\\/]|/Users/\w)", RegexOptions.IgnoreCase);
        foreach (var file in concreteFiles)
        {
            Assert.DoesNotMatch(concreteForbidden, File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task PublishScript_StagesValidStandalonePluginBundle()
    {
        var tempOut = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_pubtest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var scriptPath = Path.Combine(RepoRoot, "scripts", "publish.ps1");
            var shell = FindPowerShellExecutable();
            var psi = new ProcessStartInfo(shell)
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-OutputRoot");
            psi.ArgumentList.Add(tempOut);

            using var proc = Process.Start(psi)!;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Assert.True(proc.ExitCode == 0, $"publish.ps1 failed:\n{stdout}\n{stderr}");

            var bundleRoot = Path.Combine(tempOut, "plugin", "vsmodtoolkit");
            Assert.True(File.Exists(Path.Combine(bundleRoot, "plugin.json")));
            Assert.True(File.Exists(Path.Combine(bundleRoot, ".claude-plugin", "plugin.json")));
            Assert.True(File.Exists(Path.Combine(bundleRoot, "assets", "logo.svg")));
            Assert.True(File.Exists(Path.Combine(bundleRoot, "bin", "mcp", "VSModToolkit.MCP.dll")));
            Assert.True(File.Exists(Path.Combine(bundleRoot, "bin", "cli", "vsmod.dll")));
            Assert.Equal(4, Directory.GetFiles(Path.Combine(bundleRoot, "skills"), "SKILL.md", SearchOption.AllDirectories).Length);
            Assert.Equal(7, Directory.GetFiles(Path.Combine(bundleRoot, "skills"), "*.md", SearchOption.AllDirectories)
                .Count(p => p.Contains($"{Path.DirectorySeparatorChar}references{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)));

            using var stagedMcp = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundleRoot, "mcp_config.json")));
            var stagedArgs = stagedMcp.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit").GetProperty("args")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
            Assert.Equal(["${PLUGIN_ROOT}/bin/mcp/VSModToolkit.MCP.dll"], stagedArgs);

            using var stagedEx = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundleRoot, ".mcp.json.example")));
            var stagedExArgs = stagedEx.RootElement.GetProperty("mcpServers").GetProperty("vsmodtoolkit").GetProperty("args")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
            Assert.Equal(["./bin/mcp/VSModToolkit.MCP.dll"], stagedExArgs);
        }
        finally
        {
            try { if (Directory.Exists(tempOut)) Directory.Delete(tempOut, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SkillReferences_ExistAndContainZeroLocalToolTokens()
    {
        var skillsRoot = Path.Combine(RepoRoot, "skills");
        var refLinkRegex = new Regex(@"\((references/[^)#\s]+\.md)\)", RegexOptions.IgnoreCase);
        var linkedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var skillFile in Directory.GetFiles(skillsRoot, "SKILL.md", SearchOption.AllDirectories))
        {
            var skillDir = Path.GetDirectoryName(skillFile)!;
            var text = File.ReadAllText(skillFile);
            foreach (Match match in refLinkRegex.Matches(text))
            {
                var relPath = match.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar);
                var target = Path.Combine(skillDir, relPath);
                Assert.True(File.Exists(target), $"Broken reference link '{match.Groups[1].Value}' in {skillFile}");
                linkedTargets.Add(Path.GetFullPath(target));
            }
        }

        Assert.Equal(7, linkedTargets.Count);

        var forbiddenTokens = new Regex(
            @"(?:\bcrapper\b|\bdryer\b|\bmutator\b|\bub-mode\b|\bserena\b|\bobsidian\b|_notes[\\/]|\brun_command\b)",
            RegexOptions.IgnoreCase);
        foreach (var mdFile in Directory.GetFiles(skillsRoot, "*.md", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(mdFile);
            Assert.DoesNotMatch(forbiddenTokens, text);
        }
    }

    private static string FindPowerShellExecutable()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var pwsh = Path.Combine(dir, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
            if (File.Exists(pwsh)) return pwsh;
        }
        return OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
    }
}
