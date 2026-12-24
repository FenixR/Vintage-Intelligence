using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Smoke;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class SmokeTools
{
    private readonly SandboxSmokeRunnerService _runner;

    public SmokeTools(SandboxSmokeRunnerService runner)
    {
        _runner = runner;
    }

    [McpServerTool(Name = "vs_run_smoke_test", Title = "Run Isolated Vintage Story Sandbox Smoke Test")]
    [Description(
        "Launch a real Vintage Story headless server (VintagestoryServer.exe) or client test world (Vintagestory.exe) inside an isolated sandbox/ directory " +
        "(BR-07), with zero-copy --addModPath modpack layering, automatic C# .csproj staging, BR-08 Client-mod-on-Server refusal, and modid-attributed post-launch log analysis.")]
    public string RunSmokeTest(
        [Description("Path to unpacked mod directory or packaged .zip mod archive to smoke-test.")] string modPath,
        [Description("Optional registered Vintage Story version or alias.")] string? version = null,
        [Description("Smoke test mode: 'server' (default, headless VintagestoryServer.exe), 'client' (Vintagestory.exe test world), or 'multiplayer' (isolated headless server + connected client on loopback).")] string mode = "server",
        [Description("If true, also layer all registered ModPaths from the VS install via zero-copy --addModPath (default false).")] bool includeInstalledModpack = false,
        [Description("Optional semicolon-separated paths to extra modpack folders or individual mod folders/.zips to layer via --addModPath.")] string? extraModPathsCsv = null,
        [Description("Maximum seconds to wait for startup readiness before terminating (15-600, default 90).")] int timeoutSeconds = 90,
        [Description("Compile any top-level .csproj into the staged mod folder before launching (default true).")] bool buildCode = true,
        [Description("Retain the compact sandbox/runs/<id>/logs folder after completion (default false; heavy world data is always deleted).")] bool keepLogs = false,
        [Description("If true, fail even when errors are attributed to background modpack mods rather than the target mod (default false).")] bool failOnBackgroundErrors = false,
        [Description("Semicolon- or newline-separated slash commands sent to headless ServerConsole stdin after readiness (e.g. '/time set day; /weather setpattern rain'). Supported in server and multiplayer modes.")] string? serverCommands = null,
        [Description("Seconds to dwell after sending serverCommands so output and errors flush before shutdown (0-30, default 2).")] int commandWaitSeconds = 2,
        [Description("Keep the sandbox server/client open after readiness for manual inspection until closed or timeoutSeconds (max 600s) elapses.")] bool keepOpen = false)
    {
        try
        {
            var extraPaths = string.IsNullOrWhiteSpace(extraModPathsCsv)
                ? null
                : extraModPathsCsv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var parsedCommands = SandboxSmokeRunnerService.ParseServerCommands(serverCommands);

            var report = _runner.RunSmokeTest(new SmokeRunRequest(
                ModPath: modPath,
                Version: version,
                Mode: mode,
                IncludeInstalledModpack: includeInstalledModpack,
                ExtraModPaths: extraPaths,
                TimeoutSeconds: timeoutSeconds,
                BuildCode: buildCode,
                KeepLogs: keepLogs,
                FailOnBackgroundErrors: failOnBackgroundErrors,
                ServerCommands: parsedCommands,
                CommandWaitSeconds: commandWaitSeconds,
                KeepOpen: keepOpen));

            var sb = new StringBuilder();
            var status = report.Outcome switch
            {
                SmokeOutcome.Completed when report.IsSuccess => "PASS",
                SmokeOutcome.ClientAuthRequired => "AUTH_REQUIRED",
                _ => "FAIL"
            };

            sb.AppendLine(
                $"[{status} | Outcome: {report.Outcome} | Mode: {report.Mode} | Mod: {report.ModId ?? "unknown"} (side={report.ModSide ?? "?"}) | " +
                $"Target: {report.TargetVersion} | Duration: {report.DurationSeconds:F2}s | Exit: {report.ExitCode?.ToString() ?? "-"}]");
            sb.AppendLine(report.SummaryMessage);

            if (report.LogsRetained && !string.IsNullOrWhiteSpace(report.SandboxLogPath))
            {
                sb.AppendLine($"Retained logs: `{report.SandboxLogPath}`");
            }

            if (report.ExecutedCommands is { Count: > 0 })
            {
                sb.AppendLine();
                sb.AppendLine("## Server Commands");
                foreach (var cmd in report.ExecutedCommands)
                {
                    sb.AppendLine($"- `{cmd}`");
                }
                if (!string.IsNullOrWhiteSpace(report.CommandOutputExcerpt))
                {
                    sb.AppendLine();
                    sb.AppendLine("```text");
                    sb.AppendLine(report.CommandOutputExcerpt);
                    sb.AppendLine("```");
                }
            }

            if (report.LogReport is not null)
            {
                sb.AppendLine();
                if (report.ClientLogReport is not null)
                {
                    sb.AppendLine("## Server Logs");
                }
                sb.AppendLine(LogTools.FormatReport(report.LogReport, onlyTargetMod: false, maxFindings: 50));
            }

            if (report.ClientLogReport is not null)
            {
                sb.AppendLine();
                sb.AppendLine("## Client Logs");
                sb.AppendLine(LogTools.FormatReport(report.ClientLogReport, onlyTargetMod: false, maxFindings: 50));
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
