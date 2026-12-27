using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.DebugBridge;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class DebugBridgeTools
{
    private readonly DebugBridgeSessionService _service;

    public DebugBridgeTools(DebugBridgeSessionService service)
    {
        _service = service;
    }

    [McpServerTool(Name = "vs_debug_session", Title = "Interactive Vintage Story Sandbox Debug Session")]
    [Description("Start, inspect, interact with, probe tooltips, read live logs from, and stop an isolated loopback Vintage Story debug session (server default, client, or multiplayer).")]
    public async Task<string> DebugSession(
        [Description("Action to perform: start, status, exec, inspect, probe_tooltip, interact, wait_ticks, screenshot, logs, or stop.")]
        string action,
        [Description("Active session ID returned by action='start' (required for all actions except start).")]
        string? sessionId = null,
        [Description("Optional path to mod folder or .zip to stage and load into the session.")]
        string? modPath = null,
        [Description("Registered VS version ID or alias (defaults to the active default install).")]
        string? version = null,
        [Description("Session mode for action='start': server (default, headless), client, or multiplayer.")]
        string mode = "server",
        [Description("Target side for multiplayer/routing: auto (default), server, or client.")]
        string side = "auto",
        [Description("Slash command or chat message for action='exec'.")]
        string? command = null,
        [Description("Target for action='inspect' (world, player, block, entities, weather, inventory, recipes) or kind for action='interact' (spawn_item, give_item, drop_active, held_interact, set_block, break_block, insert_slot, set_active_slot, interact_block, teleport, look_at, set_block_entity_attr, list_guis, close_guis, read_gui, click_button, confirm_character, open_gui, trigger_hotkey).")]
        string? target = null,
        [Description("Optional JSON object string with action-specific parameters (e.g. coordinates, itemCode, stackSize, attributesJson, ticks, withDebugInfo).")]
        string? payloadJson = null,
        [Description("Also add the install's configured modPaths via --addModPath (default false).")]
        bool includeInstalledModpack = false,
        [Description("Optional comma-separated extra mod folders or .zip paths to load alongside the session.")]
        string? extraModPathsCsv = null,
        [Description("Compile any .csproj found inside modPath before launching (default true).")]
        bool buildCode = true,
        [Description("Retain compact logs/ after session stop (default false).")]
        bool keepLogs = false,
        [Description("Startup readiness timeout in seconds (15-600, default 120).")]
        int timeoutSeconds = 120,
        [Description("Maximum session lifetime in seconds before watchdog auto-stop (30-1800, default 600).")]
        int maxLifetimeSeconds = 600,
        [Description("Cancellation token for aborting the operation.")]
        CancellationToken cancellationToken = default)
    {
        var act = (action ?? "").Trim().ToLowerInvariant();
        if (act is not ("start" or "status" or "exec" or "inspect" or "probe_tooltip" or "interact" or "wait_ticks" or "screenshot" or "logs" or "stop"))
        {
            return $"ERROR: Unsupported action '{action}'. Use start, status, exec, inspect, probe_tooltip, interact, wait_ticks, screenshot, logs, or stop.";
        }

        JObject? payload = null;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try
            {
                payload = JObject.Parse(payloadJson);
            }
            catch (JsonException ex)
            {
                return $"ERROR: Invalid payloadJson: {ex.Message}";
            }
        }

        DebugSessionActionResult result;
        switch (act)
        {
            case "start":
                var extraMods = string.IsNullOrWhiteSpace(extraModPathsCsv)
                    ? null
                    : extraModPathsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                result = await _service.StartSessionAsync(
                    new DebugSessionStartRequest(
                        modPath,
                        version,
                        mode,
                        includeInstalledModpack,
                        extraMods,
                        buildCode,
                        keepLogs,
                        timeoutSeconds,
                        maxLifetimeSeconds),
                    cancellationToken).ConfigureAwait(false);
                break;

            case "status":
                result = await _service.GetStatusAsync(sessionId ?? "", side, cancellationToken).ConfigureAwait(false);
                break;

            case "exec":
                if (string.IsNullOrWhiteSpace(command))
                {
                    return "ERROR: 'command' is required for action='exec'.";
                }
                var waitMs = payload?.Value<int?>("waitMs") ?? 0;
                result = await _service.ExecuteCommandAsync(sessionId ?? "", command, side, waitMs, cancellationToken).ConfigureAwait(false);
                break;

            case "inspect":
                result = await _service.InspectAsync(sessionId ?? "", target ?? "world", payload, side, cancellationToken).ConfigureAwait(false);
                break;

            case "probe_tooltip":
                result = await _service.ProbeTooltipAsync(sessionId ?? "", payload, side, cancellationToken).ConfigureAwait(false);
                break;

            case "interact":
                if (string.IsNullOrWhiteSpace(target))
                {
                    return "ERROR: 'target' (interaction kind) is required for action='interact'.";
                }
                result = await _service.InteractAsync(sessionId ?? "", target, payload, side, cancellationToken).ConfigureAwait(false);
                break;

            case "wait_ticks":
                var ticks = payload?.Value<int?>("ticks") ?? 10;
                result = await _service.WaitTicksAsync(sessionId ?? "", ticks, side, cancellationToken).ConfigureAwait(false);
                break;

            case "screenshot":
                var outputPath = payload?.Value<string>("outputPath");
                result = await _service.CaptureScreenshotAsync(sessionId ?? "", outputPath, payload, cancellationToken).ConfigureAwait(false);
                break;

            case "logs":
                result = _service.GetLogs(sessionId ?? "");
                break;

            default:
                result = await _service.StopSessionAsync(sessionId ?? "", cancellationToken).ConfigureAwait(false);
                break;
        }

        return FormatResult(result);
    }

    private static string FormatResult(DebugSessionActionResult result)
    {
        var sb = new StringBuilder();
        if (!result.IsSuccess)
        {
            sb.AppendLine($"ERROR: {result.Summary}");
        }
        else
        {
            sb.AppendLine($"# Debug Session ({result.Action}): OK");
            if (!string.IsNullOrWhiteSpace(result.SessionId))
            {
                sb.AppendLine($"- Session: `{result.SessionId}`");
            }
            sb.AppendLine($"- Summary: {result.Summary}");
        }

        if (result.Data is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Data");
            sb.AppendLine("```json");
            sb.AppendLine(result.Data.ToString(Formatting.Indented));
            sb.AppendLine("```");
        }

        if (result.LogReport is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"## Server/Main Logs");
            sb.AppendLine($"- Crashes: {result.LogReport.CrashCount}, Target errors: {result.LogReport.TargetModErrorCount}, Background errors: {result.LogReport.BackgroundErrorCount}, Loaded mods: {result.LogReport.LoadedModIds.Count}");
        }

        if (result.ClientLogReport is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"## Client Logs");
            sb.AppendLine($"- Crashes: {result.ClientLogReport.CrashCount}, Target errors: {result.ClientLogReport.TargetModErrorCount}, Background errors: {result.ClientLogReport.BackgroundErrorCount}, Loaded mods: {result.ClientLogReport.LoadedModIds.Count}");
        }

        return sb.ToString().TrimEnd();
    }
}
