using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.DebugBridge;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class DebugBridgeTools(DebugBridgeSessionService service)
{
    [McpServerTool(Name = "vs_audit_clone_parity", Title = "Audit Cloned Variant Parity (Client Runtime)")]
    [Description("Run a generic 5-category client-side clone-parity audit (textures/atlases, translations, property parity & unrewritten target codes, recipes/handbook, hand transform centering) on any registered VS version and mod combo, writing a YAML+Markdown report.")]
    public async Task<string> AuditCloneParity(
        [Description("Target mod domain(s) to audit, comma-separated (e.g. 'wildwildcrops').")]
        string modDomain,
        [Description("Optional active client debug session ID (if omitted, starts and stops a temporary client session automatically).")]
        string? sessionId = null,
        [Description("Optional path to target mod folder or .zip to stage when sessionId is omitted.")]
        string? modPath = null,
        [Description("Registered VS version ID or alias (defaults to the active default install).")]
        string? version = null,
        [Description("Optional comma-separated extra mod folders or .zip paths to load alongside the session.")]
        string? extraModPathsCsv = null,
        [Description("Optional path to explicit clone-map JSON array ([{source, clone, tier?, expectedScale?, expectedNutritionMul?, ignoredFields?}]).")]
        string? cloneMapPath = null,
        [Description("Optional regex fallback for auto-discovering clones when cloneMapPath is omitted.")]
        string? autoPattern = null,
        [Description("Optional output directory for the Markdown report (defaults to <cwd>/reports/).")]
        string? outputDir = null,
        [Description("Startup readiness timeout in seconds when starting a temporary client session (30-600, default 180).")]
        int timeoutSeconds = 180,
        [Description("Cancellation token for aborting the operation.")]
        CancellationToken cancellationToken = default)
    {
        var result = await service.AuditCloneParityAsync(
            modDomain, sessionId, modPath, version, extraModPathsCsv, cloneMapPath, autoPattern, outputDir, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        return FormatResult(result);
    }

    [McpServerTool(Name = "vs_debug_session", Title = "Interactive Vintage Story Sandbox Debug Session")]
    [Description("Start, inspect, interact with, probe tooltips, read live logs from, and stop an isolated loopback Vintage Story debug session (server default, client, or multiplayer).")]
    public async Task<string> DebugSession(
        [Description("Action to perform: start, status, exec, inspect, probe_tooltip, interact, wait_ticks, screenshot, record, logs, or stop.")]
        string action,
        [Description("Active session ID returned by action='start' (required for all actions except start).")]
        string? sessionId = null,
        [Description("Optional path to mod folder or .zip to stage and load into the session.")]
        string? modPath = null,
        [Description("Registered VS version ID or alias (defaults to the active default install).")]
        string? version = null,
        [Description("Session mode for action='start': server (default, headless), client, or multiplayer.")]
        string mode = "server",
        [Description("Target side for multiplayer/routing: auto (default), server, or client. Client-only interact kinds (e.g. set_active_slot, held_interact, GUI actions) fail fast on explicit side='server'.")]
        string side = "auto",
        [Description("Slash command or chat message for action='exec'.")]
        string? command = null,
        [Description("Target for action='inspect' (world, player, block, entities, weather, inventory, container, recipes, codes) or kind for action='interact' (spawn_item, give_item, drop_active, held_interact, set_block, break_block, insert_slot, move_slot, craft_grid, interact_entity, attack_entity, set_active_slot, interact_block, teleport, look_at, set_block_entity_attr, list_guis, close_guis, read_gui, click_button, confirm_character, open_gui, trigger_hotkey, set_camera_mode, set_window_size).")]
        string? target = null,
        [Description("Optional JSON object string with action-specific parameters (e.g. coordinates, itemCode, stackSize, attributesJson, holdDurationMs for held_interact, ticks & timeoutMs for wait_ticks, hideGui/outputWidth/outputHeight for screenshot, durationSeconds/fps/outputPath for record, mode/distance/fovDegrees/yaw/pitch/offsetX/Y/Z for set_camera_mode, width/height for set_window_size, withDebugInfo).")]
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
        [Description("Auto-run '/op <playerName>' for the connected sandbox client in multiplayer mode (default true).")]
        bool autoOpClient = true,
        [Description("Optional persistent sandbox world name to create and reuse across stop/start sessions (e.g. 'irrigation-repro') for verifying save/quit/reload state persistence.")]
        string? worldName = null,
        [Description("Cancellation token for aborting the operation.")]
        CancellationToken cancellationToken = default)
    {
        var act = (action ?? "").Trim().ToLowerInvariant();
        if (!TryParsePayload(payloadJson, out var payload, out var parseError))
            return parseError!;

        var result = await DispatchActionAsync(
            act, sessionId, modPath, version, mode, side, command, target, payload,
            includeInstalledModpack, extraModPathsCsv, buildCode, keepLogs, timeoutSeconds,
            maxLifetimeSeconds, autoOpClient, worldName, cancellationToken).ConfigureAwait(false);
        return result is null
            ? $"ERROR: Unsupported action '{action}'. Use start, status, exec, inspect, probe_tooltip, interact, wait_ticks, screenshot, record, logs, or stop."
            : FormatResult(result);
    }

    private static bool TryParsePayload(string? payloadJson, out JObject? payload, out string? error)
    {
        payload = null;
        error = null;
        if (string.IsNullOrWhiteSpace(payloadJson))
            return true;

        try
        {
            payload = JObject.Parse(payloadJson);
            return true;
        }
        catch (JsonException ex)
        {
            error = $"ERROR: Invalid payloadJson: {ex.Message}";
            return false;
        }
    }

    private Task<DebugSessionActionResult?> DispatchActionAsync(
        string act,
        string? sessionId,
        string? modPath,
        string? version,
        string mode,
        string side,
        string? command,
        string? target,
        JObject? payload,
        bool includeInstalledModpack,
        string? extraModPathsCsv,
        bool buildCode,
        bool keepLogs,
        int timeoutSeconds,
        int maxLifetimeSeconds,
        bool autoOpClient,
        string? worldName,
        CancellationToken cancellationToken)
    {
        var sid = sessionId ?? "";
        var handlers = new Dictionary<string, Func<Task<DebugSessionActionResult?>>>(StringComparer.Ordinal)
        {
            ["start"] = () => Wrap(service.StartSessionAsync(
                BuildStartRequest(modPath, version, mode, includeInstalledModpack, extraModPathsCsv, buildCode, keepLogs, timeoutSeconds, maxLifetimeSeconds, autoOpClient, worldName),
                cancellationToken)),
            ["status"] = () => Wrap(service.GetStatusAsync(sid, side, cancellationToken)),
            ["exec"] = () => DispatchExecAsync(sid, command, side, payload, cancellationToken),
            ["inspect"] = () => Wrap(service.InspectAsync(sid, target ?? "world", payload, side, cancellationToken)),
            ["probe_tooltip"] = () => DispatchProbeTooltipAsync(sid, payload, side, cancellationToken),
            ["interact"] = () => DispatchInteractAsync(sid, target, payload, side, cancellationToken),
            ["wait_ticks"] = () => Wrap(service.WaitTicksAsync(sid, payload?.Value<int?>("ticks") ?? 10, side, cancellationToken, payload?.Value<int?>("timeoutMs"))),
            ["screenshot"] = () => Wrap(service.CaptureScreenshotAsync(sid, payload?.Value<string>("outputPath"), payload, cancellationToken)),
            ["record"] = () => Wrap(service.RecordVideoAsync(sid, payload?.Value<string>("outputPath"), payload, cancellationToken)),
            ["logs"] = () => Task.FromResult<DebugSessionActionResult?>(service.GetLogs(sid)),
            ["stop"] = () => Wrap(service.StopSessionAsync(sid, cancellationToken))
        };

        return handlers.TryGetValue(act, out var handler)
            ? handler()
            : Task.FromResult<DebugSessionActionResult?>(null);
    }

    private static async Task<DebugSessionActionResult?> Wrap(Task<DebugSessionActionResult> task) =>
        await task.ConfigureAwait(false);

    private static DebugSessionStartRequest BuildStartRequest(
        string? modPath,
        string? version,
        string mode,
        bool includeInstalledModpack,
        string? extraModPathsCsv,
        bool buildCode,
        bool keepLogs,
        int timeoutSeconds,
        int maxLifetimeSeconds,
        bool autoOpClient,
        string? worldName)
    {
        var extraMods = string.IsNullOrWhiteSpace(extraModPathsCsv)
            ? null
            : extraModPathsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new DebugSessionStartRequest(
            modPath, version, mode, includeInstalledModpack, extraMods, buildCode, keepLogs, timeoutSeconds, maxLifetimeSeconds, autoOpClient, worldName);
    }

    private Task<DebugSessionActionResult?> DispatchProbeTooltipAsync(string sid, JObject? payload, string side, CancellationToken cancellationToken)
    {
        if (payload is null)
            return Task.FromResult<DebugSessionActionResult?>(
                new DebugSessionActionResult(false, "probe_tooltip", sid, "probe_tooltip requires payloadJson, e.g. {\"itemCode\":\"game:seeds-flax\"} or {\"useActiveSlot\":true}."));

        return Wrap(service.ProbeTooltipAsync(sid, payload, side, cancellationToken));
    }

    private Task<DebugSessionActionResult?> DispatchExecAsync(string sid, string? command, string side, JObject? payload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command))
            return Task.FromResult<DebugSessionActionResult?>(
                new DebugSessionActionResult(false, "exec", sid, "'command' is required for action='exec'."));

        return Wrap(service.ExecuteCommandAsync(sid, command, side, payload?.Value<int?>("waitMs") ?? 0, cancellationToken));
    }

    private Task<DebugSessionActionResult?> DispatchInteractAsync(string sid, string? target, JObject? payload, string side, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(target))
            return Task.FromResult<DebugSessionActionResult?>(
                new DebugSessionActionResult(false, "interact", sid, "'target' (interaction kind) is required for action='interact'."));

        return Wrap(service.InteractAsync(sid, target, payload, side, cancellationToken));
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
                sb.AppendLine($"- Session: `{result.SessionId}`");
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

        AppendLogSummary(sb, "Server/Main Logs", result.LogReport);
        AppendLogSummary(sb, "Client Logs", result.ClientLogReport);
        return sb.ToString().TrimEnd();
    }

    private static void AppendLogSummary(StringBuilder sb, string heading, Logging.LogAnalysisReport? report)
    {
        if (report is null) return;
        sb.AppendLine();
        sb.AppendLine($"## {heading}");
        sb.AppendLine($"- Crashes: {report.CrashCount}, Target errors: {report.TargetModErrorCount}, Background errors: {report.BackgroundErrorCount}, Loaded mods: {report.LoadedModIds.Count}");
    }
}
