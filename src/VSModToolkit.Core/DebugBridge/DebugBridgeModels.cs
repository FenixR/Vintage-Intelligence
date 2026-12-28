using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Logging;

namespace VSModToolkit.Core.DebugBridge;

public sealed record DebugSessionDescriptor(
    string SessionId,
    int Pid,
    int? CompanionPid,
    string Mode,
    string TargetVersion,
    string? ModId,
    string? ModSide,
    int? ServerPort,
    int? ClientPort,
    string Token,
    string RunDir,
    string DataPath,
    string LogPath,
    string? ClientLogPath,
    string? ClientWorldName,
    DateTime CreatedUtc,
    DateTime ExpiresAtUtc,
    bool KeepLogs,
    bool KeepWorld = false);

public sealed record DebugSessionStartRequest(
    string? ModPath = null,
    string? Version = null,
    string Mode = "server",
    bool IncludeInstalledModpack = false,
    IReadOnlyList<string>? ExtraModPaths = null,
    bool BuildCode = true,
    bool KeepLogs = false,
    int TimeoutSeconds = 120,
    int MaxLifetimeSeconds = 600,
    bool AutoOpClient = true,
    string? WorldName = null);

public sealed record DebugBridgeResponse(
    bool Ok,
    string? Side,
    JToken? Data,
    string? Error,
    string? ExceptionType,
    string? StackTrace);

public sealed record DebugSessionActionResult(
    bool IsSuccess,
    string Action,
    string? SessionId,
    string Summary,
    JToken? Data = null,
    LogAnalysisReport? LogReport = null,
    LogAnalysisReport? ClientLogReport = null);
