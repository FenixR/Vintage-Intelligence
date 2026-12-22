using System.ComponentModel;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using VSModToolkit.CLI;
using VSModToolkit.Core;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.Tests;

public sealed class McpAndCliParityTests : IDisposable
{
    private readonly string _tempRoot;

    public McpAndCliParityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_parity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void CliRunner_DiscoversEveryCoreMcpServerTool_WithDescriptions()
    {
        var coreAssembly = typeof(InstallTools).Assembly;
        var expectedTools = coreAssembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.Attr is not null)
            .ToList();

        Assert.Equal(14, expectedTools.Count);

        var discovered = CliRunner.DiscoverTools(coreAssembly);
        Assert.Equal(expectedTools.Count, discovered.Count);

        foreach (var (method, attr) in expectedTools)
        {
            var toolName = attr!.Name ?? method.Name;
            Assert.True(discovered.ContainsKey(toolName), $"CLI missing tool '{toolName}'");
            var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
            Assert.False(string.IsNullOrWhiteSpace(desc), $"Tool '{toolName}' missing [Description]");
            foreach (var p in method.GetParameters())
            {
                var pDesc = p.GetCustomAttribute<DescriptionAttribute>()?.Description;
                Assert.False(string.IsNullOrWhiteSpace(pDesc), $"Tool '{toolName}' param '{p.Name}' missing [Description]");
            }
        }
    }

    [Fact]
    public void CliRunner_InvokesToolsViaCamelCaseJsonAndFlags_AndRejectsUnknownArgs()
    {
        var home = Path.Combine(_tempRoot, "home");
        var services = new ServiceCollection()
            .AddVsModToolkitCore(home)
            .BuildServiceProvider();
        var runner = new CliRunner(services);

        var listRes = runner.Execute(["list-tools"]);
        Assert.Equal(0, listRes.ExitCode);
        Assert.Contains("vs_list_installs", listRes.Output);
        Assert.Contains("vs_decompile_type", listRes.Output);
        Assert.Contains("vs_scaffold_mod", listRes.Output);
        Assert.Contains("vs_validate_mod", listRes.Output);
        Assert.Contains("vs_simulate_patches", listRes.Output);
        Assert.Contains("vs_run_smoke_test", listRes.Output);
        Assert.Contains("vs_analyze_logs", listRes.Output);
        Assert.Contains("vs_diff_versions", listRes.Output);
        Assert.Contains("vs_export_merged_assets", listRes.Output);
        Assert.Contains("vs_package_mod", listRes.Output);

        var diffHelpRes = runner.Execute(["vs_diff_versions", "--help"]);
        Assert.Equal(0, diffHelpRes.ExitCode);
        Assert.Contains("fromVersion", diffHelpRes.Output);
        Assert.Contains("modPath", diffHelpRes.Output);

        var helpRes = runner.Execute(["vs_search_api", "--help"]);
        Assert.Equal(0, helpRes.ExitCode);
        Assert.Contains("assemblyName", helpRes.Output);

        var badFlagRes = runner.Execute(["vs_search_api", "--unknown_param", "foo"]);
        Assert.NotEqual(0, badFlagRes.ExitCode);
        Assert.Contains("unknown_param", badFlagRes.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("query", badFlagRes.Output);

        var badJsonRes = runner.Execute(["vs_search_api", "--args", """{"snake_case_bad":"x"}"""]);
        Assert.NotEqual(0, badJsonRes.ExitCode);
        Assert.Contains("snake_case_bad", badJsonRes.Output);

        // Register a fake install using --args JSON with camelCase params
        var fakeVs = Path.Combine(_tempRoot, "vs_cli");
        Directory.CreateDirectory(fakeVs);
        File.Copy(typeof(McpAndCliParityTests).Assembly.Location, Path.Combine(fakeVs, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(fakeVs, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var argsJson = Newtonsoft.Json.JsonConvert.SerializeObject(new { gamePath = fakeVs, alias = "cli_test", setAsDefault = true });
        var regRes = runner.Execute(["vs_register_install", "--args", argsJson]);
        Assert.Equal(0, regRes.ExitCode);
        Assert.Contains("cli_test", regRes.Output);

        var installsRes = runner.Execute(["vs_list_installs"]);
        Assert.Equal(0, installsRes.ExitCode);
        Assert.Contains("cli_test", installsRes.Output);

        // Tool returning ERROR: must map to non-zero ExitCode
        var missingInstallRes = runner.Execute(["vs_register_install", "--gamePath", Path.Combine(_tempRoot, "does_not_exist")]);
        Assert.NotEqual(0, missingInstallRes.ExitCode);
        Assert.StartsWith("ERROR:", missingInstallRes.Output);

        // Bare non-bool flag must report missing value cleanly
        var bareIntFlagRes = runner.Execute(["vs_search_api", "--limit"]);
        Assert.NotEqual(0, bareIntFlagRes.ExitCode);
        Assert.Contains("Missing value", bareIntFlagRes.Output, StringComparison.OrdinalIgnoreCase);

        // JSON null for a value-type parameter with default must preserve default instead of turning into 0
        var nullDefaultRes = runner.Execute(["vs_search_api", "--args", """{"limit":null}"""]);
        Assert.Equal(0, nullDefaultRes.ExitCode);
    }

    [Fact]
    public void ServiceCollectionExtensions_ResolvesAllToolTypesAndMcpServer()
    {
        var home = Path.Combine(_tempRoot, "home_di");
        var services = new ServiceCollection();
        services.AddVsModToolkitCore(home);
        services.AddMcpServer().WithToolsFromAssembly(typeof(InstallTools).Assembly);

        using var provider = services.BuildServiceProvider();
        var toolTypes = typeof(InstallTools).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .ToList();

        Assert.NotEmpty(toolTypes);
        foreach (var tt in toolTypes)
        {
            var instance = ActivatorUtilities.CreateInstance(provider, tt);
            Assert.NotNull(instance);
        }
    }

    [McpServerToolType]
    public sealed class SyntheticCliToolHost
    {
        [McpServerTool(Name = "synth_static_tool", Title = "Static Tool")]
        [Description("Static tool test.")]
        public static string StaticEcho([Description("Text to echo.")] string text) => $"STATIC:{text}";

        [McpServerTool(Name = "synth_valuetask_ct", Title = "ValueTask + CT Tool")]
        [Description("ValueTask tool with CancellationToken.")]
        public ValueTask<string> ValueTaskEcho(
            [Description("Message.")] string msg,
            CancellationToken ct = default) => ValueTask.FromResult($"VT:{msg}:{ct.CanBeCanceled}");
    }

    [Fact]
    public void CliRunner_SupportsStaticTools_ValueTask_AndCancellationToken()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var runner = new CliRunner(services, typeof(SyntheticCliToolHost).Assembly);

        var staticRes = runner.Execute(["synth_static_tool", "--text", "hello"]);
        Assert.Equal(0, staticRes.ExitCode);
        Assert.Equal("STATIC:hello", staticRes.Output);

        using var cts = new CancellationTokenSource();
        var vtRes = runner.Execute(["synth_valuetask_ct", "--msg", "ping"], cts.Token);
        Assert.Equal(0, vtRes.ExitCode);
        Assert.Equal("VT:ping:True", vtRes.Output);

        // CancellationToken must not appear as a CLI flag in --help
        var helpRes = runner.Execute(["synth_valuetask_ct", "--help"]);
        Assert.Equal(0, helpRes.ExitCode);
        Assert.Contains("--msg", helpRes.Output);
        Assert.DoesNotContain("--ct", helpRes.Output);
    }
}
