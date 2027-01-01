using System.Security;
using System.Security.Cryptography;
using System.Text;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Shared;

namespace VSModToolkit.Core.DebugBridge;

public static class DebugBridgeModTemplate
{
    public const string ModId = "vsmodtoolkitbridge";
    public const string AssemblyName = "VSModToolkitBridge";
    public const int DefaultMainThreadTimeoutMs = 15_000;
    public const int MaxWaitTicksTimeoutMs = 120_000;

    public static int ComputeWaitTicksTimeoutMs(int targetTicks, int? requestedTimeoutMs = null)
    {
        var clampedTicks = Math.Clamp(targetTicks, 1, 200);
        var autoTimeout = Math.Max(DefaultMainThreadTimeoutMs, Math.Min(clampedTicks * 150, MaxWaitTicksTimeoutMs));
        return Math.Clamp(requestedTimeoutMs ?? autoTimeout, 1_000, MaxWaitTicksTimeoutMs);
    }

    public static string BuildModInfoJson() => """
        {
          "type": "code",
          "modid": "vsmodtoolkitbridge",
          "name": "VSModToolkit Loopback Debug Bridge",
          "authors": ["VSModToolkit"],
          "description": "On-demand local-only loopback debug bridge for sandbox inspection and testing.",
          "version": "1.0.0",
          "side": "Universal"
        }
        """;

    public static string ComputeTemplateHash()
    {
        var payload = BuildModInfoJson() + "\n---\n" + BuildSourceCode();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    public static string BuildCsproj(VsInstallProfile profile) =>
        ModTemplateHelpers.BuildCsproj(profile, AssemblyName);

    public static string BuildSourceCode() => """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Net.Sockets;
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using System.Security.Cryptography;
        using System.Text;
        using System.Text.RegularExpressions;
        using System.Threading;
        using System.Threading.Tasks;
        using Newtonsoft.Json;
        using Newtonsoft.Json.Linq;
        using Vintagestory.API.Client;
        using Vintagestory.API.Common;
        using Vintagestory.API.Common.Entities;
        using Vintagestory.API.Config;
        using Vintagestory.API.Datastructures;
        using Vintagestory.API.MathTools;
        using Vintagestory.API.Server;

        namespace VSModToolkitBridge
        {
            public sealed class DebugBridgeModSystem : ModSystem
            {
                private const int MaxBodyBytes = 256 * 1024;
                private const int MainThreadTimeoutMs = 15000;

                private ICoreAPI _api;
                private ICoreServerAPI _sapi;
                private object _capiObj;
                private string _sideName;
                private string _phase = "Initializing";
                private bool _ready;
                private byte[] _tokenBytes;
                private TcpListener _listener;
                private CancellationTokenSource _cts;
                private DateTime _startedUtc;
                private long _lastActivityTicks;
                private int _maxLifetimeSec;
                private int _idleTimeoutSec;
                private int _disposed;
                private float? _savedMasterSoundLevel;
                private readonly SemaphoreSlim _guiGate = new SemaphoreSlim(1, 1);

                public override double ExecuteOrder()
                {
                    return double.MaxValue;
                }

                public override void StartServerSide(ICoreServerAPI api)
                {
                    if (!ShouldActivateForSide("server")) return;
                    _api = api;
                    _sapi = api;
                    _sideName = "server";
                    _phase = "Starting";
                    StartListener(api);
                    api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
                    {
                        _phase = "RunGame";
                        _ready = true;
                    });
                }

                public override void StartClientSide(ICoreClientAPI api)
                {
                    if (!ShouldActivateForSide("client")) return;
                    StartClientSideImpl(api);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private void StartClientSideImpl(ICoreClientAPI api)
                {
                    _api = api;
                    _capiObj = api;
                    _sideName = "client";
                    _phase = "Starting";
                    MuteClientAudio();
                    StartListener(api);
                    api.Event.LevelFinalize += () =>
                    {
                        _phase = "LevelFinalize";
                        _ready = true;
                        MuteClientAudio();
                    };
                }

                private static object GetScreenManagerPlatform()
                {
                    Type smType = null;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        smType = asm.GetType("Vintagestory.Client.NoObf.ScreenManager", false);
                        if (smType != null) break;
                    }
                    if (smType == null) return null;
                    var platformProp = smType.GetProperty("Platform", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var platformField = smType.GetField("Platform", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    return platformProp != null ? platformProp.GetValue(null) : platformField?.GetValue(null);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private void MuteClientAudio()
                {
                    try
                    {
                        var platform = GetScreenManagerPlatform();
                        var prop = platform?.GetType().GetProperty("MasterSoundLevel", BindingFlags.Instance | BindingFlags.Public);
                        if (prop == null) return;
                        if (!_savedMasterSoundLevel.HasValue && prop.GetValue(platform) is float current)
                        {
                            _savedMasterSoundLevel = current;
                        }
                        prop.SetValue(platform, 0f);
                    }
                    catch { }
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private void RestoreClientAudio()
                {
                    try
                    {
                        if (!_savedMasterSoundLevel.HasValue) return;
                        var platform = GetScreenManagerPlatform();
                        var prop = platform?.GetType().GetProperty("MasterSoundLevel", BindingFlags.Instance | BindingFlags.Public);
                        prop?.SetValue(platform, _savedMasterSoundLevel.Value);
                    }
                    catch { }
                }

                public override void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                    RestoreClientAudio();
                    try { _cts?.Cancel(); } catch { }
                    try { _listener?.Stop(); } catch { }
                    try { _cts?.Dispose(); } catch { }
                    base.Dispose();
                }

                private static bool ShouldActivateForSide(string side)
                {
                    var portVar = Environment.GetEnvironmentVariable(side == "client" ? "VSMOD_BRIDGE_CLIENT_PORT" : "VSMOD_BRIDGE_SERVER_PORT")
                                  ?? Environment.GetEnvironmentVariable("VSMOD_BRIDGE_PORT");
                    if (!int.TryParse(portVar, out var port) || port <= 0 || port > 65535)
                    {
                        return false;
                    }

                    var token = Environment.GetEnvironmentVariable("VSMOD_BRIDGE_TOKEN");
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        return false;
                    }

                    var onlySide = Environment.GetEnvironmentVariable("VSMOD_BRIDGE_SIDE");
                    if (!string.IsNullOrWhiteSpace(onlySide) &&
                        !string.Equals(onlySide, "both", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(onlySide, side, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    return true;
                }

                private void StartListener(ICoreAPI api)
                {
                    var portVar = Environment.GetEnvironmentVariable(_sideName == "client" ? "VSMOD_BRIDGE_CLIENT_PORT" : "VSMOD_BRIDGE_SERVER_PORT")
                                  ?? Environment.GetEnvironmentVariable("VSMOD_BRIDGE_PORT");
                    if (!int.TryParse(portVar, out var port) || port <= 0 || port > 65535) return;

                    var token = Environment.GetEnvironmentVariable("VSMOD_BRIDGE_TOKEN");
                    if (string.IsNullOrWhiteSpace(token)) return;

                    _tokenBytes = Encoding.UTF8.GetBytes(token);
                    _maxLifetimeSec = ParseClampedEnv("VSMOD_BRIDGE_MAX_LIFETIME_SEC", 600, 30, 1800);
                    _idleTimeoutSec = ParseClampedEnv("VSMOD_BRIDGE_IDLE_TIMEOUT_SEC", 300, 30, 1800);
                    _startedUtc = DateTime.UtcNow;
                    Interlocked.Exchange(ref _lastActivityTicks, _startedUtc.Ticks);

                    _cts = new CancellationTokenSource();
                    _listener = new TcpListener(IPAddress.Loopback, port);
                    _listener.Start();

                    var ct = _cts.Token;
                    Task.Run(() => AcceptLoopAsync(ct), ct);
                    Task.Run(() => WatchdogLoopAsync(ct), ct);
                    api.Logger?.Notification($"[VSModToolkitBridge] Listening on 127.0.0.1:{port} ({_sideName})");
                }

                private static int ParseClampedEnv(string name, int fallback, int min, int max)
                {
                    var raw = Environment.GetEnvironmentVariable(name);
                    if (!int.TryParse(raw, out var value)) return fallback;
                    if (value < min) return min;
                    if (value > max) return max;
                    return value;
                }

                private async Task WatchdogLoopAsync(CancellationToken ct)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(5000, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        var now = DateTime.UtcNow;
                        var lastActivity = new DateTime(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);
                        if ((now - _startedUtc).TotalSeconds >= _maxLifetimeSec ||
                            (now - lastActivity).TotalSeconds >= _idleTimeoutSec)
                        {
                            TriggerSelfShutdown();
                            return;
                        }
                    }
                }

                private void TriggerSelfShutdown()
                {
                    try
                    {
                        if (_sapi != null)
                        {
                            _sapi.Event.EnqueueMainThreadTask(() => _sapi.Server.ShutDown(), "vsmodbridge-watchdog");
                        }
                        else if (_api is ICoreClientAPI capi && capi.IsSinglePlayer)
                        {
                            capi.Event.EnqueueMainThreadTask(() =>
                            {
                                try { LeaveAndSaveSinglePlayerWorld(capi); }
                                finally { Environment.Exit(0); }
                            }, "vsmodbridge-shutdown");
                        }
                        else
                        {
                            Environment.Exit(0);
                        }
                    }
                    catch
                    {
                        Environment.Exit(0);
                    }
                }

                private static void LeaveAndSaveSinglePlayerWorld(ICoreClientAPI capi)
                {
                    var game = capi.World;
                    if (game == null) return;
                    var gt = game.GetType();
                    try
                    {
                        var sendLeave = gt.GetMethod("SendLeave", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                        sendLeave?.Invoke(game, new object[] { 0 });
                    }
                    catch { }

                    var destroy2 = gt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .FirstOrDefault(m => m.Name == "DestroyGameSession" && m.GetParameters().Length == 2);
                    if (destroy2 != null)
                    {
                        var exitModeType = destroy2.GetParameters()[1].ParameterType;
                        var exitModeVal = exitModeType.IsEnum ? Enum.Parse(exitModeType, "SoftExit") : null;
                        destroy2.Invoke(game, new object[] { false, exitModeVal! });
                        WaitForSinglePlayerServerStop(game);
                        return;
                    }

                    var destroy1 = gt.GetMethod("DestroyGameSession", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
                    destroy1?.Invoke(game, new object[] { false });
                    WaitForSinglePlayerServerStop(game);
                }

                private static void WaitForSinglePlayerServerStop(object game)
                {
                    var gt = game.GetType();
                    var platform = gt.GetProperty("Platform", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(game)
                                   ?? gt.GetField("Platform", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(game);
                    var isRunningProp = platform?.GetType().GetProperty("IsServerRunning", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (isRunningProp == null) { Thread.Sleep(2000); return; }

                    var deadline = DateTime.UtcNow.AddSeconds(12);
                    while (DateTime.UtcNow < deadline)
                    {
                        if (isRunningProp.GetValue(platform) is bool running && !running) return;
                        Thread.Sleep(50);
                    }
                }

                private async Task AcceptLoopAsync(CancellationToken ct)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        TcpClient client;
                        try
                        {
                            client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }
                        catch
                        {
                            if (ct.IsCancellationRequested) return;
                            continue;
                        }

                        _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                    }
                }

                private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
                {
                    using (client)
                    {
                        try
                        {
                            var remote = client.Client.RemoteEndPoint as IPEndPoint;
                            if (remote == null || !IPAddress.IsLoopback(remote.Address))
                            {
                                await WriteJsonResponseAsync(client.GetStream(), 403, ErrorPayload("Loopback connections only."), ct).ConfigureAwait(false);
                                return;
                            }

                            var stream = client.GetStream();
                            var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                            if (req == null)
                            {
                                await WriteJsonResponseAsync(client.GetStream(), 400, ErrorPayload("Invalid HTTP request."), ct).ConfigureAwait(false);
                                return;
                            }

                            if (!IsAuthorized(req.AuthorizationHeader))
                            {
                                await WriteJsonResponseAsync(stream, 401, ErrorPayload("Unauthorized."), ct).ConfigureAwait(false);
                                return;
                            }

                            Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
                            var (status, payload) = await RouteAsync(req, ct).ConfigureAwait(false);
                            await WriteJsonResponseAsync(stream, status, payload, ct).ConfigureAwait(false);

                            if (string.Equals(req.Path, "/shutdown", StringComparison.OrdinalIgnoreCase) && status == 200)
                            {
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(150).ConfigureAwait(false);
                                    TriggerSelfShutdown();
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                await WriteJsonResponseAsync(
                                    client.GetStream(),
                                    500,
                                    ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace),
                                    ct).ConfigureAwait(false);
                            }
                            catch { }
                        }
                    }
                }

                private bool IsAuthorized(string header)
                {
                    if (string.IsNullOrWhiteSpace(header)) return false;
                    const string prefix = "Bearer ";
                    if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                    var presented = Encoding.UTF8.GetBytes(header.Substring(prefix.Length).Trim());
                    return presented.Length == _tokenBytes.Length &&
                           CryptographicOperations.FixedTimeEquals(presented, _tokenBytes);
                }

                private sealed class HttpReq
                {
                    public string Method;
                    public string Path;
                    public string AuthorizationHeader;
                    public string Body;
                }

                private static async Task<HttpReq> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
                {
                    var headerBytes = new MemoryStream();
                    var one = new byte[1];
                    int state = 0;
                    while (headerBytes.Length < 16384)
                    {
                        int n = await stream.ReadAsync(one, 0, 1, ct).ConfigureAwait(false);
                        if (n == 0) return null;
                        byte b = one[0];
                        headerBytes.WriteByte(b);
                        if ((state == 0 || state == 2) && b == (byte)'\r') state++;
                        else if ((state == 1 || state == 3) && b == (byte)'\n') state++;
                        else state = (b == (byte)'\r') ? 1 : 0;
                        if (state == 4) break;
                    }

                    var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                    var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return null;

                    var reqParts = lines[0].Split(' ');
                    if (reqParts.Length < 2) return null;

                    var rawPath = reqParts[1];
                    int qIdx = rawPath.IndexOf('?');
                    var path = qIdx >= 0 ? rawPath.Substring(0, qIdx) : rawPath;

                    string auth = null;
                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon <= 0) continue;
                        var name = lines[i].Substring(0, colon).Trim();
                        var val = lines[i].Substring(colon + 1).Trim();
                        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                        {
                            auth = val;
                        }
                        else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(val, out contentLength);
                        }
                    }

                    if (contentLength < 0 || contentLength > MaxBodyBytes) return null;

                    string body = "";
                    if (contentLength > 0)
                    {
                        var buf = new byte[contentLength];
                        int read = 0;
                        while (read < contentLength)
                        {
                            int n = await stream.ReadAsync(buf, read, contentLength - read, ct).ConfigureAwait(false);
                            if (n == 0) break;
                            read += n;
                        }
                        body = Encoding.UTF8.GetString(buf, 0, read);
                    }

                    return new HttpReq
                    {
                        Method = reqParts[0].ToUpperInvariant(),
                        Path = path,
                        AuthorizationHeader = auth,
                        Body = body
                    };
                }

                private static async Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, object payload, CancellationToken ct)
                {
                    var json = JsonConvert.SerializeObject(payload, Formatting.None);
                    var bodyBytes = Encoding.UTF8.GetBytes(json);
                    var reason = statusCode switch
                    {
                        200 => "OK",
                        400 => "Bad Request",
                        401 => "Unauthorized",
                        403 => "Forbidden",
                        404 => "Not Found",
                        _ => "Internal Server Error"
                    };
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} {reason}\r\n" +
                        "Content-Type: application/json; charset=utf-8\r\n" +
                        $"Content-Length: {bodyBytes.Length}\r\n" +
                        "Connection: close\r\n\r\n");
                    await stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
                    await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                private object OkPayload(object data) => new
                {
                    ok = true,
                    side = _sideName,
                    data,
                    error = (string)null,
                    exceptionType = (string)null,
                    stackTrace = (string)null
                };

                private object ErrorPayload(string error, string exceptionType = null, string stackTrace = null) => new
                {
                    ok = false,
                    side = _sideName,
                    data = (object)null,
                    error,
                    exceptionType,
                    stackTrace
                };

                private async Task<(int Status, object Payload)> RouteAsync(HttpReq req, CancellationToken ct)
                {
                    var body = string.IsNullOrWhiteSpace(req.Body) ? new JObject() : JObject.Parse(req.Body);
                    switch (req.Path.ToLowerInvariant())
                    {
                        case "/health":
                            return (200, OkPayload(BuildHealth()));
                        case "/exec":
                            return (200, await HandleExecAsync(body).ConfigureAwait(false));
                        case "/inspect":
                            return (200, await HandleInspectAsync(body).ConfigureAwait(false));
                        case "/probe_tooltip":
                            return (200, await HandleProbeTooltipAsync(body).ConfigureAwait(false));
                        case "/interact":
                            return (200, await HandleInteractAsync(body).ConfigureAwait(false));
                        case "/wait_ticks":
                            return (200, await HandleWaitTicksAsync(body).ConfigureAwait(false));
                        case "/screenshot":
                            return (200, await HandleScreenshotAsync(body).ConfigureAwait(false));
                        case "/record":
                            return (200, await HandleRecordAsync(body).ConfigureAwait(false));
                        case "/audit_clone_parity":
                            return (200, await HandleAuditCloneParityAsync(body).ConfigureAwait(false));
                        case "/shutdown":
                            return (200, OkPayload(new { shuttingDown = true }));
                        default:
                            return (404, ErrorPayload($"Unknown route '{req.Path}'."));
                    }
                }

                private object BuildHealth()
                {
                    int loadedMods = 0;
                    try { loadedMods = _api?.ModLoader?.Mods?.Count() ?? 0; } catch { }
                    int playerCount = 0;
                    try { playerCount = _api?.World?.AllOnlinePlayers?.Length ?? 0; } catch { }
                    return new
                    {
                        ready = _ready,
                        side = _sideName,
                        phase = _phase,
                        uptimeSeconds = Math.Round((DateTime.UtcNow - _startedUtc).TotalSeconds, 2),
                        loadedModsCount = loadedMods,
                        playerCount
                    };
                }

                private Task<object> InvokeOnMainThreadAsync(Func<object> action) =>
                    InvokeOnMainThreadAsync(action, MainThreadTimeoutMs);

                private async Task<object> InvokeOnMainThreadAsync(Func<object> action, int timeoutMs)
                {
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _api.Event.EnqueueMainThreadTask(() =>
                    {
                        try
                        {
                            tcs.TrySetResult(OkPayload(action()));
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetResult(ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                    }, "vsmodbridge");

                    var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        return ErrorPayload($"Main-thread action timed out after {timeoutMs}ms.", "TimeoutException");
                    }

                    return await tcs.Task.ConfigureAwait(false);
                }

                private async Task<object> HandleExecAsync(JObject body)
                {
                    var command = body.Value<string>("command");
                    if (string.IsNullOrWhiteSpace(command))
                    {
                        return ErrorPayload("Missing required 'command'.");
                    }

                    var res = await InvokeOnMainThreadAsync(() =>
                    {
                        if (_sapi != null)
                        {
                            try
                            {
                                _sapi.InjectConsole(command);
                            }
                            catch (NullReferenceException)
                            {
                                throw new InvalidOperationException(
                                    $"Server console command '{command}' failed (NullReferenceException) because console commands have no calling player. " +
                                    "For player commands like /gamemode or /entity spawn, include the player name or run via a connected client (side='client').");
                            }
                        }
                        else
                        {
                            ExecOnClient(_capiObj, command);
                        }
                        return new { executed = command };
                    }).ConfigureAwait(false);

                    var waitMs = body.Value<int?>("waitMs") ?? 0;
                    if (waitMs > 0)
                    {
                        await Task.Delay(Math.Min(waitMs, 10000)).ConfigureAwait(false);
                    }

                    return res;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static void ExecOnClient(object capiObj, string command)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    if (command.StartsWith('.'))
                    {
                        capi.TriggerChatMessage(command);
                    }
                    else
                    {
                        capi.SendChatMessage(command);
                    }
                }

                private Task<object> HandleInspectAsync(JObject body)
                {
                    var target = (body.Value<string>("target") ?? "world").Trim().ToLowerInvariant();
                    return InvokeOnMainThreadAsync(() => target switch
                    {
                        "world" => InspectWorld(),
                        "player" => InspectPlayer(body.Value<string>("playerName")),
                        "block" => InspectBlock(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0),
                        "entities" => InspectEntities(body),
                        "weather" => InspectWeather(body),
                        "inventory" => InspectInventory(body.Value<string>("playerName")),
                        "container" => InspectContainer(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0),
                        "recipes" => InspectRecipes(body),
                        "codes" => InspectCodes(body),
                        _ => throw new ArgumentException($"Unsupported inspect target '{target}'.")
                    });
                }

                private List<object> SearchCollectibleCodes(string query, string domain, string kind, int limit)
                {
                    var results = new List<object>();
                    var q = (query ?? "").Trim();
                    var d = (domain ?? "").Trim();
                    var k = (kind ?? "all").Trim().ToLowerInvariant();
                    void Scan(IEnumerable<CollectibleObject> source, string entryKind)
                    {
                        if (source == null) return;
                        foreach (var obj in source)
                        {
                            if (results.Count >= limit) return;
                            var code = obj?.Code;
                            if (code == null) continue;
                            if (!string.IsNullOrEmpty(d) && !string.Equals(code.Domain, d, StringComparison.OrdinalIgnoreCase)) continue;
                            var full = code.ToString();
                            if (!string.IsNullOrEmpty(q) && full.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            results.Add(new { code = full, kind = entryKind, id = obj.Id });
                        }
                    }
                    if (k is "all" or "item" or "items") Scan(_api.World?.Items, "item");
                    if (k is "all" or "block" or "blocks") Scan(_api.World?.Blocks, "block");
                    return results;
                }

                private List<string> FindSimilarCodes(string rawCode, int limit)
                {
                    var q = (rawCode ?? "").Trim();
                    var colonIdx = q.IndexOf(':');
                    var pathPart = colonIdx >= 0 ? q.Substring(colonIdx + 1) : q;
                    var firstToken = pathPart.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? pathPart;
                    if (string.IsNullOrEmpty(firstToken)) return new List<string>();
                    var hits = new List<string>();
                    void Scan(IEnumerable<CollectibleObject> source)
                    {
                        if (source == null) return;
                        foreach (var obj in source)
                        {
                            if (hits.Count >= limit) return;
                            var full = obj?.Code?.ToString();
                            if (string.IsNullOrEmpty(full)) continue;
                            if (full.IndexOf(firstToken, StringComparison.OrdinalIgnoreCase) >= 0) hits.Add(full);
                        }
                    }
                    Scan(_api.World?.Items);
                    Scan(_api.World?.Blocks);
                    return hits;
                }

                private object InspectCodes(JObject body)
                {
                    var query = body.Value<string>("query") ?? body.Value<string>("search") ?? "";
                    var domain = body.Value<string>("domain") ?? "";
                    var kind = body.Value<string>("kind") ?? "all";
                    int limit = Math.Clamp(body.Value<int?>("limit") ?? 50, 1, 200);
                    var items = SearchCollectibleCodes(query, domain, kind, limit);
                    return new { query, domain, kind, count = items.Count, limit, codes = items };
                }

                private object InspectWorld()
                {
                    var world = _api.World;
                    var cal = world?.Calendar;
                    var spawn = world?.DefaultSpawnPosition;
                    return new
                    {
                        totalDays = cal?.TotalDays ?? 0,
                        totalHours = cal?.TotalHours ?? 0,
                        hourOfDay = cal?.HourOfDay ?? 0,
                        year = cal?.Year ?? 0,
                        spawnPos = spawn != null ? new { x = spawn.X, y = spawn.Y, z = spawn.Z } : null,
                        blocksCount = world?.Blocks?.Count ?? 0,
                        itemsCount = world?.Items?.Count ?? 0,
                        entityTypesCount = world?.EntityTypes?.Count ?? 0,
                        onlinePlayers = world?.AllOnlinePlayers?.Select(p => p?.PlayerName).Where(n => n != null).ToList() ?? new List<string>()
                    };
                }

                private IPlayer ResolvePlayer(string playerName)
                {
                    if (_sapi != null)
                    {
                        var players = _sapi.World.AllOnlinePlayers;
                        if (players == null || players.Length == 0) return null;
                        if (string.IsNullOrWhiteSpace(playerName)) return players[0];
                        return players.FirstOrDefault(p => string.Equals(p?.PlayerName, playerName, StringComparison.OrdinalIgnoreCase));
                    }

                    return ResolveClientPlayer(_capiObj);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static IPlayer ResolveClientPlayer(object capiObj)
                {
                    return ((ICoreClientAPI)capiObj).World?.Player;
                }

                private object InspectPlayer(string playerName)
                {
                    var player = ResolvePlayer(playerName);
                    if (player == null) return new { found = false };
                    var pos = player.Entity?.Pos;
                    return new
                    {
                        found = true,
                        playerName = player.PlayerName,
                        playerUid = player.PlayerUID,
                        pos = pos != null ? new { x = pos.X, y = pos.Y, z = pos.Z } : null,
                        gameMode = player.WorldData?.CurrentGameMode.ToString(),
                        activeSlot = DescribeSlot(player.InventoryManager?.ActiveHotbarSlot),
                        offhandSlot = DescribeSlot(player.Entity?.LeftHandItemSlot)
                    };
                }

                private object InspectBlock(int x, int y, int z)
                {
                    var pos = new BlockPos(x, y, z);
                    var block = _api.World.BlockAccessor.GetBlock(pos);
                    var be = _api.World.BlockAccessor.GetBlockEntity(pos);
                    string beJson = null;
                    if (be != null)
                    {
                        var tree = new TreeAttribute();
                        be.ToTreeAttributes(tree);
                        beJson = tree.ToJsonToken();
                    }
                    object shapeInfo = null;
                    if (block?.Shape != null)
                    {
                        var sh = block.Shape;
                        shapeInfo = new
                        {
                            @base = sh.Base?.ToString(),
                            scale = sh.Scale,
                            rotate = new { x = sh.rotateX, y = sh.rotateY, z = sh.rotateZ },
                            offset = new { x = sh.offsetX, y = sh.offsetY, z = sh.offsetZ },
                            alternatesCount = sh.Alternates?.Length ?? 0
                        };
                    }
                    string tintColorHex = (_capiObj != null && block != null) ? GetBlockTintHexOnClient(_capiObj, block, pos) : null;
                    return new
                    {
                        pos = new { x, y, z },
                        id = block?.Id ?? 0,
                        code = block?.Code?.ToString(),
                        cls = block?.Class,
                        variant = block?.Variant,
                        drawType = block?.DrawType.ToString(),
                        shape = shapeInfo,
                        climateColorMap = block?.ClimateColorMap,
                        seasonColorMap = block?.SeasonColorMap,
                        vertexFlags = block?.VertexFlags?.All,
                        tintColorHex,
                        blockEntityType = be?.GetType().FullName,
                        blockEntityAttributes = beJson
                    };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static string GetBlockTintHexOnClient(object capiObj, Block block, BlockPos pos)
                {
                    try
                    {
                        int argb = block.GetColor((ICoreClientAPI)capiObj, pos);
                        return $"#{(argb & 0xFFFFFF):X6}";
                    }
                    catch
                    {
                        return null;
                    }
                }

                private object InspectRecipes(JObject body)
                {
                    var domain = body.Value<string>("domain")?.Trim().ToLowerInvariant();
                    var outputFilter = body.Value<string>("output")?.Trim().ToLowerInvariant();
                    var kind = (body.Value<string>("kind") ?? "all").Trim().ToLowerInvariant();
                    int limit = Math.Clamp(body.Value<int?>("limit") ?? 50, 1, 200);
                    var results = new List<object>();

                    if (kind is "all" or "grid")
                    {
                        var gridRecipes = _api.World?.GridRecipes;
                        if (gridRecipes != null)
                        {
                            foreach (var r in gridRecipes)
                            {
                                if (results.Count >= limit) break;
                                var outCode = r?.Output?.Code?.ToString() ?? "";
                                var nameCode = r?.Name?.ToString() ?? "";
                                if (!string.IsNullOrEmpty(domain) &&
                                    !outCode.StartsWith(domain + ":", StringComparison.OrdinalIgnoreCase) &&
                                    !nameCode.StartsWith(domain + ":", StringComparison.OrdinalIgnoreCase)) continue;
                                if (!string.IsNullOrEmpty(outputFilter) &&
                                    outCode.IndexOf(outputFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                                object ingredients = r.Ingredients?
                                    .Select(kv => new { key = kv.Key, code = kv.Value?.Code?.ToString(), qty = kv.Value?.Quantity ?? 1 })
                                    .ToList();
                                if (ingredients == null)
                                {
                                    var rt = r.GetType();
                                    var riObj = (rt.GetField("resolvedIngredients", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                        ?? rt.GetField("ResolvedIngredients", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(r)
                                        ?? (rt.GetProperty("resolvedIngredients", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                        ?? rt.GetProperty("ResolvedIngredients", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(r);
                                    if (riObj is System.Collections.IEnumerable riEnum)
                                    {
                                        var list = new List<object>();
                                        foreach (var ing in riEnum)
                                        {
                                            if (ing == null) continue;
                                            var it = ing.GetType();
                                            var iCode = (it.GetField("Code")?.GetValue(ing) ?? it.GetProperty("Code")?.GetValue(ing))?.ToString();
                                            var iQty = it.GetField("Quantity")?.GetValue(ing) ?? it.GetProperty("Quantity")?.GetValue(ing) ?? 1;
                                            list.Add(new { key = (string)null, code = iCode, qty = iQty });
                                        }
                                        ingredients = list;
                                    }
                                }
                                results.Add(new
                                {
                                    kind = "grid",
                                    code = nameCode,
                                    output = outCode,
                                    outputQty = r.Output?.Quantity ?? 1,
                                    ingredients
                                });
                            }
                        }
                    }

                    if ((kind is "all" or "barrel") && results.Count < limit)
                    {
                        try
                        {
                            var regSys = _api.ModLoader.GetModSystem("Vintagestory.GameContent.RecipeRegistrySystem");
                            var barrelField = regSys?.GetType().GetField("BarrelRecipes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            var barrelProp = regSys?.GetType().GetProperty("BarrelRecipes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            var listObj = barrelField?.GetValue(regSys) ?? barrelProp?.GetValue(regSys);
                            if (listObj is System.Collections.IEnumerable enumerable)
                            {
                                foreach (var br in enumerable)
                                {
                                    if (br == null || results.Count >= limit) break;
                                    var t = br.GetType();
                                    var codeObj = t.GetField("Code")?.GetValue(br) ?? t.GetProperty("Code")?.GetValue(br);
                                    var outObj = t.GetField("Output")?.GetValue(br) ?? t.GetProperty("Output")?.GetValue(br);
                                    var outCode = outObj?.GetType().GetField("Code")?.GetValue(outObj)?.ToString()
                                               ?? outObj?.GetType().GetProperty("Code")?.GetValue(outObj)?.ToString() ?? "";
                                    var rCode = codeObj?.ToString() ?? "";
                                    if (!string.IsNullOrEmpty(domain) &&
                                        !outCode.StartsWith(domain + ":", StringComparison.OrdinalIgnoreCase) &&
                                        !rCode.StartsWith(domain + ":", StringComparison.OrdinalIgnoreCase)) continue;
                                    if (!string.IsNullOrEmpty(outputFilter) &&
                                        outCode.IndexOf(outputFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                                    var sealHoursObj = t.GetField("SealHours")?.GetValue(br) ?? t.GetProperty("SealHours")?.GetValue(br);
                                    var ingObj = t.GetField("Ingredients")?.GetValue(br) ?? t.GetProperty("Ingredients")?.GetValue(br);
                                    var ingredients = new List<object>();
                                    if (ingObj is System.Collections.IEnumerable ingEnum)
                                    {
                                        foreach (var ing in ingEnum)
                                        {
                                            if (ing == null) continue;
                                            var it = ing.GetType();
                                            var iCode = (it.GetField("Code")?.GetValue(ing) ?? it.GetProperty("Code")?.GetValue(ing))?.ToString();
                                            var iQty = it.GetField("Quantity")?.GetValue(ing) ?? it.GetProperty("Quantity")?.GetValue(ing) ?? 1;
                                            var iLitres = it.GetField("Litres")?.GetValue(ing) ?? it.GetProperty("Litres")?.GetValue(ing);
                                            ingredients.Add(new { code = iCode, qty = iQty, litres = iLitres });
                                        }
                                    }
                                    results.Add(new
                                    {
                                        kind = "barrel",
                                        code = rCode,
                                        output = outCode,
                                        sealHours = sealHoursObj,
                                        ingredients
                                    });
                                }
                            }
                        }
                        catch { }
                    }

                    return new { kind, count = results.Count, limit, recipes = results };
                }

                private object InspectEntities(JObject body)
                {
                    double x = body.Value<double?>("x") ?? 0;
                    double y = body.Value<double?>("y") ?? 0;
                    double z = body.Value<double?>("z") ?? 0;
                    if (!body.ContainsKey("x") && !body.ContainsKey("y") && !body.ContainsKey("z"))
                    {
                        var p = ResolvePlayer(body.Value<string>("playerName"));
                        if (p?.Entity?.Pos != null)
                        {
                            x = p.Entity.Pos.X;
                            y = p.Entity.Pos.Y;
                            z = p.Entity.Pos.Z;
                        }
                        else if (_api.World?.DefaultSpawnPosition != null)
                        {
                            x = _api.World.DefaultSpawnPosition.X;
                            y = _api.World.DefaultSpawnPosition.Y;
                            z = _api.World.DefaultSpawnPosition.Z;
                        }
                    }

                    float radius = Math.Clamp(body.Value<float?>("radius") ?? 16f, 1f, 128f);
                    var center = new Vec3d(x, y, z);
                    var found = _api.World.GetEntitiesAround(center, radius, radius) ?? Array.Empty<Entity>();
                    var list = found
                        .OrderBy(e => e.Pos.DistanceTo(center))
                        .Take(50)
                        .Select(e => new
                        {
                            entityId = e.EntityId,
                            code = e.Code?.ToString(),
                            pos = new { x = e.Pos.X, y = e.Pos.Y, z = e.Pos.Z },
                            alive = e.Alive,
                            watchedAttributes = e.WatchedAttributes?.ToJsonToken(),
                            itemstack = e is EntityItem ei ? DescribeStack(ei.Itemstack) : null
                        })
                        .ToList();
                    return new { center = new { x, y, z }, radius, count = list.Count, entities = list };
                }

                private object InspectWeather(JObject body)
                {
                    double x = body.Value<double?>("x") ?? _api.World?.DefaultSpawnPosition?.X ?? 0;
                    double y = body.Value<double?>("y") ?? _api.World?.DefaultSpawnPosition?.Y ?? 110;
                    double z = body.Value<double?>("z") ?? _api.World?.DefaultSpawnPosition?.Z ?? 0;
                    var pos = new Vec3d(x, y, z);
                    var blockPos = new BlockPos((int)x, (int)y, (int)z);

                    double? precipitation = null;
                    try
                    {
                        var weatherSys = _api.ModLoader.GetModSystem("Vintagestory.GameContent.WeatherSystemBase");
                        if (weatherSys != null)
                        {
                            var mi = weatherSys.GetType().GetMethod("GetPrecipitation", new[] { typeof(Vec3d) });
                            if (mi != null)
                            {
                                var val = mi.Invoke(weatherSys, new object[] { pos });
                                if (val != null) precipitation = Convert.ToDouble(val);
                            }
                        }
                    }
                    catch { }

                    var climate = _api.World?.BlockAccessor?.GetClimateAt(blockPos, EnumGetClimateMode.NowValues);
                    return new
                    {
                        pos = new { x, y, z },
                        precipitation,
                        temperature = climate?.Temperature,
                        rainfall = climate?.Rainfall
                    };
                }

                private object InspectInventory(string playerName)
                {
                    var player = ResolvePlayer(playerName);
                    if (player?.InventoryManager == null) return new { found = false };
                    var items = new List<object>();
                    foreach (var invId in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
                    {
                        var inv = player.InventoryManager.GetOwnInventory(invId);
                        if (inv == null) continue;
                        for (int i = 0; i < inv.Count; i++)
                        {
                            var slot = inv[i];
                            if (slot?.Itemstack == null) continue;
                            items.Add(new
                            {
                                inventory = invId,
                                slotIndex = i,
                                stack = DescribeStack(slot.Itemstack)
                            });
                        }
                    }
                    return new { found = true, playerName = player.PlayerName, slots = items };
                }

                private Task<object> HandleProbeTooltipAsync(JObject body)
                {
                    return InvokeOnMainThreadAsync(() =>
                    {
                        bool useActive = body.Value<bool?>("useActiveSlot") ?? false;
                        bool withDebugInfo = body.Value<bool?>("withDebugInfo") ?? true;
                        ItemSlot slot;
                        if (useActive)
                        {
                            var player = ResolvePlayer(body.Value<string>("playerName"));
                            slot = player?.InventoryManager?.ActiveHotbarSlot;
                            if (slot?.Itemstack == null) throw new InvalidOperationException("No active hotbar item to probe.");
                        }
                        else
                        {
                            var itemCode = body.Value<string>("itemCode") ?? body.Value<string>("code");
                            var blockCode = body.Value<string>("blockCode");
                            if (string.IsNullOrWhiteSpace(itemCode) && string.IsNullOrWhiteSpace(blockCode))
                                throw new ArgumentException("Missing 'itemCode' or 'blockCode' in payloadJson (e.g. {\"itemCode\":\"game:seeds-flax\"}).");

                            var stack = CreateItemStack(
                                itemCode,
                                blockCode,
                                body.Value<int?>("stackSize") ?? 1,
                                body.Value<string>("attributesJson"));
                            slot = new DummySlot(stack);
                        }

                        var sb = new StringBuilder();
                        slot.Itemstack.Collectible.GetHeldItemInfo(slot, sb, _api.World, withDebugInfo);
                        return new
                        {
                            code = slot.Itemstack.Collectible?.Code?.ToString(),
                            name = slot.Itemstack.GetName(),
                            tooltip = sb.ToString()
                        };
                    });
                }

                private async Task<object> HandleInteractAsync(JObject body)
                {
                    var kind = (body.Value<string>("kind") ?? "").Trim().ToLowerInvariant();
                    if (kind == "held_interact" && (body.Value<int?>("holdDurationMs") ?? 0) > 0)
                    {
                        return await HandleHeldInteractAsync(body).ConfigureAwait(false);
                    }
                    bool isGuiKind = kind is "open_gui" or "read_gui" or "list_guis" or "close_guis" or "click_button" or "confirm_character";
                    if (isGuiKind)
                    {
                        await _guiGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            if (kind == "open_gui" && !string.IsNullOrWhiteSpace(body.Value<string>("pageCode")))
                            {
                                var deadline = DateTime.UtcNow.AddSeconds(5);
                                while (true)
                                {
                                    var resObj = await InvokeOnMainThreadAsync(() =>
                                        OpenGuiOnClient(
                                            RequireClientApi("open_gui"),
                                            body.Value<string>("gui") ?? body.Value<string>("dialogName") ?? body.Value<string>("dialog"),
                                            body.Value<string>("pageCode"),
                                            body.Value<bool?>("toggle") ?? false)).ConfigureAwait(false);
                                    var json = JObject.FromObject(resObj);
                                    var data = json["data"] as JObject;
                                    bool pageFound = data?.Value<bool?>("pageFound") ?? true;
                                    bool loading = data?.Value<bool?>("loadingPagesAsync") ?? false;
                                    int pageCount = data?.Value<int?>("pageCount") ?? -1;
                                    if (pageFound || (!loading && pageCount != 0) || DateTime.UtcNow >= deadline)
                                    {
                                        return resObj;
                                    }
                                    await Task.Delay(200).ConfigureAwait(false);
                                }
                            }
                            return await HandleInteractSyncAsync(kind, body).ConfigureAwait(false);
                        }
                        finally
                        {
                            _guiGate.Release();
                        }
                    }

                    return await HandleInteractSyncAsync(kind, body).ConfigureAwait(false);
                }

                private Task<object> HandleInteractSyncAsync(string kind, JObject body)
                {
                    return InvokeOnMainThreadAsync(() =>
                    {
                        switch (kind)
                        {
                            case "spawn_item":
                            {
                                var stack = CreateItemStack(
                                    body.Value<string>("itemCode"),
                                    body.Value<string>("blockCode"),
                                    body.Value<int?>("stackSize") ?? 1,
                                    body.Value<string>("attributesJson"));
                                double x = body.Value<double?>("x") ?? _api.World?.DefaultSpawnPosition?.X ?? 0;
                                double y = body.Value<double?>("y") ?? (_api.World?.DefaultSpawnPosition?.Y ?? 110) + 1;
                                double z = body.Value<double?>("z") ?? _api.World?.DefaultSpawnPosition?.Z ?? 0;
                                var entity = _api.World.SpawnItemEntity(stack, new Vec3d(x, y, z));
                                return new
                                {
                                    entityId = entity?.EntityId,
                                    pos = entity?.Pos != null ? new { x = entity.Pos.X, y = entity.Pos.Y, z = entity.Pos.Z } : null,
                                    watchedAttributes = entity?.WatchedAttributes?.ToJsonToken()
                                };
                            }
                            case "give_item":
                            {
                                var player = ResolvePlayer(body.Value<string>("playerName"))
                                             ?? throw new InvalidOperationException("No online player found for give_item.");
                                var stack = CreateItemStack(
                                    body.Value<string>("itemCode"),
                                    body.Value<string>("blockCode"),
                                    body.Value<int?>("stackSize") ?? 1,
                                    body.Value<string>("attributesJson"));
                                bool given = player.InventoryManager.TryGiveItemstack(stack);
                                return new { given, playerName = player.PlayerName };
                            }
                            case "drop_active":
                            {
                                var player = ResolvePlayer(body.Value<string>("playerName"))
                                             ?? throw new InvalidOperationException("No online player found for drop_active.");
                                bool fullStack = body.Value<bool?>("fullStack") ?? false;
                                bool dropped = player.InventoryManager.DropItem(player.InventoryManager.ActiveHotbarSlot, fullStack);
                                return new { dropped, playerName = player.PlayerName };
                            }
                            case "held_interact":
                            {
                                var player = ResolvePlayer(body.Value<string>("playerName"))
                                             ?? throw new InvalidOperationException("No online player found for held_interact.");
                                var slot = player.InventoryManager.ActiveHotbarSlot;
                                if (slot?.Itemstack == null) throw new InvalidOperationException("Active hotbar slot is empty.");
                                BlockSelection blockSel = null;
                                if (body.ContainsKey("x") && body.ContainsKey("y") && body.ContainsKey("z"))
                                {
                                    var face = ParseFacing(body.Value<string>("face"));
                                    var hitPos = new Vec3d(
                                        body.Value<double?>("hitX") ?? 0.5,
                                        body.Value<double?>("hitY") ?? 0.5,
                                        body.Value<double?>("hitZ") ?? 0.5);
                                    blockSel = new BlockSelection
                                    {
                                        Position = new BlockPos(body.Value<int>("x"), body.Value<int>("y"), body.Value<int>("z")),
                                        Face = face,
                                        HitPosition = hitPos
                                    };
                                }
                                var handling = EnumHandHandling.NotHandled;
                                slot.Itemstack.Collectible.OnHeldInteractStart(slot, player.Entity, blockSel, null, true, ref handling);
                                var controls = player.Entity.Controls;
                                bool sentStart = false;
                                if (handling != EnumHandHandling.NotHandled)
                                {
                                    controls.HandUse = EnumHandInteract.HeldItemInteract;
                                    controls.UsingCount = 0;
                                    sentStart = _capiObj != null && SendHeldInteractPacket(_capiObj, blockSel, HandInteractStartHeldItemUse, true);
                                }
                                bool stopped = false;
                                if (body.Value<bool?>("callStop") ?? false)
                                {
                                    float secondsUsed = body.Value<float?>("secondsUsed") ?? 1.0f;
                                    controls.HandUse = EnumHandInteract.None;
                                    if (slot.Itemstack != null)
                                    {
                                        slot.Itemstack.Collectible.OnHeldInteractStop(secondsUsed, slot, player.Entity, blockSel, null);
                                    }
                                    if (slot.StackSize <= 0)
                                    {
                                        slot.Itemstack = null;
                                        slot.MarkDirty();
                                    }
                                    if (sentStart && _capiObj != null)
                                    {
                                        SendHeldInteractPacket(_capiObj, blockSel, HandInteractStopHeldItemUse, false);
                                    }
                                    stopped = true;
                                }
                                return new
                                {
                                    handling = handling.ToString(),
                                    stopped,
                                    serverSynced = sentStart,
                                    activeSlot = DescribeSlot(slot)
                                };
                            }
                            case "break_block":
                            {
                                var pos = new BlockPos(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0);
                                bool dropItems = body.Value<bool?>("dropItems") ?? true;
                                var before = _api.World.BlockAccessor.GetBlock(pos);
                                var player = ResolvePlayer(body.Value<string>("playerName"));
                                if (dropItems)
                                {
                                    _api.World.BlockAccessor.BreakBlock(pos, player);
                                }
                                else
                                {
                                    _api.World.BlockAccessor.SetBlock(0, pos);
                                }
                                var after = _api.World.BlockAccessor.GetBlock(pos);
                                return new
                                {
                                    pos = new { x = pos.X, y = pos.Y, z = pos.Z },
                                    brokenCode = before?.Code?.ToString(),
                                    afterCode = after?.Code?.ToString(),
                                    dropItems
                                };
                            }
                            case "insert_slot":
                            {
                                var pos = new BlockPos(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0);
                                var be = _api.World.BlockAccessor.GetBlockEntity(pos)
                                         ?? throw new InvalidOperationException($"No block entity at ({pos.X},{pos.Y},{pos.Z}).");
                                var inv = ResolveBlockEntityInventory(be);
                                int slotIndex = body.Value<int?>("slotIndex") ?? body.Value<int?>("slot") ?? 0;
                                if (slotIndex < 0 || slotIndex >= inv.Count)
                                {
                                    throw new ArgumentOutOfRangeException($"slotIndex {slotIndex} out of range (0..{inv.Count - 1}).");
                                }
                                int reqSize = body.Value<int?>("count") ?? body.Value<int?>("stackSize") ?? 1;
                                var stack = reqSize <= 0
                                    ? null
                                    : CreateItemStack(
                                        body.Value<string>("itemCode"),
                                        body.Value<string>("blockCode"),
                                        reqSize,
                                        body.Value<string>("attributesJson"));
                                inv[slotIndex].Itemstack = stack;
                                inv.MarkSlotDirty(slotIndex);
                                be.MarkDirty(true);
                                return new
                                {
                                    pos = new { x = pos.X, y = pos.Y, z = pos.Z },
                                    slotIndex,
                                    slotCount = inv.Count,
                                    slot = DescribeSlot(inv[slotIndex])
                                };
                            }
                            case "craft_grid":
                                return HandleCraftGrid(body);
                            case "move_slot":
                                return HandleMoveSlot(body);
                            case "interact_entity":
                                return HandleInteractEntity(body);
                            case "attack_entity":
                                return HandleAttackEntity(body);
                            case "set_active_slot":
                            {
                                int index = Math.Clamp(body.Value<int?>("index") ?? body.Value<int?>("slotIndex") ?? 0, 0, 9);
                                return SetActiveSlotOnClient(RequireClientApi("set_active_slot"), index);
                            }
                            case "interact_block":
                            {
                                var player = ResolvePlayer(body.Value<string>("playerName"))
                                             ?? throw new InvalidOperationException("No online player found for interact_block.");
                                var pos = new BlockPos(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0);
                                var block = _api.World.BlockAccessor.GetBlock(pos)
                                            ?? throw new InvalidOperationException($"No block at ({pos.X},{pos.Y},{pos.Z}).");
                                var blockSel = new BlockSelection
                                {
                                    Position = pos,
                                    Face = ParseFacing(body.Value<string>("face")),
                                    HitPosition = new Vec3d(
                                        body.Value<double?>("hitX") ?? 0.5,
                                        body.Value<double?>("hitY") ?? 0.5,
                                        body.Value<double?>("hitZ") ?? 0.5)
                                };
                                bool shift = body.Value<bool?>("shift") ?? false;
                                bool prevShift = player.Entity?.Controls?.ShiftKey ?? false;
                                if (shift && player.Entity?.Controls != null) player.Entity.Controls.ShiftKey = true;
                                bool handled;
                                try
                                {
                                    handled = block.OnBlockInteractStart(_api.World, player, blockSel);
                                }
                                finally
                                {
                                    if (shift && player.Entity?.Controls != null) player.Entity.Controls.ShiftKey = prevShift;
                                }
                                var be = _api.World.BlockAccessor.GetBlockEntity(pos);
                                string beJson = null;
                                if (be != null)
                                {
                                    var tree = new TreeAttribute();
                                    be.ToTreeAttributes(tree);
                                    beJson = tree.ToJsonToken();
                                }
                                return new
                                {
                                    handled,
                                    pos = new { x = pos.X, y = pos.Y, z = pos.Z },
                                    blockCode = block.Code?.ToString(),
                                    blockEntityAttributes = beJson
                                };
                            }
                            case "teleport":
                            {
                                var player = ResolvePlayer(body.Value<string>("playerName"))
                                             ?? throw new InvalidOperationException("No online player found for teleport.");
                                double x = body.Value<double?>("x") ?? 0;
                                double y = body.Value<double?>("y") ?? 0;
                                double z = body.Value<double?>("z") ?? 0;
                                player.Entity.TeleportToDouble(x, y, z);
                                if (body.ContainsKey("yaw"))
                                {
                                    player.Entity.Pos.Yaw = body.Value<float>("yaw");
                                }
                                if (body.ContainsKey("pitch"))
                                {
                                    player.Entity.Pos.Pitch = body.Value<float>("pitch");
                                }
                                return new
                                {
                                    playerName = player.PlayerName,
                                    pos = new { x = player.Entity.Pos.X, y = player.Entity.Pos.Y, z = player.Entity.Pos.Z },
                                    yaw = player.Entity.Pos.Yaw,
                                    pitch = player.Entity.Pos.Pitch
                                };
                            }
                            case "look_at":
                            {
                                double x = body.Value<double?>("x") ?? 0;
                                double y = body.Value<double?>("y") ?? 0;
                                double z = body.Value<double?>("z") ?? 0;
                                return LookAtOnClient(RequireClientApi("look_at"), x, y, z);
                            }
                            case "set_block_entity_attr":
                            {
                                var pos = new BlockPos(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0);
                                var be = _api.World.BlockAccessor.GetBlockEntity(pos)
                                         ?? throw new InvalidOperationException($"No block entity at ({pos.X},{pos.Y},{pos.Z}).");
                                var attrRaw = body.Value<string>("attributesJson") ?? body["attributes"]?.ToString();
                                if (string.IsNullOrWhiteSpace(attrRaw))
                                    throw new ArgumentException("Missing 'attributesJson' for set_block_entity_attr (e.g. {\"x\":0,\"y\":0,\"z\":0,\"attributes\":{\"key\":1}}).");
                                bool merge = body.Value<bool?>("merge") ?? true;
                                var tree = new TreeAttribute();
                                if (merge) be.ToTreeAttributes(tree);
                                var patchObj = JObject.Parse(attrRaw);
                                ApplyJsonToTree(tree, patchObj);
                                be.FromTreeAttributes(tree, _api.World);
                                be.MarkDirty(true);
                                _api.World.BlockAccessor.GetChunkAtBlockPos(pos)?.MarkModified();
                                var verifyTree = new TreeAttribute();
                                be.ToTreeAttributes(verifyTree);
                                var persistedKeys = new List<string>();
                                var droppedKeys = new List<string>();
                                var reflectedKeys = new List<string>();
                                CollectKeyPersistence("", patchObj, verifyTree, persistedKeys, droppedKeys);
                                if (droppedKeys.Count > 0)
                                {
                                    TryApplyNonPersistedFields(be, patchObj, droppedKeys, reflectedKeys);
                                }
                                return new
                                {
                                    pos = new { x = pos.X, y = pos.Y, z = pos.Z },
                                    blockEntityType = be.GetType().FullName,
                                    persistedKeys,
                                    reflectedKeys,
                                    droppedKeys,
                                    blockEntityAttributes = verifyTree.ToJsonToken()
                                };
                            }
                            case "set_block":
                            {
                                var blockCode = body.Value<string>("blockCode");
                                if (string.IsNullOrWhiteSpace(blockCode)) throw new ArgumentException("Missing 'blockCode' for set_block.");
                                var block = _api.World.GetBlock(new AssetLocation(blockCode))
                                            ?? throw new InvalidOperationException($"Block '{blockCode}' not found.");
                                var pos = new BlockPos(body.Value<int?>("x") ?? 0, body.Value<int?>("y") ?? 0, body.Value<int?>("z") ?? 0);
                                _api.World.BlockAccessor.SetBlock(block.Id, pos);
                                return new { placedCode = block.Code?.ToString(), pos = new { x = pos.X, y = pos.Y, z = pos.Z } };
                            }
                            case "list_guis":
                                return ListGuisOnClient(RequireClientApi("list_guis"));
                            case "close_guis":
                                return CloseGuisOnClient(RequireClientApi("close_guis"), body.Value<string>("dialogName"));
                            case "confirm_character":
                                return ConfirmCharacterOnClient(RequireClientApi("confirm_character"));
                            case "open_gui":
                                return OpenGuiOnClient(
                                    RequireClientApi("open_gui"),
                                    body.Value<string>("gui") ?? body.Value<string>("dialogName") ?? body.Value<string>("dialog"),
                                    body.Value<string>("pageCode"),
                                    body.Value<bool?>("toggle") ?? false);
                            case "read_gui":
                                return ReadGuiOnClient(RequireClientApi("read_gui"), body.Value<string>("dialogName"));
                            case "click_button":
                                return ClickButtonOnClient(
                                    RequireClientApi("click_button"),
                                    body.Value<string>("dialogName"),
                                    body.Value<string>("label"),
                                    body.Value<string>("key"));
                            case "trigger_hotkey":
                                return TriggerHotkeyOnClient(
                                    RequireClientApi("trigger_hotkey"),
                                    body.Value<string>("hotkey") ?? body.Value<string>("code"));
                            case "set_camera_mode":
                                return SetCameraModeOnClient(RequireClientApi("set_camera_mode"), body);
                            case "set_window_size":
                                return SetWindowSizeOnClient(RequireClientApi("set_window_size"), body);
                            default:
                                throw new ArgumentException($"Unsupported interact kind '{kind}'.");
                        }
                    });
                }

                private static IInventory ResolveBlockEntityInventory(BlockEntity be)
                {
                    if (be is IBlockEntityContainer container && container.Inventory != null)
                        return container.Inventory;
                    var invProp = be.GetType().GetProperty("Inventory", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (invProp?.GetValue(be) is IInventory inv)
                        return inv;
                    throw new InvalidOperationException($"BlockEntity '{be.GetType().Name}' does not implement IBlockEntityContainer and has no accessible IInventory 'Inventory' property.");
                }

                private object InspectContainer(int x, int y, int z)
                {
                    var pos = new BlockPos(x, y, z);
                    var block = _api.World.BlockAccessor.GetBlock(pos);
                    var be = _api.World.BlockAccessor.GetBlockEntity(pos)
                             ?? throw new InvalidOperationException($"No block entity at ({x},{y},{z}).");
                    var inv = ResolveBlockEntityInventory(be);
                    var slots = new List<object>(inv.Count);
                    for (int i = 0; i < inv.Count; i++)
                    {
                        slots.Add(new
                        {
                            slotIndex = i,
                            stack = inv[i]?.Itemstack != null ? DescribeStack(inv[i].Itemstack) : null
                        });
                    }
                    var tree = new TreeAttribute();
                    be.ToTreeAttributes(tree);
                    return new
                    {
                        pos = new { x, y, z },
                        blockCode = block?.Code?.ToString(),
                        blockEntityType = be.GetType().FullName,
                        slotCount = inv.Count,
                        slots,
                        blockEntityAttributes = tree.ToJsonToken()
                    };
                }

                private IInventory ResolveInventorySpec(JObject spec, IPlayer player, out BlockEntity be)
                {
                    be = null;
                    var invName = (spec?.Value<string>("inventory") ?? "").Trim().ToLowerInvariant();
                    switch (invName)
                    {
                        case "hotbar":
                            return player?.InventoryManager?.GetOwnInventory(GlobalConstants.hotBarInvClassName)
                                   ?? throw new InvalidOperationException("Player hotbar inventory unavailable.");
                        case "backpack":
                            return player?.InventoryManager?.GetOwnInventory(GlobalConstants.backpackInvClassName)
                                   ?? throw new InvalidOperationException("Player backpack inventory unavailable.");
                        case "craftinggrid":
                        case "crafting":
                            return player?.InventoryManager?.GetOwnInventory(GlobalConstants.craftingInvClassName)
                                   ?? throw new InvalidOperationException("Player crafting grid inventory unavailable.");
                        case "container":
                        {
                            var pos = new BlockPos(spec.Value<int?>("x") ?? 0, spec.Value<int?>("y") ?? 0, spec.Value<int?>("z") ?? 0);
                            be = _api.World.BlockAccessor.GetBlockEntity(pos)
                                 ?? throw new InvalidOperationException($"No block entity at ({pos.X},{pos.Y},{pos.Z}).");
                            return ResolveBlockEntityInventory(be);
                        }
                        default:
                            throw new ArgumentException($"Unsupported inventory '{invName}'. Use 'hotbar', 'backpack', 'craftinggrid', or 'container'.");
                    }
                }

                private static void MarkSlotChanged(IInventory inv, int idx)
                {
                    inv.MarkSlotDirty(idx);
                    if (inv is InventoryBase invBase && inv[idx] != null)
                        invBase.DidModifyItemSlot(inv[idx]);
                }

                private object HandleCraftGrid(JObject body)
                {
                    var player = ResolvePlayer(body.Value<string>("playerName"))
                                 ?? throw new InvalidOperationException("No online player found for craft_grid.");
                    var inv = player.InventoryManager?.GetOwnInventory(GlobalConstants.craftingInvClassName)
                              ?? throw new InvalidOperationException("Crafting grid inventory unavailable.");
                    int outputIndex = inv.Count - 1;
                    bool clearFirst = body.Value<bool?>("clear") ?? false;
                    if (clearFirst)
                    {
                        for (int i = 0; i < outputIndex; i++)
                        {
                            inv[i].Itemstack = null;
                            MarkSlotChanged(inv, i);
                        }
                    }

                    if (body["slots"] is JArray slotSpecs)
                    {
                        foreach (var tok in slotSpecs)
                        {
                            if (tok is not JObject s) continue;
                            int idx = s.Value<int?>("slotIndex") ?? s.Value<int?>("slot") ?? -1;
                            if (idx < 0 || idx >= outputIndex)
                                throw new ArgumentOutOfRangeException($"craft_grid slotIndex {idx} out of range (0..{outputIndex - 1}).");
                            var itemCode = s.Value<string>("itemCode");
                            var blockCode = s.Value<string>("blockCode");
                            if (string.IsNullOrWhiteSpace(itemCode) && string.IsNullOrWhiteSpace(blockCode))
                            {
                                inv[idx].Itemstack = null;
                            }
                            else
                            {
                                inv[idx].Itemstack = CreateItemStack(
                                    itemCode,
                                    blockCode,
                                    s.Value<int?>("count") ?? s.Value<int?>("stackSize") ?? 1,
                                    s.Value<string>("attributesJson"));
                            }
                            MarkSlotChanged(inv, idx);
                        }
                    }

                    var findMatch = inv.GetType().GetMethod("FindMatchingRecipe", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    findMatch?.Invoke(inv, null);

                    var recipeObj = inv.GetType().GetField("MatchingRecipe", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(inv)
                                    ?? inv.GetType().GetProperty("MatchingRecipe", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(inv);
                    var matchedRecipe = recipeObj?.GetType().GetProperty("Name")?.GetValue(recipeObj)?.ToString()
                                        ?? recipeObj?.GetType().GetField("Name")?.GetValue(recipeObj)?.ToString();

                    var outputSlot = inv[outputIndex];
                    var outputBefore = DescribeSlot(outputSlot);
                    bool takeOutput = body.Value<bool?>("takeOutput") ?? true;
                    bool crafted = false;
                    bool givenToPlayer = false;
                    bool droppedOverflow = false;
                    object craftedStack = null;

                    if (takeOutput && outputSlot?.Itemstack != null)
                    {
                        var sinkInv = new InventoryGeneric(1, "vsmod-craft-sink", _api);
                        var sinkSlot = sinkInv[0];
                        var op = new ItemStackMoveOperation(_api.World, EnumMouseButton.Left, 0, EnumMergePriority.DirectMerge, outputSlot.StackSize)
                        {
                            ActingPlayer = player
                        };
                        inv.ActivateSlot(outputIndex, sinkSlot, ref op);
                        if (sinkSlot.Itemstack != null)
                        {
                            crafted = true;
                            craftedStack = DescribeStack(sinkSlot.Itemstack);
                            givenToPlayer = player.InventoryManager.TryGiveItemstack(sinkSlot.Itemstack, true);
                            if (sinkSlot.Itemstack != null && sinkSlot.StackSize > 0)
                            {
                                _api.World.SpawnItemEntity(sinkSlot.Itemstack, player.Entity.Pos.XYZ);
                                droppedOverflow = true;
                            }
                        }
                    }

                    if (body.Value<bool?>("clearAfter") ?? false)
                    {
                        for (int i = 0; i < outputIndex; i++)
                        {
                            inv[i].Itemstack = null;
                            MarkSlotChanged(inv, i);
                        }
                        findMatch?.Invoke(inv, null);
                    }

                    var inputsAfter = new List<object>();
                    for (int i = 0; i < outputIndex; i++)
                    {
                        if (inv[i]?.Itemstack == null) continue;
                        inputsAfter.Add(new { slotIndex = i, stack = DescribeStack(inv[i].Itemstack) });
                    }

                    return new
                    {
                        playerName = player.PlayerName,
                        matchedRecipe,
                        outputBefore,
                        crafted,
                        craftedStack,
                        givenToPlayer,
                        droppedOverflow,
                        inputsAfter,
                        outputAfter = DescribeSlot(outputSlot)
                    };
                }

                private object HandleMoveSlot(JObject body)
                {
                    var fromSpec = body["from"] as JObject ?? throw new ArgumentException("Missing 'from' object for move_slot.");
                    var player = ResolvePlayer(body.Value<string>("playerName"));
                    var fromInv = ResolveInventorySpec(fromSpec, player, out var fromBe);
                    int fromIdx = fromSpec.Value<int?>("slotIndex") ?? fromSpec.Value<int?>("slot") ?? 0;
                    if (fromIdx < 0 || fromIdx >= fromInv.Count)
                        throw new ArgumentOutOfRangeException($"from.slotIndex {fromIdx} out of range (0..{fromInv.Count - 1}).");
                    var srcSlot = fromInv[fromIdx];

                    if (body.Value<bool?>("clear") ?? false)
                    {
                        srcSlot.Itemstack = null;
                        MarkSlotChanged(fromInv, fromIdx);
                        fromBe?.MarkDirty(true);
                        return new { cleared = true, from = DescribeSlot(srcSlot) };
                    }

                    var toSpec = body["to"] as JObject ?? throw new ArgumentException("Missing 'to' object for move_slot (or set clear=true).");
                    var toInv = ResolveInventorySpec(toSpec, player, out var toBe);
                    int toIdx = toSpec.Value<int?>("slotIndex") ?? toSpec.Value<int?>("slot") ?? 0;
                    if (toIdx < 0 || toIdx >= toInv.Count)
                        throw new ArgumentOutOfRangeException($"to.slotIndex {toIdx} out of range (0..{toInv.Count - 1}).");
                    var dstSlot = toInv[toIdx];

                    int moved = 0;
                    int? reqCount = body.Value<int?>("count");
                    if (srcSlot.Itemstack != null)
                    {
                        int qty = reqCount.HasValue ? Math.Clamp(reqCount.Value, 1, srcSlot.StackSize) : srcSlot.StackSize;
                        moved = srcSlot.TryPutInto(_api.World, dstSlot, qty);
                        if (moved == 0 && !reqCount.HasValue && dstSlot.Itemstack != null)
                        {
                            var tmp = dstSlot.Itemstack;
                            dstSlot.Itemstack = srcSlot.Itemstack;
                            srcSlot.Itemstack = tmp;
                            moved = dstSlot.StackSize;
                        }
                    }

                    MarkSlotChanged(fromInv, fromIdx);
                    fromBe?.MarkDirty(true);
                    MarkSlotChanged(toInv, toIdx);
                    toBe?.MarkDirty(true);

                    return new
                    {
                        moved,
                        from = DescribeSlot(srcSlot),
                        to = DescribeSlot(dstSlot)
                    };
                }

                private Entity ResolveEntityTarget(JObject body, IPlayer player)
                {
                    if (body.Value<long?>("entityId") is long eid)
                    {
                        return _api.World.GetEntityById(eid)
                               ?? throw new InvalidOperationException($"Entity with id {eid} not found.");
                    }

                    var code = body.Value<string>("code")?.Trim();
                    if (string.IsNullOrWhiteSpace(code))
                        throw new ArgumentException("Provide either 'entityId' or 'code'.");

                    var center = body.ContainsKey("x") && body.ContainsKey("y") && body.ContainsKey("z")
                        ? new Vec3d(body.Value<double>("x"), body.Value<double>("y"), body.Value<double>("z"))
                        : player?.Entity?.Pos?.XYZ ?? _api.World?.DefaultSpawnPosition?.XYZ ?? new Vec3d(0, 110, 0);
                    float radius = Math.Clamp(body.Value<float?>("radius") ?? 16f, 1f, 128f);
                    var found = _api.World.GetEntitiesAround(center, radius, radius) ?? Array.Empty<Entity>();
                    var target = found
                        .Where(e => e?.Code != null &&
                                    (string.Equals(e.Code.ToString(), code, StringComparison.OrdinalIgnoreCase) ||
                                     e.Code.ToString().IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0))
                        .OrderBy(e => e.Pos.DistanceTo(center))
                        .FirstOrDefault();
                    return target ?? throw new InvalidOperationException($"No entity matching '{code}' found within {radius} blocks.");
                }

                private object HandleInteractEntity(JObject body)
                {
                    var player = ResolvePlayer(body.Value<string>("playerName"))
                                 ?? throw new InvalidOperationException("No online player found for interact_entity.");
                    var entity = ResolveEntityTarget(body, player);
                    var slot = player.InventoryManager?.ActiveHotbarSlot;
                    var hitPos = new Vec3d(
                        body.Value<double?>("hitX") ?? 0,
                        body.Value<double?>("hitY") ?? 0.5,
                        body.Value<double?>("hitZ") ?? 0);
                    var before = entity.WatchedAttributes?.ToJsonToken();
                    entity.OnInteract(player.Entity, slot, hitPos, EnumInteractMode.Interact);
                    var after = entity.WatchedAttributes?.ToJsonToken();
                    return new
                    {
                        entityId = entity.EntityId,
                        code = entity.Code?.ToString(),
                        watchedAttributesBefore = before,
                        watchedAttributesAfter = after,
                        activeSlotAfter = DescribeSlot(slot)
                    };
                }

                private object HandleAttackEntity(JObject body)
                {
                    var player = ResolvePlayer(body.Value<string>("playerName"))
                                 ?? throw new InvalidOperationException("No online player found for attack_entity.");
                    var entity = ResolveEntityTarget(body, player);
                    float damage = body.Value<float?>("damage") ?? 1.0f;
                    var typeRaw = body.Value<string>("damageType") ?? "PiercingAttack";
                    if (!Enum.TryParse<EnumDamageType>(typeRaw, true, out var dmgType))
                        dmgType = EnumDamageType.PiercingAttack;

                    bool aliveBefore = entity.Alive;
                    float? healthBefore = entity.WatchedAttributes?.GetTreeAttribute("health")?.GetFloat("currenthealth");
                    var dmgSource = new DamageSource
                    {
                        Source = EnumDamageSource.Player,
                        SourceEntity = player.Entity,
                        Type = dmgType
                    };
                    bool damageApplied = entity.ReceiveDamage(dmgSource, damage);
                    float? healthAfter = entity.WatchedAttributes?.GetTreeAttribute("health")?.GetFloat("currenthealth");
                    return new
                    {
                        entityId = entity.EntityId,
                        code = entity.Code?.ToString(),
                        damageType = dmgType.ToString(),
                        damageRequested = damage,
                        damageApplied,
                        aliveBefore,
                        aliveAfter = entity.Alive,
                        healthBefore,
                        healthAfter,
                        watchedAttributesAfter = entity.WatchedAttributes?.ToJsonToken()
                    };
                }

                private static BlockFacing ParseFacing(string face) =>
                    (face ?? "up").Trim().ToLowerInvariant() switch
                    {
                        "north" => BlockFacing.NORTH,
                        "east" => BlockFacing.EAST,
                        "south" => BlockFacing.SOUTH,
                        "west" => BlockFacing.WEST,
                        "down" => BlockFacing.DOWN,
                        _ => BlockFacing.UP
                    };

                private static bool TreeValueMatches(IAttribute attr, JToken expected)
                {
                    if (attr == null) return false;
                    switch (expected.Type)
                    {
                        case JTokenType.Integer:
                        {
                            long exp = expected.Value<long>();
                            if (attr is IntAttribute ia) return ia.value == exp;
                            if (attr is LongAttribute la) return la.value == exp;
                            if (attr is FloatAttribute fa) return Math.Abs(fa.value - exp) < 1e-4;
                            if (attr is DoubleAttribute da) return Math.Abs(da.value - exp) < 1e-6;
                            return false;
                        }
                        case JTokenType.Float:
                        {
                            double exp = expected.Value<double>();
                            if (attr is FloatAttribute fa) return Math.Abs(fa.value - exp) < Math.Max(1e-4, Math.Abs(exp) * 1e-4);
                            if (attr is DoubleAttribute da) return Math.Abs(da.value - exp) < Math.Max(1e-6, Math.Abs(exp) * 1e-6);
                            if (attr is IntAttribute ia) return Math.Abs(ia.value - exp) < 1e-4;
                            if (attr is LongAttribute la) return Math.Abs(la.value - exp) < 1e-4;
                            return false;
                        }
                        case JTokenType.Boolean:
                            return attr is BoolAttribute ba && ba.value == expected.Value<bool>();
                        case JTokenType.String:
                            return attr is StringAttribute sa && string.Equals(sa.value, expected.Value<string>() ?? "", StringComparison.Ordinal);
                        default:
                            return true;
                    }
                }

                private static void CollectKeyPersistence(string prefix, JObject obj, ITreeAttribute tree, List<string> persisted, List<string> dropped)
                {
                    foreach (var prop in obj.Properties())
                    {
                        var fullKey = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                        if (prop.Value.Type == JTokenType.Null)
                        {
                            (tree.HasAttribute(prop.Name) ? dropped : persisted).Add(fullKey);
                        }
                        else if (prop.Value is JObject childObj)
                        {
                            var subTree = tree.GetTreeAttribute(prop.Name);
                            if (subTree != null) CollectKeyPersistence(fullKey, childObj, subTree, persisted, dropped);
                            else dropped.Add(fullKey);
                        }
                        else
                        {
                            (tree.HasAttribute(prop.Name) && TreeValueMatches(tree[prop.Name], prop.Value) ? persisted : dropped).Add(fullKey);
                        }
                    }
                }

                private static void SetNumericAttribute(TreeAttribute tree, string key, JToken tok)
                {
                    var existing = tree[key];
                    if (tok.Type == JTokenType.Integer)
                    {
                        long v = tok.Value<long>();
                        if (existing is IntAttribute) tree.SetInt(key, (int)Math.Clamp(v, int.MinValue, int.MaxValue));
                        else if (existing is LongAttribute) tree.SetLong(key, v);
                        else if (existing is FloatAttribute) tree.SetFloat(key, v);
                        else if (existing is DoubleAttribute) tree.SetDouble(key, v);
                        else if (v >= int.MinValue && v <= int.MaxValue) tree.SetInt(key, (int)v);
                        else tree.SetLong(key, v);
                        return;
                    }
                    double dv = tok.Value<double>();
                    if (existing is FloatAttribute) tree.SetFloat(key, (float)dv);
                    else if (existing is DoubleAttribute) tree.SetDouble(key, dv);
                    else if (existing is IntAttribute) tree.SetInt(key, (int)Math.Clamp(Math.Round(dv), int.MinValue, int.MaxValue));
                    else if (existing is LongAttribute) tree.SetLong(key, (long)Math.Round(dv));
                    else if (Math.Abs(dv) <= float.MaxValue) tree.SetFloat(key, (float)dv);
                    else tree.SetDouble(key, dv);
                }

                private static void ApplyJsonToTree(TreeAttribute tree, JObject obj)
                {
                    foreach (var prop in obj.Properties())
                    {
                        var tok = prop.Value;
                        switch (tok.Type)
                        {
                            case JTokenType.Integer:
                            case JTokenType.Float:
                                SetNumericAttribute(tree, prop.Name, tok);
                                break;
                            case JTokenType.Boolean:
                                tree.SetBool(prop.Name, tok.Value<bool>());
                                break;
                            case JTokenType.String:
                                tree.SetString(prop.Name, tok.Value<string>() ?? "");
                                break;
                            case JTokenType.Null:
                                tree.RemoveAttribute(prop.Name);
                                break;
                            case JTokenType.Object:
                            {
                                var child = tree.GetTreeAttribute(prop.Name) as TreeAttribute ?? new TreeAttribute();
                                ApplyJsonToTree(child, (JObject)tok);
                                tree[prop.Name] = child;
                                break;
                            }
                        }
                    }
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object SetActiveSlotOnClient(object capiObj, int index)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var player = capi.World?.Player ?? throw new InvalidOperationException("No client player available.");
                    player.InventoryManager.ActiveHotbarSlotNumber = index;
                    return new { activeIndex = index, activeSlot = DescribeSlot(player.InventoryManager.ActiveHotbarSlot) };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object LookAtOnClient(object capiObj, double tx, double ty, double tz)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var entity = capi.World?.Player?.Entity ?? throw new InvalidOperationException("No client player entity available.");
                    var eye = entity.Pos.XYZ + entity.LocalEyePos;
                    double dx = tx - eye.X;
                    double dy = ty - eye.Y;
                    double dz = tz - eye.Z;
                    double horiz = Math.Sqrt(dx * dx + dz * dz);
                    float yaw = (float)Math.Atan2(dx, dz);
                    // VS camera convention: pitch=PI is level, >PI looks down, <PI looks up.
                    float pitch = (float)(Math.PI - Math.Atan2(dy, Math.Max(1e-6, horiz)));
                    entity.Pos.Yaw = yaw;
                    entity.Pos.Pitch = pitch;
                    capi.Input.MouseYaw = yaw;
                    capi.Input.MousePitch = pitch;
                    return new
                    {
                        from = new { x = eye.X, y = eye.Y, z = eye.Z },
                        to = new { x = tx, y = ty, z = tz },
                        yaw,
                        pitch
                    };
                }

                private static void TryApplyNonPersistedFields(BlockEntity be, JObject patchObj, List<string> droppedKeys, List<string> reflectedKeys)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
                    var beType = be.GetType();
                    foreach (var key in droppedKeys.ToList())
                    {
                        if (key.Contains('.')) continue;
                        var prop = patchObj.Properties().FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                        if (prop == null) continue;
                        var field = beType.GetField(key, flags);
                        if (field != null && TryConvertToken(prop.Value, field.FieldType, out var fVal))
                        {
                            try { field.SetValue(be, fVal); reflectedKeys.Add(key); droppedKeys.Remove(key); continue; } catch { }
                        }
                        var pi = beType.GetProperty(key, flags);
                        if (pi != null && pi.CanWrite && TryConvertToken(prop.Value, pi.PropertyType, out var pVal))
                        {
                            try { pi.SetValue(be, pVal); reflectedKeys.Add(key); droppedKeys.Remove(key); } catch { }
                        }
                    }
                }

                private static bool TryConvertToken(JToken tok, Type targetType, out object value)
                {
                    value = null;
                    var t = Nullable.GetUnderlyingType(targetType) ?? targetType;
                    try
                    {
                        if (tok.Type == JTokenType.Null) { value = null; return !t.IsValueType || Nullable.GetUnderlyingType(targetType) != null; }
                        if (t == typeof(bool) && tok.Type == JTokenType.Boolean) { value = tok.Value<bool>(); return true; }
                        if (t == typeof(int) && tok.Type == JTokenType.Integer) { value = tok.Value<int>(); return true; }
                        if (t == typeof(long) && tok.Type == JTokenType.Integer) { value = tok.Value<long>(); return true; }
                        if (t == typeof(float) && tok.Type is JTokenType.Integer or JTokenType.Float) { value = tok.Value<float>(); return true; }
                        if (t == typeof(double) && tok.Type is JTokenType.Integer or JTokenType.Float) { value = tok.Value<double>(); return true; }
                        if (t == typeof(string) && tok.Type == JTokenType.String) { value = tok.Value<string>(); return true; }
                    }
                    catch { }
                    return false;
                }

                private static IEnumerable<GuiComposer> EnumerateComposers(GuiDialog dlg)
                {
                    if (dlg.SingleComposer != null) yield return dlg.SingleComposer;
                    var compProp = dlg.GetType().GetProperty("Composers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (compProp?.GetValue(dlg) is System.Collections.IDictionary dict)
                    {
                        List<object> snapshot;
                        try { snapshot = dict.Values.Cast<object>().ToList(); }
                        catch { yield break; }
                        foreach (var val in snapshot)
                        {
                            if (val is GuiComposer c && c != dlg.SingleComposer) yield return c;
                        }
                    }
                }

                private static string ExtractElementText(GuiElement elem)
                {
                    var t = elem.GetType();
                    foreach (var name in new[] { "Text", "text", "GetText" })
                    {
                        var prop = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (prop != null && prop.PropertyType == typeof(string))
                        {
                            var val = prop.GetValue(elem) as string;
                            if (!string.IsNullOrEmpty(val)) return val.Length > 500 ? val.Substring(0, 500) : val;
                        }
                        var field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (field != null && field.FieldType == typeof(string))
                        {
                            var val = field.GetValue(elem) as string;
                            if (!string.IsNullOrEmpty(val)) return val.Length > 500 ? val.Substring(0, 500) : val;
                        }
                    }
                    var m = t.GetMethod("GetText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (m != null && m.ReturnType == typeof(string))
                    {
                        var val = m.Invoke(elem, null) as string;
                        if (!string.IsNullOrEmpty(val)) return val.Length > 500 ? val.Substring(0, 500) : val;
                    }
                    var compField = t.GetField("Components", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (compField?.GetValue(elem) is System.Collections.IEnumerable components)
                    {
                        var sb = new System.Text.StringBuilder();
                        foreach (var comp in components)
                        {
                            if (comp == null || sb.Length >= 500) continue;
                            var ct = comp.GetType();
                            var part = (ct.GetProperty("DisplayText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(comp) as string)
                                       ?? (ct.GetField("DisplayText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(comp) as string)
                                       ?? (ct.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(comp) as string);
                            if (!string.IsNullOrEmpty(part)) sb.Append(part);
                        }
                        var joined = sb.ToString().Trim();
                        if (!string.IsNullOrEmpty(joined)) return joined.Length > 500 ? joined.Substring(0, 500) : joined;
                    }
                    return null;
                }

                private static IDictionary<string, GuiElement> GetComposerElements(GuiComposer comp, string fieldName)
                {
                    if (comp == null) return null;
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
                    var f = comp.GetType().GetField(fieldName, flags);
                    if (f?.GetValue(comp) is IDictionary<string, GuiElement> fd) return fd;
                    var p = comp.GetType().GetProperty(fieldName, flags);
                    return p?.GetValue(comp) as IDictionary<string, GuiElement>;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object ReadGuiOnClient(object capiObj, string filter)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var dialogs = new List<object>();
                    var guiSnapshot = capi.Gui.OpenedGuis.ToList();
                    foreach (var gui in guiSnapshot)
                    {
                        if (gui == null) continue;
                        var typeName = gui.GetType().Name;
                        if (!string.IsNullOrWhiteSpace(filter) && typeName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        try
                        {
                            var buttons = new List<object>();
                            var controls = new List<object>();
                            var texts = new List<object>();
                            var seenTextKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            void CollectTexts(IDictionary<string, GuiElement> elems)
                            {
                                if (elems == null) return;
                                List<KeyValuePair<string, GuiElement>> snapshot;
                                try { snapshot = elems.ToList(); }
                                catch { return; }
                                foreach (var kv in snapshot)
                                {
                                    if (texts.Count >= 50 || kv.Value == null || !seenTextKeys.Add(kv.Key)) continue;
                                    var en = kv.Value.GetType().Name;
                                    if (en.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0
                                        && en.IndexOf("Button", StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        var txt = ExtractElementText(kv.Value);
                                        if (!string.IsNullOrWhiteSpace(txt))
                                        {
                                            texts.Add(new { key = kv.Key, type = en, text = txt });
                                        }
                                    }
                                }
                            }
                            foreach (var comp in EnumerateComposers(gui))
                            {
                                var interactive = GetComposerElements(comp, "interactiveElements");
                                if (interactive != null)
                                {
                                    List<KeyValuePair<string, GuiElement>> intSnapshot;
                                    try { intSnapshot = interactive.ToList(); }
                                    catch { intSnapshot = new List<KeyValuePair<string, GuiElement>>(); }
                                    foreach (var kv in intSnapshot)
                                    {
                                        if (kv.Value == null) continue;
                                        var elemType = kv.Value.GetType();
                                        var en = elemType.Name;
                                        var enabledProp = elemType.GetProperty("Enabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                        bool? enabled = enabledProp?.GetValue(kv.Value) as bool?;
                                        var onProp = elemType.GetProperty("On", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                        bool? on = onProp?.GetValue(kv.Value) as bool?;
                                        if (en.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            if (buttons.Count < 50)
                                                buttons.Add(new { key = kv.Key, type = en, text = ExtractElementText(kv.Value), enabled, on });
                                        }
                                        else if (controls.Count < 50 &&
                                                 (en.IndexOf("Toggle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("Switch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("Tab", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("Checkbox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("Slider", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("DropDown", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  en.IndexOf("Input", StringComparison.OrdinalIgnoreCase) >= 0))
                                        {
                                            controls.Add(new { key = kv.Key, type = en, text = ExtractElementText(kv.Value), enabled, on });
                                        }
                                    }
                                }
                                CollectTexts(interactive);
                                CollectTexts(GetComposerElements(comp, "staticElements"));
                            }
                            dialogs.Add(new { type = typeName, buttons, controls, texts });
                        }
                        catch (Exception ex)
                        {
                            dialogs.Add(new { type = typeName, error = ex.Message });
                        }
                    }
                    return new { count = dialogs.Count, dialogs };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object ClickButtonOnClient(object capiObj, string dialogFilter, string label, string key)
                {
                    if (string.IsNullOrWhiteSpace(label) && string.IsNullOrWhiteSpace(key))
                        throw new ArgumentException("Provide 'key' or 'label' for click_button.");
                    var capi = (ICoreClientAPI)capiObj;
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var guiSnapshot = capi.Gui.OpenedGuis.ToList();
                    foreach (var gui in guiSnapshot)
                    {
                        if (gui == null) continue;
                        var typeName = gui.GetType().Name;
                        if (!string.IsNullOrWhiteSpace(dialogFilter) && typeName.IndexOf(dialogFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        foreach (var comp in EnumerateComposers(gui))
                        {
                            var interactive = GetComposerElements(comp, "interactiveElements");
                            if (interactive == null) continue;
                            List<KeyValuePair<string, GuiElement>> intSnapshot;
                            try { intSnapshot = interactive.ToList(); }
                            catch { continue; }
                            foreach (var kv in intSnapshot)
                            {
                                if (kv.Value == null) continue;
                                var btnText = ExtractElementText(kv.Value) ?? "";
                                bool keyMatch = !string.IsNullOrWhiteSpace(key) && string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase);
                                bool labelMatch = !string.IsNullOrWhiteSpace(label) && btnText.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0;
                                if (!keyMatch && !labelMatch) continue;

                                var onClickField = kv.Value.GetType().GetField("onClick", flags) ?? kv.Value.GetType().GetField("OnClick", flags);
                                if (onClickField?.GetValue(kv.Value) is Delegate del)
                                {
                                    var result = del.DynamicInvoke();
                                    return new { clicked = true, dialog = typeName, key = kv.Key, label = btnText, result = result?.ToString() };
                                }
                                var onClickProp = kv.Value.GetType().GetProperty("OnClick", flags) ?? kv.Value.GetType().GetProperty("onClick", flags);
                                if (onClickProp?.GetValue(kv.Value) is Delegate propDel)
                                {
                                    var result = propDel.DynamicInvoke();
                                    return new { clicked = true, dialog = typeName, key = kv.Key, label = btnText, result = result?.ToString() };
                                }
                            }
                        }
                    }
                    return new { clicked = false, dialogFilter, label, key };
                }

                private object RequireClientApi(string kind)
                {
                    if (_capiObj == null)
                    {
                        throw new InvalidOperationException($"Interact kind '{kind}' requires a client bridge (mode='client' or 'multiplayer' with side='client').");
                    }
                    return _capiObj;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object ListGuisOnClient(object capiObj)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var opened = new List<object>();
                    var loaded = new List<object>();
                    foreach (var gui in capi.Gui.OpenedGuis.ToList())
                    {
                        if (gui == null) continue;
                        opened.Add(DescribeGui(gui));
                    }
                    foreach (var gui in capi.Gui.LoadedGuis.ToList())
                    {
                        if (gui == null) continue;
                        loaded.Add(DescribeGui(gui));
                    }
                    return new { openedCount = opened.Count, opened, loadedCount = loaded.Count, loaded };
                }

                private static object DescribeGui(GuiDialog gui) => new
                {
                    type = gui.GetType().Name,
                    fullType = gui.GetType().FullName,
                    toggleKey = gui.ToggleKeyCombinationCode,
                    dialogType = gui.DialogType.ToString(),
                    isOpened = gui.IsOpened()
                };

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object CloseGuisOnClient(object capiObj, string filter)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var closed = new List<string>();
                    var snapshot = capi.Gui.OpenedGuis.Where(g => g != null).ToList();
                    foreach (var gui in snapshot)
                    {
                        bool match = !string.IsNullOrWhiteSpace(filter)
                            ? gui.GetType().Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                              (!string.IsNullOrWhiteSpace(gui.ToggleKeyCombinationCode) &&
                               gui.ToggleKeyCombinationCode.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            : gui.DialogType == EnumDialogType.Dialog;

                        if (!match) continue;
                        if (gui.TryClose())
                        {
                            closed.Add(gui.GetType().Name);
                        }
                    }
                    return new { closedCount = closed.Count, closed };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object ConfirmCharacterOnClient(object capiObj)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var dlg = capi.Gui.OpenedGuis.FirstOrDefault(g =>
                        g != null && string.Equals(g.GetType().Name, "GuiDialogCreateCharacter", StringComparison.OrdinalIgnoreCase));
                    if (dlg == null)
                    {
                        return new { found = false, confirmed = false };
                    }

                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var onNext = dlg.GetType().GetMethod("OnNext", flags);
                    if (onNext != null)
                    {
                        onNext.Invoke(dlg, null);
                    }

                    if (dlg.IsOpened())
                    {
                        var onConfirm = dlg.GetType().GetMethod("OnConfirm", flags);
                        if (onConfirm != null)
                        {
                            onConfirm.Invoke(dlg, null);
                        }
                        else
                        {
                            dlg.TryClose();
                        }
                    }

                    return new
                    {
                        found = true,
                        confirmed = !dlg.IsOpened(),
                        stillOpened = dlg.IsOpened()
                    };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object OpenGuiOnClient(object capiObj, string guiName, string pageCode, bool toggle)
                {
                    if (string.IsNullOrWhiteSpace(guiName))
                    {
                        throw new ArgumentException("Missing 'gui' (e.g. {\"gui\":\"handbook\"}, inventory, character, or dialog/hotkey name) for open_gui.");
                    }

                    var capi = (ICoreClientAPI)capiObj;
                    var key = guiName.Trim().ToLowerInvariant();
                    string[] candidates = key switch
                    {
                        "inventory" => new[] { "inventorydialog", "GuiDialogInventory" },
                        "character" => new[] { "characterdialog", "GuiDialogCharacter" },
                        "handbook" => new[] { "handbook", "GuiDialogSurvivalHandbook", "GuiDialogHandbook" },
                        "creative" => new[] { "creativeslot", "inventorydialog", "GuiDialogInventory" },
                        _ => new[] { guiName.Trim() }
                    };

                    GuiDialog target = null;
                    foreach (var c in candidates)
                    {
                        target = capi.Gui.LoadedGuis.FirstOrDefault(g =>
                            g != null && (
                                string.Equals(g.ToggleKeyCombinationCode, c, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(g.GetType().Name, c, StringComparison.OrdinalIgnoreCase)));
                        if (target != null) break;
                    }

                    if (target == null)
                    {
                        foreach (var c in candidates)
                        {
                            target = capi.Gui.LoadedGuis.FirstOrDefault(g =>
                                g != null && g.GetType().Name.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (target != null) break;
                        }
                    }

                    if (target == null)
                    {
                        foreach (var c in candidates)
                        {
                            var hk = capi.Input.GetHotKeyByCode(c);
                            if (hk?.Handler == null) continue;
                            bool handled = hk.Handler(hk.CurrentMapping);
                            if (!string.IsNullOrWhiteSpace(pageCode) && key == "handbook")
                            {
                                target = capi.Gui.OpenedGuis.FirstOrDefault(g =>
                                             g != null && g.GetType().Name.IndexOf("Handbook", StringComparison.OrdinalIgnoreCase) >= 0)
                                         ?? capi.Gui.LoadedGuis.FirstOrDefault(g =>
                                             g != null && g.GetType().Name.IndexOf("Handbook", StringComparison.OrdinalIgnoreCase) >= 0);
                                if (target != null)
                                {
                                    break;
                                }
                            }
                            return new { opened = handled, hotkey = hk.Code, method = "hotkey" };
                        }
                    }

                    if (target != null)
                    {
                        if (!string.IsNullOrWhiteSpace(pageCode) && key == "handbook")
                        {
                            if (!target.IsOpened()) target.TryOpen();
                            var openPageMi = target.GetType().GetMethod("OpenDetailPageFor", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string) }, null);
                            if (openPageMi == null)
                            {
                                return new { opened = target.IsOpened(), gui = target.GetType().Name, method = "dialog", pageCode, pageFound = false, note = "OpenDetailPageFor not found." };
                            }

                            var pageCandidates = new List<string> { pageCode };
                            var normalized = pageCode.StartsWith("item-game:", StringComparison.OrdinalIgnoreCase)
                                ? "item-" + pageCode.Substring("item-game:".Length)
                                : pageCode.StartsWith("block-game:", StringComparison.OrdinalIgnoreCase)
                                    ? "block-" + pageCode.Substring("block-game:".Length)
                                    : pageCode.StartsWith("game:", StringComparison.OrdinalIgnoreCase)
                                        ? pageCode.Substring("game:".Length)
                                        : null;
                            if (normalized != null && !pageCandidates.Contains(normalized))
                            {
                                pageCandidates.Add(normalized);
                            }

                            var bareCodes = pageCandidates.ToList();
                            foreach (var bc in bareCodes)
                            {
                                if (bc.StartsWith("item-", StringComparison.OrdinalIgnoreCase) ||
                                    bc.StartsWith("block-", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                                var itemCode = "item-" + bc;
                                var blockCode = "block-" + bc;
                                if (!pageCandidates.Contains(itemCode)) pageCandidates.Add(itemCode);
                                if (!pageCandidates.Contains(blockCode)) pageCandidates.Add(blockCode);
                            }

                            var pageFound = false;
                            string resolvedPage = null;
                            foreach (var pc in pageCandidates)
                            {
                                var res = openPageMi.Invoke(target, new object[] { pc });
                                if (res is bool b && b)
                                {
                                    resolvedPage = pc;
                                    pageFound = true;
                                    break;
                                }
                            }

                            var loadingField = target.GetType().GetField("loadingPagesAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            bool loadingPages = loadingField != null && loadingField.GetValue(target) is bool lf && lf;
                            var pagesField = target.GetType().GetField("pageElementByPageCode", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            int pageCount = pagesField?.GetValue(target) is System.Collections.ICollection col ? col.Count : -1;

                            return new
                            {
                                opened = target.IsOpened(),
                                gui = target.GetType().Name,
                                method = "OpenDetailPageFor",
                                pageCode = resolvedPage ?? pageCode,
                                pageFound,
                                loadingPagesAsync = loadingPages,
                                pageCount
                            };
                        }

                        if (toggle)
                        {
                            target.Toggle();
                        }
                        else if (!target.IsOpened())
                        {
                            target.TryOpen();
                        }
                        return new
                        {
                            opened = target.IsOpened(),
                            result = target.IsOpened(),
                            gui = target.GetType().Name,
                            toggleKey = target.ToggleKeyCombinationCode,
                            method = "dialog"
                        };
                    }

                    throw new InvalidOperationException($"GUI or hotkey '{guiName}' not found among loaded client GUIs/hotkeys.");
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object TriggerHotkeyOnClient(object capiObj, string hotkeyCode)
                {
                    if (string.IsNullOrWhiteSpace(hotkeyCode))
                    {
                        throw new ArgumentException("Missing 'hotkey' for trigger_hotkey.");
                    }

                    var capi = (ICoreClientAPI)capiObj;
                    var hk = capi.Input.GetHotKeyByCode(hotkeyCode.Trim());
                    if (hk == null)
                    {
                        throw new InvalidOperationException($"Hotkey '{hotkeyCode}' is not registered on this client.");
                    }

                    bool handled = hk.Handler != null && hk.Handler(hk.CurrentMapping);
                    return new { hotkey = hk.Code, handled };
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object SetCameraModeOnClient(object capiObj, JObject body)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var world = capi.World;
                    var camField = world.GetType().GetField("MainCamera", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var mainCamera = camField?.GetValue(world)
                                     ?? throw new InvalidOperationException("ClientMain.MainCamera field was not found or is null.");
                    var camType = mainCamera.GetType();
                    var baseFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                    var modeSpec = body.Value<string>("mode") ?? body.Value<string>("cameraMode");
                    EnumCameraMode appliedMode = capi.World.Player?.CameraMode ?? EnumCameraMode.FirstPerson;
                    if (!string.IsNullOrWhiteSpace(modeSpec))
                    {
                        var normalized = modeSpec.Trim().ToLowerInvariant();
                        int modeValue = normalized switch
                        {
                            "0" or "first" or "firstperson" or "first_person" => 0,
                            "1" or "third" or "thirdperson" or "third_person" => 1,
                            "2" or "overhead" => 2,
                            _ => throw new ArgumentException($"Unsupported camera mode '{modeSpec}'. Use first, third, or overhead.")
                        };

                        var enumMode = Enum.ToObject(typeof(EnumCameraMode), modeValue);
                        appliedMode = (EnumCameraMode)enumMode;
                        var setModeMi = camType.GetMethod("SetMode", baseFlags, null, new[] { typeof(EnumCameraMode) }, null);
                        if (setModeMi != null)
                        {
                            setModeMi.Invoke(mainCamera, new[] { enumMode });
                        }
                        else
                        {
                            var modeProp = camType.GetProperty("CameraMode", baseFlags);
                            var modeField = camType.GetField("CameraMode", baseFlags);
                            if (modeProp != null) modeProp.SetValue(mainCamera, enumMode);
                            else if (modeField != null) modeField.SetValue(mainCamera, enumMode);
                            else throw new MissingMethodException("Camera.SetMode and Camera.CameraMode were not found.");
                        }
                    }

                    // 3rd-person distance zoom (set both current and target so OnBeforeRenderFrame3D does not lerp it back)
                    float? minDist = ReadFloatField(mainCamera, "TppCameraDistanceMin");
                    float? maxDist = ReadFloatField(mainCamera, "TppCameraDistanceMax");
                    float? appliedDist = ReadFloatField(mainCamera, "Tppcameradistance");
                    var reqDist = body.Value<float?>("distance") ?? body.Value<float?>("zoom");
                    if (reqDist.HasValue)
                    {
                        float lo = minDist ?? 0f;
                        float hi = maxDist ?? 50f;
                        float clamped = Math.Clamp(reqDist.Value, lo, Math.Max(lo, hi));
                        WriteFloatField(mainCamera, "Tppcameradistance", clamped);
                        WriteFloatField(mainCamera, "targetCameraDistance", clamped);
                        appliedDist = clamped;
                    }

                    // Lens FOV zoom (10..120 deg) for tight inspection without clipping into the player
                    var reqFovDeg = body.Value<float?>("fovDegrees") ?? body.Value<float?>("fov");
                    float? appliedFovDeg = null;
                    var fovProp = camType.GetProperty("Fov", baseFlags);
                    if (reqFovDeg.HasValue && fovProp != null)
                    {
                        float clampedDeg = Math.Clamp(reqFovDeg.Value, 10f, 120f);
                        fovProp.SetValue(mainCamera, clampedDeg * (float)(Math.PI / 180.0));
                        appliedFovDeg = clampedDeg;
                    }
                    else if (fovProp?.GetValue(mainCamera) is float currentFovRad)
                    {
                        appliedFovDeg = (float)Math.Round(currentFovRad * (180.0 / Math.PI), 2);
                    }

                    // Direct orbit angle via ClientMain.mouseYaw / mousePitch (read every frame by PlayerCamera)
                    var reqYaw = body.Value<float?>("yaw");
                    var reqPitch = body.Value<float?>("pitch");
                    if (reqYaw.HasValue) WriteFloatField(world, "mouseYaw", reqYaw.Value);
                    if (reqPitch.HasValue) WriteFloatField(world, "mousePitch", Math.Clamp(reqPitch.Value, -1.55f, 1.55f));
                    float? appliedYaw = ReadFloatField(world, "mouseYaw");
                    float? appliedPitch = ReadFloatField(world, "mousePitch");

                    // Optional framing offset on Camera.CameraOffset.Translation (useful for inspecting hands/feet/props)
                    float? offX = body.Value<float?>("offsetX");
                    float? offY = body.Value<float?>("offsetY");
                    float? offZ = body.Value<float?>("offsetZ");
                    object offsetObj = null;
                    var offsetField = camType.GetField("CameraOffset", baseFlags);
                    if (offsetField?.GetValue(mainCamera) is ModelTransform mt)
                    {
                        if (offX.HasValue || offY.HasValue || offZ.HasValue)
                        {
                            mt.Translation.Set(
                                offX ?? mt.Translation.X,
                                offY ?? mt.Translation.Y,
                                offZ ?? mt.Translation.Z);
                        }
                        offsetObj = new { x = mt.Translation.X, y = mt.Translation.Y, z = mt.Translation.Z };
                    }

                    return new
                    {
                        cameraMode = appliedMode.ToString(),
                        value = (int)appliedMode,
                        distance = appliedDist,
                        minDistance = minDist,
                        maxDistance = maxDist,
                        fovDegrees = appliedFovDeg,
                        yaw = appliedYaw,
                        pitch = appliedPitch,
                        offset = offsetObj
                    };
                }

                private static float? ReadFloatField(object obj, string name)
                {
                    var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var fi = obj.GetType().GetField(name, flags);
                    if (fi == null) return null;
                    var v = fi.GetValue(obj);
                    if (v is float f) return f;
                    if (v is int i) return i;
                    return null;
                }

                private static void WriteFloatField(object obj, string name, float value)
                {
                    var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var fi = obj.GetType().GetField(name, flags);
                    if (fi == null) return;
                    if (fi.FieldType == typeof(float)) fi.SetValue(obj, value);
                    else if (fi.FieldType == typeof(int)) fi.SetValue(obj, (int)Math.Round(value));
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static object SetWindowSizeOnClient(object capiObj, JObject body)
                {
                    int reqW = body.Value<int?>("width") ?? throw new ArgumentException("Missing 'width' for set_window_size (e.g. {\"width\":1280,\"height\":720}).");
                    int reqH = body.Value<int?>("height") ?? throw new ArgumentException("Missing 'height' for set_window_size (e.g. {\"width\":1280,\"height\":720}).");
                    int w = Math.Clamp(reqW, 256, 3840);
                    int h = Math.Clamp(reqH, 240, 2160);

                    var platform = ResolveScreenManagerPlatform(capiObj);
                    // Exit maximized/fullscreen state when possible so ClientSize resize takes effect cleanly.
                    try
                    {
                        var winField = platform.GetType().GetField("window", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var win = winField?.GetValue(platform);
                        var stateProp = win?.GetType().GetProperty("WindowState", BindingFlags.Instance | BindingFlags.Public);
                        if (stateProp != null && stateProp.CanWrite && stateProp.PropertyType.IsEnum)
                        {
                            var normalVal = Enum.ToObject(stateProp.PropertyType, 0);
                            stateProp.SetValue(win, normalVal);
                        }
                    }
                    catch { }

                    var setSizeMi = platform.GetType().GetMethod("SetWindowSize", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(int), typeof(int) }, null)
                                    ?? throw new MissingMethodException("Platform.SetWindowSize(int, int) was not found.");
                    setSizeMi.Invoke(platform, new object[] { w, h });

                    var capi = (ICoreClientAPI)capiObj;
                    return new
                    {
                        requestedWidth = w,
                        requestedHeight = h,
                        frameWidth = capi.Render.FrameWidth,
                        frameHeight = capi.Render.FrameHeight
                    };
                }

                private static object ResolveScreenManagerPlatform(object capiObj = null)
                {
                    if (capiObj is ICoreClientAPI capi && capi.World != null)
                    {
                        var worldPlatField = capi.World.GetType().GetField("Platform", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var worldPlatProp = capi.World.GetType().GetProperty("Platform", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var worldPlat = worldPlatField != null ? worldPlatField.GetValue(capi.World) : worldPlatProp?.GetValue(capi.World);
                        if (worldPlat != null) return worldPlat;
                    }

                    Type smType = null;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        smType = asm.GetType("Vintagestory.Client.ScreenManager", false)
                                 ?? asm.GetType("Vintagestory.Client.NoObf.ScreenManager", false);
                        if (smType != null) break;
                    }
                    if (smType == null)
                        throw new MissingMethodException("Neither ClientMain.Platform nor ScreenManager was found.");

                    var platformProp = smType.GetProperty("Platform", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var platformField = smType.GetField("Platform", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    return (platformProp != null ? platformProp.GetValue(null) : platformField?.GetValue(null))
                           ?? throw new InvalidOperationException("ScreenManager.Platform is null.");
                }

                private const int HandInteractStartHeldItemUse = 0; // EnumHandInteractNw.StartHeldItemUse (namespace moved in 1.22+)
                private const int HandInteractCancelHeldItemUse = 1; // EnumHandInteractNw.CancelHeldItemUse
                private const int HandInteractStopHeldItemUse = 2; // EnumHandInteractNw.StopHeldItemUse

                private static bool SendHeldInteractPacket(object capiObj, BlockSelection blockSel, int state, bool firstEvent)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    capi.Network.SendHandInteraction(
                        2,
                        blockSel,
                        null,
                        EnumHandInteract.HeldItemInteract,
                        state,
                        firstEvent,
                        EnumItemUseCancelReason.ReleasedMouse);
                    return true;
                }

                private async Task<object> HandleHeldInteractAsync(JObject body)
                {
                    int holdDurationMs = Math.Clamp(body.Value<int?>("holdDurationMs") ?? 0, 1, 10_000);
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    long listenerId = 0;
                    bool sentStart = false;
                    BlockSelection activeBlockSel = null;
                    EntityControls activeControls = null;
                    MouseButtonState heldMouse = null;
                    bool prevRight = false, prevAnyway = false;
                    void RestoreMouse()
                    {
                        if (heldMouse == null) return;
                        heldMouse.Right = prevRight;
                        ((ICoreClientAPI)_capiObj).Input.MouseWorldInteractAnyway = prevAnyway;
                        heldMouse = null;
                    }

                    _api.Event.EnqueueMainThreadTask(() =>
                    {
                        try
                        {
                            var player = ResolvePlayer(body.Value<string>("playerName"))
                                         ?? throw new InvalidOperationException("No online player found for held_interact.");
                            var slot = player.InventoryManager.ActiveHotbarSlot;
                            if (slot?.Itemstack == null) throw new InvalidOperationException("Active hotbar slot is empty.");

                            BlockSelection blockSel = null;
                            if (body.ContainsKey("x") && body.ContainsKey("y") && body.ContainsKey("z"))
                            {
                                var face = ParseFacing(body.Value<string>("face"));
                                var hitPos = new Vec3d(
                                    body.Value<double?>("hitX") ?? 0.5,
                                    body.Value<double?>("hitY") ?? 0.5,
                                    body.Value<double?>("hitZ") ?? 0.5);
                                blockSel = new BlockSelection
                                {
                                    Position = new BlockPos(body.Value<int>("x"), body.Value<int>("y"), body.Value<int>("z")),
                                    Face = face,
                                    HitPosition = hitPos
                                };
                            }
                            activeBlockSel = blockSel;

                            var handling = EnumHandHandling.NotHandled;
                            slot.Itemstack.Collectible.OnHeldInteractStart(slot, player.Entity, blockSel, null, true, ref handling);
                            var controls = player.Entity.Controls;
                            activeControls = controls;
                            if (handling != EnumHandHandling.NotHandled)
                            {
                                controls.HandUse = EnumHandInteract.HeldItemInteract;
                                controls.UsingCount = 0;
                                sentStart = _capiObj != null && SendHeldInteractPacket(_capiObj, blockSel, HandInteractStartHeldItemUse, true);
                                if (sentStart)
                                {
                                    // The game's client loop cancels the use unless the right mouse is held; hold it so the game itself steps, releases and sends StopHeldItemUse.
                                    var input = ((ICoreClientAPI)_capiObj).Input;
                                    heldMouse = input.InWorldMouseButton;
                                    prevRight = heldMouse.Right;
                                    prevAnyway = input.MouseWorldInteractAnyway;
                                    heldMouse.Right = true;
                                    input.MouseWorldInteractAnyway = true;
                                    controls.UsingBeginMS = _api.World.ElapsedMilliseconds;
                                }
                            }
                            var startedUtc = DateTime.UtcNow;
                            int steps = 0;

                            listenerId = _api.Event.RegisterGameTickListener(_ =>
                            {
                                try
                                {
                                    double elapsedMs = (DateTime.UtcNow - startedUtc).TotalMilliseconds;
                                    float secondsUsed = (float)(elapsedMs / 1000.0);
                                    steps++;
                                    if (heldMouse != null)
                                    {
                                        if (elapsedMs >= holdDurationMs) heldMouse.Right = false;
                                        if (elapsedMs >= holdDurationMs && controls.HandUse == EnumHandInteract.None)
                                        {
                                            _api.Event.UnregisterGameTickListener(listenerId);
                                            RestoreMouse();
                                            tcs.TrySetResult(OkPayload(new
                                            {
                                                handling = handling.ToString(),
                                                stopped = true,
                                                serverSynced = true,
                                                gameDriven = true,
                                                holdDurationMs,
                                                secondsUsed,
                                                steps = controls.UsingCount,
                                                activeSlot = DescribeSlot(slot)
                                            }));
                                        }
                                        return;
                                    }
                                    if (handling != EnumHandHandling.NotHandled)
                                    {
                                        controls.UsingCount++;
                                    }
                                    bool keepGoing = slot.Itemstack != null &&
                                                     slot.Itemstack.Collectible.OnHeldInteractStep(secondsUsed, slot, player.Entity, blockSel, null);
                                    if (elapsedMs >= holdDurationMs || !keepGoing)
                                    {
                                        _api.Event.UnregisterGameTickListener(listenerId);
                                        controls.HandUse = EnumHandInteract.None;
                                        if (slot.Itemstack != null)
                                        {
                                            slot.Itemstack.Collectible.OnHeldInteractStop(secondsUsed, slot, player.Entity, blockSel, null);
                                        }
                                        if (slot.StackSize <= 0)
                                        {
                                            slot.Itemstack = null;
                                            slot.MarkDirty();
                                        }
                                        if (sentStart && _capiObj != null)
                                        {
                                            SendHeldInteractPacket(_capiObj, blockSel, HandInteractStopHeldItemUse, false);
                                        }
                                        tcs.TrySetResult(OkPayload(new
                                        {
                                            handling = handling.ToString(),
                                            stopped = true,
                                            serverSynced = sentStart,
                                            holdDurationMs,
                                            secondsUsed,
                                            steps,
                                            activeSlot = DescribeSlot(slot)
                                        }));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _api.Event.UnregisterGameTickListener(listenerId);
                                    RestoreMouse();
                                    if (activeControls != null) activeControls.HandUse = EnumHandInteract.None;
                                    if (sentStart && _capiObj != null)
                                    {
                                        SendHeldInteractPacket(_capiObj, activeBlockSel, HandInteractCancelHeldItemUse, false);
                                    }
                                    tcs.TrySetResult(ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace));
                                }
                            }, 50);
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetResult(ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                    }, "vsmodbridge-held-interact");

                    int timeoutMs = Math.Max(MainThreadTimeoutMs, holdDurationMs + 5_000);
                    var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        try
                        {
                            _api.Event.EnqueueMainThreadTask(() =>
                            {
                                _api.Event.UnregisterGameTickListener(listenerId);
                                RestoreMouse();
                                if (activeControls != null) activeControls.HandUse = EnumHandInteract.None;
                                if (sentStart && _capiObj != null)
                                {
                                    SendHeldInteractPacket(_capiObj, activeBlockSel, HandInteractCancelHeldItemUse, false);
                                }
                            }, "vsmodbridge-held-interact-cleanup");
                        }
                        catch { }
                        return ErrorPayload($"held_interact timed out after {timeoutMs}ms.", "TimeoutException");
                    }

                    return await tcs.Task.ConfigureAwait(false);
                }

                private async Task<object> HandleWaitTicksAsync(JObject body)
                {
                    int targetTicks = Math.Clamp(body.Value<int?>("ticks") ?? 10, 1, 200);
                    int autoTimeoutMs = Math.Max(MainThreadTimeoutMs, Math.Min(targetTicks * 150, 120_000));
                    int timeoutMs = Math.Clamp(body.Value<int?>("timeoutMs") ?? autoTimeoutMs, 1_000, 120_000);
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    long listenerId = 0;
                    int elapsed = 0;

                    _api.Event.EnqueueMainThreadTask(() =>
                    {
                        listenerId = _api.Event.RegisterGameTickListener(_ =>
                        {
                            elapsed++;
                            if (elapsed >= targetTicks)
                            {
                                _api.Event.UnregisterGameTickListener(listenerId);
                                tcs.TrySetResult(OkPayload(new
                                {
                                    ticksElapsed = elapsed,
                                    totalHours = _api.World?.Calendar?.TotalHours ?? 0
                                }));
                            }
                        }, 50);
                    }, "vsmodbridge-wait");

                    var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        try
                        {
                            _api.Event.EnqueueMainThreadTask(() => _api.Event.UnregisterGameTickListener(listenerId), "vsmodbridge-wait-cleanup");
                        }
                        catch { }
                        return ErrorPayload($"wait_ticks timed out after {timeoutMs}ms (ticksElapsed={elapsed}/{targetTicks}).", "TimeoutException");
                    }

                    return await tcs.Task.ConfigureAwait(false);
                }

                private Task<object> HandleScreenshotAsync(JObject body)
                {
                    if (_capiObj == null)
                    {
                        return Task.FromResult(ErrorPayload("screenshot requires a client bridge (mode='client' or 'multiplayer' with side='client')."));
                    }

                    var outputPath = body.Value<string>("outputPath");
                    if (string.IsNullOrWhiteSpace(outputPath))
                    {
                        return Task.FromResult(ErrorPayload("Missing required 'outputPath'."));
                    }

                    int? width = body.Value<int?>("width");
                    int? height = body.Value<int?>("height");
                    bool scaleScreenshot = body.Value<bool?>("scaleScreenshot") ?? false;
                    bool flip = body.Value<bool?>("flip") ?? true;
                    bool hideGui = body.Value<bool?>("hideGui") ?? false;
                    return CaptureScreenshotOnClientAsync(_capiObj, outputPath, width, height, scaleScreenshot, flip, hideGui);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private async Task<object> CaptureScreenshotOnClientAsync(
                    object capiObj,
                    string outputPath,
                    int? width,
                    int? height,
                    bool scaleScreenshot,
                    bool flip,
                    bool hideGui)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    var stage = hideGui ? EnumRenderStage.AfterFinalComposition : EnumRenderStage.Done;
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var renderer = new OneShotScreenshotRenderer(capi, outputPath, width, height, scaleScreenshot, flip, hideGui, stage, tcs, OkPayload, ErrorPayload);

                    capi.Event.EnqueueMainThreadTask(() =>
                    {
                        try
                        {
                            capi.Event.RegisterRenderer(renderer, stage, "vsmodbridge-screenshot");
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetResult(ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                    }, "vsmodbridge-screenshot-reg");

                    var completed = await Task.WhenAny(tcs.Task, Task.Delay(10000)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        try
                        {
                            capi.Event.EnqueueMainThreadTask(() =>
                                capi.Event.UnregisterRenderer(renderer, stage),
                                "vsmodbridge-screenshot-cleanup");
                        }
                        catch { }
                        return ErrorPayload("Screenshot timed out after 10000ms waiting for a rendered frame.", "TimeoutException");
                    }

                    return await tcs.Task.ConfigureAwait(false);
                }

                private sealed class OneShotScreenshotRenderer : IRenderer
                {
                    private readonly ICoreClientAPI _capi;
                    private readonly string _outputPath;
                    private readonly int? _width;
                    private readonly int? _height;
                    private readonly bool _scaleScreenshot;
                    private readonly bool _flip;
                    private readonly bool _hideGui;
                    private readonly EnumRenderStage _stage;
                    private readonly TaskCompletionSource<object> _tcs;
                    private readonly System.Func<object, object> _ok;
                    private readonly System.Func<string, string, string, object> _err;
                    private int _done;

                    public double RenderOrder => 1.0;
                    public int RenderRange => 0;

                    public OneShotScreenshotRenderer(
                        ICoreClientAPI capi,
                        string outputPath,
                        int? width,
                        int? height,
                        bool scaleScreenshot,
                        bool flip,
                        bool hideGui,
                        EnumRenderStage stage,
                        TaskCompletionSource<object> tcs,
                        System.Func<object, object> ok,
                        System.Func<string, string, string, object> err)
                    {
                        _capi = capi;
                        _outputPath = outputPath;
                        _width = width;
                        _height = height;
                        _scaleScreenshot = scaleScreenshot;
                        _flip = flip;
                        _hideGui = hideGui;
                        _stage = stage;
                        _tcs = tcs;
                        _ok = ok;
                        _err = err;
                    }

                    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
                    {
                        if (Interlocked.Exchange(ref _done, 1) != 0) return;
                        try
                        {
                            int w = Math.Clamp(_width ?? _capi.Render.FrameWidth, 64, 3840);
                            int h = Math.Clamp(_height ?? _capi.Render.FrameHeight, 64, 2160);
                            var bitmapObj = GrabScreenshotCrossVersion(_capi, w, h, _scaleScreenshot, _flip);
                            if (!(bitmapObj is BitmapRef bitmap))
                            {
                                throw new InvalidOperationException("GrabScreenshot returned null or unexpected type.");
                            }

                            using (bitmap)
                            {
                                var dir = Path.GetDirectoryName(_outputPath);
                                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                                bitmap.Save(_outputPath);
                                var bytes = new FileInfo(_outputPath).Length;
                                _tcs.TrySetResult(_ok(new
                                {
                                    path = _outputPath,
                                    width = bitmap.Width,
                                    height = bitmap.Height,
                                    bytes,
                                    hideGui = _hideGui,
                                    renderStage = _stage.ToString()
                                }));
                            }
                        }
                        catch (Exception ex)
                        {
                            _tcs.TrySetResult(_err(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                        finally
                        {
                            try { _capi.Event.UnregisterRenderer(this, _stage); } catch { }
                        }
                    }

                    public void Dispose() { }
                }

                private Task<object> HandleRecordAsync(JObject body)
                {
                    if (_capiObj == null)
                    {
                        return Task.FromResult(ErrorPayload("record requires a client bridge (mode='client' or 'multiplayer' with side='client')."));
                    }

                    var framesDir = body.Value<string>("framesDir");
                    if (string.IsNullOrWhiteSpace(framesDir))
                    {
                        return Task.FromResult(ErrorPayload("Missing required 'framesDir'."));
                    }

                    double durationSeconds = Math.Clamp(body.Value<double?>("durationSeconds") ?? 10.0, 0.5, 60.0);
                    int fps = Math.Clamp(body.Value<int?>("fps") ?? 8, 1, 30);
                    int? width = body.Value<int?>("width") ?? 1280;
                    int? height = body.Value<int?>("height") ?? 720;
                    bool scaleScreenshot = body.Value<bool?>("scaleScreenshot") ?? true;
                    bool flip = body.Value<bool?>("flip") ?? true;
                    return RecordVideoOnClientAsync(_capiObj, framesDir, durationSeconds, fps, width, height, scaleScreenshot, flip);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private async Task<object> RecordVideoOnClientAsync(
                    object capiObj,
                    string framesDir,
                    double durationSeconds,
                    int fps,
                    int? width,
                    int? height,
                    bool scaleScreenshot,
                    bool flip)
                {
                    var capi = (ICoreClientAPI)capiObj;
                    Directory.CreateDirectory(framesDir);
                    var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var renderer = new MultiFrameCaptureRenderer(capi, framesDir, durationSeconds, fps, width, height, scaleScreenshot, flip, tcs, OkPayload, ErrorPayload);

                    capi.Event.EnqueueMainThreadTask(() =>
                    {
                        try
                        {
                            capi.Event.RegisterRenderer(renderer, EnumRenderStage.Done, "vsmodbridge-record");
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetResult(ErrorPayload(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                    }, "vsmodbridge-record-reg");

                    int timeoutMs = (int)Math.Ceiling(durationSeconds * 1000.0) + 15000;
                    var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                    if (completed != tcs.Task)
                    {
                        try
                        {
                            capi.Event.EnqueueMainThreadTask(() =>
                                capi.Event.UnregisterRenderer(renderer, EnumRenderStage.Done),
                                "vsmodbridge-record-cleanup");
                        }
                        catch { }
                        return ErrorPayload($"Video recording timed out after {timeoutMs}ms waiting for rendered frames.", "TimeoutException");
                    }

                    return await tcs.Task.ConfigureAwait(false);
                }

                private sealed class MultiFrameCaptureRenderer : IRenderer
                {
                    private readonly ICoreClientAPI _capi;
                    private readonly string _framesDir;
                    private readonly double _durationMs;
                    private readonly double _frameIntervalMs;
                    private readonly int _targetFps;
                    private readonly int _maxFrames;
                    private readonly int? _width;
                    private readonly int? _height;
                    private readonly bool _scaleScreenshot;
                    private readonly bool _flip;
                    private readonly TaskCompletionSource<object> _tcs;
                    private readonly System.Func<object, object> _ok;
                    private readonly System.Func<string, string, string, object> _err;
                    private readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();
                    private double _nextCaptureMs;
                    private int _frameCount;
                    private int _actualWidth;
                    private int _actualHeight;
                    private int _done;

                    public double RenderOrder => 1.0;
                    public int RenderRange => 0;

                    public MultiFrameCaptureRenderer(
                        ICoreClientAPI capi,
                        string framesDir,
                        double durationSeconds,
                        int fps,
                        int? width,
                        int? height,
                        bool scaleScreenshot,
                        bool flip,
                        TaskCompletionSource<object> tcs,
                        System.Func<object, object> ok,
                        System.Func<string, string, string, object> err)
                    {
                        _capi = capi;
                        _framesDir = framesDir;
                        _durationMs = durationSeconds * 1000.0;
                        _targetFps = fps;
                        _frameIntervalMs = 1000.0 / fps;
                        _maxFrames = Math.Max(1, (int)Math.Ceiling(durationSeconds * fps) + 2);
                        _width = width;
                        _height = height;
                        _scaleScreenshot = scaleScreenshot;
                        _flip = flip;
                        _tcs = tcs;
                        _ok = ok;
                        _err = err;
                    }

                    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
                    {
                        if (Volatile.Read(ref _done) != 0) return;
                        if (!_sw.IsRunning) _sw.Start();

                        double elapsedMs = _sw.Elapsed.TotalMilliseconds;
                        try
                        {
                            if (_frameCount < _maxFrames && elapsedMs >= _nextCaptureMs)
                            {
                                int w = Math.Clamp(_width ?? _capi.Render.FrameWidth, 64, 3840);
                                int h = Math.Clamp(_height ?? _capi.Render.FrameHeight, 64, 2160);
                                var bitmapObj = GrabScreenshotCrossVersion(_capi, w, h, _scaleScreenshot, _flip);
                                if (!(bitmapObj is BitmapRef bitmap))
                                {
                                    throw new InvalidOperationException("GrabScreenshot returned null or unexpected type.");
                                }

                                using (bitmap)
                                {
                                    _actualWidth = bitmap.Width;
                                    _actualHeight = bitmap.Height;
                                    _frameCount++;
                                    var framePath = Path.Combine(_framesDir, $"frame_{_frameCount:D5}.png");
                                    bitmap.Save(framePath);
                                }

                                _nextCaptureMs = Math.Max(_nextCaptureMs + _frameIntervalMs, _sw.Elapsed.TotalMilliseconds);
                            }

                            if (elapsedMs >= _durationMs || _frameCount >= _maxFrames)
                            {
                                if (Interlocked.Exchange(ref _done, 1) != 0) return;
                                try { _capi.Event.UnregisterRenderer(this, EnumRenderStage.Done); } catch { }

                                double actualDurationSeconds = Math.Max(0.001, _sw.Elapsed.TotalSeconds);
                                double actualFps = Math.Round(_frameCount / actualDurationSeconds, 2);
                                _tcs.TrySetResult(_ok(new
                                {
                                    framesDir = _framesDir,
                                    frameCount = _frameCount,
                                    width = _actualWidth,
                                    height = _actualHeight,
                                    targetFps = _targetFps,
                                    durationSeconds = Math.Round(_durationMs / 1000.0, 2),
                                    actualDurationSeconds = Math.Round(actualDurationSeconds, 2),
                                    actualFps
                                }));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (Interlocked.Exchange(ref _done, 1) != 0) return;
                            try { _capi.Event.UnregisterRenderer(this, EnumRenderStage.Done); } catch { }
                            _tcs.TrySetResult(_err(ex.Message, ex.GetType().Name, ex.StackTrace));
                        }
                    }

                    public void Dispose() { }
                }

                private Task<object> HandleAuditCloneParityAsync(JObject body)
                {
                    if (_capiObj == null)
                    {
                        return Task.FromResult(ErrorPayload("audit_clone_parity requires a client bridge (mode='client' or 'multiplayer')."));
                    }

                    var modDomainRaw = body.Value<string>("modDomain") ?? "";
                    var domains = modDomainRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(d => d.ToLowerInvariant())
                        .Distinct()
                        .ToList();
                    if (domains.Count == 0)
                    {
                        return Task.FromResult(ErrorPayload("Missing required 'modDomain'."));
                    }

                    var autoPattern = body.Value<string>("autoPattern");
                    if (string.IsNullOrWhiteSpace(autoPattern))
                    {
                        autoPattern = @"^(?<kind>seeds|prod|crop)-(?<tier>wild|superb)-(?<rest>.+)$";
                    }

                    var explicitPairs = body["cloneMap"] as JArray;
                    int timeoutMs = Math.Clamp(body.Value<int?>("timeoutMs") ?? 60000, 10000, 120000);

                    return InvokeOnMainThreadAsync(() => RunCloneParityAudit((ICoreClientAPI)_capiObj, domains, explicitPairs, autoPattern), timeoutMs);
                }

                private object RunCloneParityAudit(ICoreClientAPI capi, List<string> domains, JArray explicitPairs, string autoPattern)
                {
                    var issues = new List<object>();
                    void AddIssue(string severity, string category, string source, string clone, string field, string expected, string actual, string note)
                    {
                        issues.Add(new { severity, category, source, clone, field, expected, actual, note });
                    }

                    var world = capi.World;
                    var allCollectibles = new Dictionary<string, CollectibleObject>(StringComparer.OrdinalIgnoreCase);
                    if (world.Items != null)
                    {
                        foreach (var item in world.Items)
                        {
                            var code = item?.Code?.ToString();
                            if (!string.IsNullOrEmpty(code)) allCollectibles[code] = item;
                        }
                    }
                    if (world.Blocks != null)
                    {
                        foreach (var block in world.Blocks)
                        {
                            var code = block?.Code?.ToString();
                            if (!string.IsNullOrEmpty(code)) allCollectibles[code] = block;
                        }
                    }

                    var pairs = new List<(CollectibleObject Source, CollectibleObject Clone, double? ExpectedNutritionMul, HashSet<string> Ignored)>();
                    if (explicitPairs != null && explicitPairs.Count > 0)
                    {
                        foreach (var tok in explicitPairs.OfType<JObject>())
                        {
                            var sCode = tok.Value<string>("source") ?? "";
                            var cCode = tok.Value<string>("clone") ?? "";
                            if (!allCollectibles.TryGetValue(sCode, out var srcObj) || !allCollectibles.TryGetValue(cCode, out var clnObj))
                            {
                                AddIssue("ERROR", "properties", sCode, cCode, "code", "both loaded", $"{allCollectibles.ContainsKey(sCode)}/{allCollectibles.ContainsKey(cCode)}", "Clone-map pair could not be resolved in loaded world.");
                                continue;
                            }
                            var ignored = new HashSet<string>(
                                (tok["ignoredFields"]?.Values<string>() ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)),
                                StringComparer.OrdinalIgnoreCase);
                            pairs.Add((srcObj, clnObj, tok.Value<double?>("expectedNutritionMul"), ignored));
                        }
                    }
                    else
                    {
                        var rx = new Regex(autoPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
                        foreach (var kv in allCollectibles)
                        {
                            var loc = kv.Value.Code;
                            if (loc == null || !domains.Contains(loc.Domain.ToLowerInvariant())) continue;
                            var m = rx.Match(loc.Path);
                            if (!m.Success) continue;

                            var kind = m.Groups["kind"].Success ? m.Groups["kind"].Value : "";
                            var rest = m.Groups["rest"].Success ? m.Groups["rest"].Value : "";
                            CollectibleObject srcObj = FindAutoSource(allCollectibles, loc.Domain, kind, rest);
                            if (srcObj != null && srcObj != kv.Value)
                            {
                                pairs.Add((srcObj, kv.Value, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
                            }
                        }
                    }

                    // Pre-index recipes once for Category 4
                    var gridRecipes = world.GridRecipes?.ToList() ?? new List<GridRecipe>();
                    var regSys = _api.ModLoader.GetModSystem("Vintagestory.GameContent.RecipeRegistrySystem");
                    var barrelRecipes = ReadRecipeList(regSys, "BarrelRecipes");
                    var cookingRecipes = ReadRecipeList(regSys, "CookingRecipes");

                    var dummySlotSrc = new DummySlot();
                    var dummySlotCln = new DummySlot();
                    var woodBucketObj = allCollectibles.TryGetValue("game:woodbucket", out var wb) ? wb : null;
                    var pieBlockObj = allCollectibles.TryGetValue("game:pie-perfect", out var pb) ? pb : null;

                    foreach (var pair in pairs)
                    {
                        var src = pair.Source;
                        var cln = pair.Clone;
                        var sCode = src.Code.ToString();
                        var cCode = cln.Code.ToString();
                        var ignored = pair.Ignored;

                        // 1. Textures & Atlases
                        AuditCloneTextures(capi, src, cln, sCode, cCode, ignored, AddIssue);

                        // 2. Translation Strings
                        AuditCloneTranslations(capi, domains, src, cln, sCode, cCode, dummySlotSrc, dummySlotCln, woodBucketObj, pieBlockObj, cookingRecipes, ignored, AddIssue);

                        // 3. Property Parity & Unrewritten Target Codes
                        AuditCloneProperties(src, cln, sCode, cCode, pair.ExpectedNutritionMul, ignored, AddIssue);

                        // 4. Recipe & Handbook Parity
                        AuditCloneRecipes(src, cln, sCode, cCode, gridRecipes, barrelRecipes, cookingRecipes, ignored, AddIssue);

                        // 5. Hand / Transform Centering Parity
                        AuditCloneTransforms(capi, src, cln, sCode, cCode, ignored, AddIssue);
                    }

                    var modsLoaded = _api.ModLoader?.Mods?
                        .Select(m => $"{m.Info?.ModID}@{m.Info?.Version}")
                        .Where(s => !string.IsNullOrEmpty(s))
                        .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                        .ToList() ?? new List<string>();

                    return new
                    {
                        vsVersion = GameVersion.OverallVersion,
                        modsLoaded,
                        pairsAudited = pairs.Count,
                        issues
                    };
                }

                private static CollectibleObject FindAutoSource(Dictionary<string, CollectibleObject> all, string cloneDomain, string kind, string rest)
                {
                    var candidates = new List<string>();
                    int dunderIdx = rest.IndexOf("__", StringComparison.Ordinal);
                    if (dunderIdx > 0)
                    {
                        var srcDomain = rest.Substring(0, dunderIdx);
                        var srcRest = rest.Substring(dunderIdx + 2);
                        if (!string.IsNullOrEmpty(kind)) candidates.Add($"{srcDomain}:{kind}-{srcRest}");
                        candidates.Add($"{srcDomain}:{srcRest}");
                    }
                    if (!string.IsNullOrEmpty(kind))
                    {
                        candidates.Add($"game:{kind}-{rest}");
                        candidates.Add($"{cloneDomain}:{kind}-{rest}");
                    }
                    candidates.Add($"game:{rest}");
                    candidates.Add($"{cloneDomain}:{rest}");

                    foreach (var cand in candidates)
                    {
                        if (all.TryGetValue(cand, out var found)) return found;
                    }
                    return null;
                }

                private static void AuditCloneTextures(
                    ICoreClientAPI capi,
                    CollectibleObject src,
                    CollectibleObject cln,
                    string sCode,
                    string cCode,
                    HashSet<string> ignored,
                    Action<string, string, string, string, string, string, string, string> addIssue)
                {
                    void CheckTexLoc(string field, string texPath, string severityIfMissing, bool allowBlockAtlas = false)
                    {
                        if (ignored.Contains(field) || string.IsNullOrWhiteSpace(texPath)) return;
                        var loc = AssetLocation.Create(texPath, cln.Code.Domain);
                        var texLoc = loc.Clone();
                        if (!texLoc.Path.StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
                            texLoc.Path = "textures/" + texLoc.Path;
                        if (!texLoc.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                            texLoc.Path += ".png";
                        if (capi.Assets.Exists(texLoc)) return;
                        if (allowBlockAtlas)
                        {
                            try
                            {
                                var atlasPos = capi.BlockTextureAtlas[loc];
                                if (atlasPos != null && atlasPos != capi.BlockTextureAtlas.UnknownTexturePosition) return;
                            }
                            catch { }
                        }
                        addIssue(severityIfMissing, "textures", sCode, cCode, field, texLoc.ToString(), "missing asset", "Texture asset does not exist in AssetManager.");
                    }

                    // Atlas check for primary texture
                    if (!ignored.Contains("atlas"))
                    {
                        var atlas = cln is Block ? (ITextureAtlasAPI)capi.BlockTextureAtlas : capi.ItemTextureAtlas;
                        try
                        {
                            var pos = cln is Block blk ? capi.BlockTextureAtlas.GetPosition(blk, blk.Textures?.Keys?.FirstOrDefault() ?? "all")
                                    : capi.ItemTextureAtlas.GetPosition((Item)cln, ((Item)cln).Textures?.Keys?.FirstOrDefault() ?? "all");
                            if (pos == null || (atlas.Positions != null && atlas.Positions.Length > 0 && pos == atlas.Positions[0]))
                            {
                                addIssue("ERROR", "textures", sCode, cCode, "atlas", "valid atlas TextureAtlasPosition", pos == null ? "null" : "unknown(0)", "Clone resolved to missing or unknown atlas texture.");
                            }
                        }
                        catch { }
                    }

                    // Shape asset check
                    var shapeObj = cln is Block cb ? cb.Shape : (cln as Item)?.Shape;
                    if (!ignored.Contains("shape") && shapeObj?.Base != null)
                    {
                        var shapeLoc = shapeObj.Base.Clone();
                        if (!shapeLoc.Path.StartsWith("shapes/", StringComparison.OrdinalIgnoreCase))
                            shapeLoc.Path = "shapes/" + shapeLoc.Path;
                        if (!shapeLoc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            shapeLoc.Path += ".json";
                        if (!capi.Assets.Exists(shapeLoc))
                        {
                            addIssue("ERROR", "textures", sCode, cCode, "shape.base", shapeLoc.ToString(), "missing asset", "Shape JSON asset does not exist.");
                        }
                    }

                    // Nested attribute texture paths
                    if (cln.Attributes != null)
                    {
                        CheckTexLoc("waterTightContainerProps.texture.base", cln.Attributes["waterTightContainerProps"]?["texture"]?["base"]?.AsString(), "ERROR", allowBlockAtlas: true);
                        CheckTexLoc("inContainerTexture.base", cln.Attributes["inContainerTexture"]?["base"]?.AsString(), "WARN", allowBlockAtlas: true);
                        var pieTex = cln.Attributes["inPieProperties"]?["texture"]?.AsString();
                        if (!string.IsNullOrWhiteSpace(pieTex))
                        {
                            if (pieTex.Contains("{bakeLevel}"))
                            {
                                foreach (var lvl in new[] { "1", "2", "3", "4" })
                                    CheckTexLoc($"inPieProperties.texture[{lvl}]", pieTex.Replace("{bakeLevel}", lvl), "ERROR");
                            }
                            else
                            {
                                CheckTexLoc("inPieProperties.texture", pieTex, "ERROR");
                            }
                        }
                    }
                }

                private static void AuditCloneTranslations(
                    ICoreClientAPI capi,
                    List<string> domains,
                    CollectibleObject src,
                    CollectibleObject cln,
                    string sCode,
                    string cCode,
                    DummySlot srcSlot,
                    DummySlot clnSlot,
                    CollectibleObject woodBucketObj,
                    CollectibleObject pieBlockObj,
                    List<object> cookingRecipes,
                    HashSet<string> ignored,
                    Action<string, string, string, string, string, string, string, string> addIssue)
                {
                    bool HasRawKey(string text)
                    {
                        if (string.IsNullOrEmpty(text)) return false;
                        if (text.IndexOf("meal-ingredient-", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        if (text.IndexOf("incontainer-", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        foreach (var d in domains)
                        {
                            if (text.IndexOf(d + ":", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        }
                        return false;
                    }

                    clnSlot.Itemstack = new ItemStack(cln, 1);
                    if (!ignored.Contains("GetHeldItemName"))
                    {
                        var heldName = cln.GetHeldItemName(clnSlot.Itemstack) ?? "";
                        if (HasRawKey(heldName))
                            addIssue("ERROR", "translations", sCode, cCode, "GetHeldItemName", "localized string", heldName, "Raw/untranslated key visible in held item name.");
                    }

                    if (cln is Block cBlk && !ignored.Contains("GetPlacedBlockName"))
                    {
                        try
                        {
                            var placedName = cBlk.GetPlacedBlockName(capi.World, capi.World.Player?.Entity?.Pos?.AsBlockPos ?? new BlockPos(0, 0, 0)) ?? "";
                            if (HasRawKey(placedName))
                                addIssue("ERROR", "translations", sCode, cCode, "GetPlacedBlockName", "localized string", placedName, "Raw/untranslated key visible in placed block name.");
                        }
                        catch { }
                    }

                    if (!ignored.Contains("GetHeldItemInfo"))
                    {
                        try
                        {
                            var sb = new StringBuilder();
                            cln.GetHeldItemInfo(clnSlot, sb, capi.World, false);
                            var info = sb.ToString();
                            if (HasRawKey(info))
                                addIssue("ERROR", "translations", sCode, cCode, "GetHeldItemInfo", "localized info text", info.Length > 120 ? info.Substring(0, 120) : info, "Raw/untranslated key found in item tooltip/info.");
                        }
                        catch { }
                    }

                    // Liquid container GetContentInfo via reflection
                    if (woodBucketObj != null && cln.Attributes?["waterTightContainerProps"].Exists == true && !ignored.Contains("GetContentInfo"))
                    {
                        try
                        {
                            var getInfoMi = woodBucketObj.GetType().GetMethod("GetContentInfo", BindingFlags.Instance | BindingFlags.Public);
                            var setContentsMi = woodBucketObj.GetType().GetMethod("SetContents", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(ItemStack), typeof(ItemStack) }, null);
                            if (getInfoMi != null && setContentsMi != null)
                            {
                                var bucketStack = new ItemStack(woodBucketObj, 1);
                                setContentsMi.Invoke(woodBucketObj, new object[] { bucketStack, new ItemStack(cln, 100) });
                                var contentInfo = getInfoMi.Invoke(woodBucketObj, new object[] { bucketStack })?.ToString() ?? "";
                                if (HasRawKey(contentInfo))
                                    addIssue("ERROR", "translations", sCode, cCode, "BlockLiquidContainerBase.GetContentInfo", "localized content name", contentInfo, "Liquid container displays raw/untranslated key.");
                            }
                        }
                        catch { }
                    }

                    // Pie name check across bake levels
                    if (pieBlockObj != null && cln.Attributes?["inPieProperties"].Exists == true && !ignored.Contains("BlockPie.GetHeldItemName"))
                    {
                        foreach (var lvl in new[] { "raw", "partbaked", "perfect", "charred" })
                        {
                            var key = $"recipeingredient-item-{cln.Code.Path}-insturmentalcase";
                            try
                            {
                                var pieKey = Lang.GetIfExists($"{cln.Code.Domain}:pie-filling-{cln.Code.Path}") ?? Lang.GetMatchingIfExists($"{cln.Code.Domain}:meal-ingredient-*{cln.Code.Path}*");
                                if (pieKey != null && HasRawKey(pieKey))
                                    addIssue("ERROR", "translations", sCode, cCode, $"BlockPie[{lvl}]", "localized pie filling name", pieKey, "Raw key in pie filling translation.");
                            }
                            catch { }
                        }
                    }

                    // CookingRecipe.GetOutputName check
                    if (!ignored.Contains("CookingRecipe.GetOutputName"))
                    {
                        foreach (var cr in cookingRecipes)
                        {
                            try
                            {
                                var getOut = cr.GetType().GetMethod("GetOutputName", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(IWorldAccessor), typeof(ItemStack[]) }, null);
                                if (getOut != null && RecipeReferencesCode(cr, cCode))
                                {
                                    var outName = getOut.Invoke(cr, new object[] { capi.World, new[] { clnSlot.Itemstack } })?.ToString() ?? "";
                                    if (HasRawKey(outName))
                                        addIssue("ERROR", "translations", sCode, cCode, "CookingRecipe.GetOutputName", "localized meal name", outName, "CookingRecipe output name contains raw/untranslated key.");
                                }
                            }
                            catch { }
                        }
                    }
                }

                private static void AuditCloneProperties(
                    CollectibleObject src,
                    CollectibleObject cln,
                    string sCode,
                    string cCode,
                    double? expectedNutritionMul,
                    HashSet<string> ignored,
                    Action<string, string, string, string, string, string, string, string> addIssue)
                {
                    void Cmp(string field, string expected, string actual, string sev = "WARN", string note = "Clone property differs from source.")
                    {
                        if (ignored.Contains(field)) return;
                        if (!string.Equals(expected, actual, StringComparison.Ordinal))
                            addIssue(sev, "properties", sCode, cCode, field, expected, actual, note);
                    }

                    // Behaviors
                    var sBeh = string.Join(",", (src.CollectibleBehaviors ?? Array.Empty<CollectibleBehavior>()).Select(b => b.GetType().Name).OrderBy(n => n));
                    var cBeh = string.Join(",", (cln.CollectibleBehaviors ?? Array.Empty<CollectibleBehavior>()).Select(b => b.GetType().Name).OrderBy(n => n));
                    Cmp("CollectibleBehaviors", sBeh, cBeh, "WARN", "Behavior set/count differs from source.");
                    Cmp("StorageFlags", src.StorageFlags.ToString(), cln.StorageFlags.ToString());
                    Cmp("MatterState", src.MatterState.ToString(), cln.MatterState.ToString());
                    Cmp("MaxStackSize", src.MaxStackSize.ToString(), cln.MaxStackSize.ToString());
                    Cmp("MaterialDensity", src.MaterialDensity.ToString(), cln.MaterialDensity.ToString());
                    Cmp("HeldLeftTpIdleAnimation", src.HeldLeftTpIdleAnimation ?? "", cln.HeldLeftTpIdleAnimation ?? "");
                    Cmp("HeldRightTpIdleAnimation", src.HeldRightTpIdleAnimation ?? "", cln.HeldRightTpIdleAnimation ?? "");
                    Cmp("HeldTpUseAnimation", src.HeldTpUseAnimation ?? "", cln.HeldTpUseAnimation ?? "");
                    Cmp("HeldTpHitAnimation", src.HeldTpHitAnimation ?? "", cln.HeldTpHitAnimation ?? "");

                    var sTabs = string.Join(",", (src.CreativeInventoryTabs ?? Array.Empty<string>()).OrderBy(t => t));
                    var cTabs = string.Join(",", (cln.CreativeInventoryTabs ?? Array.Empty<string>()).OrderBy(t => t));
                    Cmp("CreativeInventoryTabs", sTabs, cTabs, "WARN", "Creative inventory tabs differ from source.");

                    // Attributes top-level key diff
                    if (!ignored.Contains("Attributes") && src.Attributes?.Token is JObject sAttr && cln.Attributes?.Token is JObject cAttr)
                    {
                        var missingKeys = sAttr.Properties().Select(p => p.Name).Except(cAttr.Properties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase).ToList();
                        if (missingKeys.Count > 0)
                            addIssue("WARN", "properties", sCode, cCode, "Attributes.keys", string.Join(",", missingKeys), "missing", "Top-level attribute keys present on source are missing on clone.");
                    }

                    // Nutrition scaling check
                    if (expectedNutritionMul.HasValue && !ignored.Contains("NutritionProps") && src.NutritionProps != null && cln.NutritionProps != null && src.NutritionProps.Satiety > 0)
                    {
                        double actualMul = Math.Round((double)cln.NutritionProps.Satiety / src.NutritionProps.Satiety, 3);
                        if (Math.Abs(actualMul - expectedNutritionMul.Value) > 0.05)
                            addIssue("WARN", "properties", sCode, cCode, "NutritionProps.SatietyRatio", expectedNutritionMul.Value.ToString("0.###"), actualMul.ToString("0.###"), "Nutrition multiplier deviates from expected scale.");
                    }

                    // CRITICAL: Unrewritten target codes still pointing to source
                    void CheckTargetCode(string field, string targetCode)
                    {
                        if (ignored.Contains(field) || string.IsNullOrWhiteSpace(targetCode)) return;
                        if (string.Equals(targetCode, sCode, StringComparison.OrdinalIgnoreCase))
                            addIssue("ERROR", "properties", sCode, cCode, field, $"rewritten clone target (not {sCode})", targetCode, "Unrewritten target code still points to source item/block!");
                    }

                    CheckTargetCode("waterTightContainerProps.whenSpilled.stack.code", cln.Attributes?["waterTightContainerProps"]?["whenSpilled"]?["stack"]?["code"]?.AsString());
                    CheckTargetCode("juiceableProperties.pressedStack.code", cln.Attributes?["juiceableProperties"]?["pressedStack"]?["code"]?.AsString());
                    CheckTargetCode("juiceableProperties.liquidStack.code", cln.Attributes?["juiceableProperties"]?["liquidStack"]?["code"]?.AsString());
                    CheckTargetCode("Squeezable.liquidItemCode", cln.Attributes?["squeezable"]?["liquidItemCode"]?.AsString());
                    CheckTargetCode("GrindingProps.GroundStack.Code", cln.GrindingProps?.GroundStack?.Code?.ToString());
                    CheckTargetCode("CombustibleProps.SmeltedStack.Code", cln.CombustibleProps?.SmeltedStack?.Code?.ToString());
                    if (cln.TransitionableProps != null)
                    {
                        for (int i = 0; i < cln.TransitionableProps.Length; i++)
                        {
                            var trCode = cln.TransitionableProps[i]?.TransitionedStack?.Code?.ToString();
                            CheckTargetCode($"TransitionableProps[{i}].TransitionedStack.Code", trCode);
                        }
                    }
                }

                private static void AuditCloneRecipes(
                    CollectibleObject src,
                    CollectibleObject cln,
                    string sCode,
                    string cCode,
                    List<GridRecipe> gridRecipes,
                    List<object> barrelRecipes,
                    List<object> cookingRecipes,
                    HashSet<string> ignored,
                    Action<string, string, string, string, string, string, string, string> addIssue)
                {
                    if (!ignored.Contains("GridRecipe"))
                    {
                        int sGrid = gridRecipes.Count(r => GridRecipeReferences(r, sCode));
                        int cGrid = gridRecipes.Count(r => GridRecipeReferences(r, cCode));
                        if (cGrid < sGrid)
                            addIssue("WARN", "recipes_handbook", sCode, cCode, "GridRecipe.count", sGrid.ToString(), cGrid.ToString(), "Clone participates in fewer GridRecipes than source.");
                    }

                    if (!ignored.Contains("BarrelRecipe"))
                    {
                        int sBarrel = barrelRecipes.Count(r => RecipeReferencesCode(r, sCode));
                        int cBarrel = barrelRecipes.Count(r => RecipeReferencesCode(r, cCode));
                        if (cBarrel < sBarrel)
                            addIssue("WARN", "recipes_handbook", sCode, cCode, "BarrelRecipe.count", sBarrel.ToString(), cBarrel.ToString(), "Clone participates in fewer BarrelRecipes than source.");
                    }

                    if (!ignored.Contains("CookingRecipe"))
                    {
                        int sCook = cookingRecipes.Count(r => RecipeReferencesCode(r, sCode));
                        int cCook = cookingRecipes.Count(r => RecipeReferencesCode(r, cCode));
                        if (cCook < sCook)
                            addIssue("WARN", "recipes_handbook", sCode, cCode, "CookingRecipe.count", sCook.ToString(), cCook.ToString(), "Clone participates in fewer CookingRecipes than source.");
                    }
                }

                private static void AuditCloneTransforms(
                    ICoreClientAPI capi,
                    CollectibleObject src,
                    CollectibleObject cln,
                    string sCode,
                    string cCode,
                    HashSet<string> ignored,
                    Action<string, string, string, string, string, string, string, string> addIssue)
                {
                    var sCenter = ComputeShapeCenter(capi, src) ?? new Vec3f(0.5f, 0.5f, 0.5f);
                    var cCenter = ComputeShapeCenter(capi, cln) ?? new Vec3f(0.5f, 0.5f, 0.5f);

                    var tfChecks = new (string Name, ModelTransform Src, ModelTransform Cln, bool IsHeld)[]
                    {
                        ("FpHandTransform", src.FpHandTransform, cln.FpHandTransform, true),
                        ("TpHandTransform", src.TpHandTransform, cln.TpHandTransform, true),
                        ("TpOffHandTransform", src.TpOffHandTransform, cln.TpOffHandTransform, true),
                        ("GuiTransform", src.GuiTransform, cln.GuiTransform, false),
                        ("GroundTransform", src.GroundTransform, cln.GroundTransform, false)
                    };

                    foreach (var tf in tfChecks)
                    {
                        if (ignored.Contains(tf.Name) || tf.Src == null || tf.Cln == null) continue;
                        var sMat = tf.IsHeld ? ComputeHeldItemMatrix(tf.Src) : tf.Src.AsMatrix;
                        var cMat = tf.IsHeld ? ComputeHeldItemMatrix(tf.Cln) : tf.Cln.AsMatrix;
                        var sWorld = Mat4f.MulWithVec4(sMat, new[] { sCenter.X, sCenter.Y, sCenter.Z, 1f });
                        var cWorld = Mat4f.MulWithVec4(cMat, new[] { cCenter.X, cCenter.Y, cCenter.Z, 1f });
                        double dx = cWorld[0] - sWorld[0];
                        double dy = cWorld[1] - sWorld[1];
                        double dz = cWorld[2] - sWorld[2];
                        double drift = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (drift > 0.01)
                        {
                            addIssue("WARN", "transforms", sCode, cCode, tf.Name,
                                $"({sWorld[0]:0.000},{sWorld[1]:0.000},{sWorld[2]:0.000})",
                                $"({cWorld[0]:0.000},{cWorld[1]:0.000},{cWorld[2]:0.000})",
                                $"World-center drift {drift:0.000} exceeds 0.01.");
                        }
                    }
                }

                // Match EntityShapeRenderer.LoadHeldItemModelMatrix order: O * S * (a + T) * RotateByXYZ(aRot + r) * -O
                private static float[] ComputeHeldItemMatrix(ModelTransform transform)
                {
                    var tf = transform.EnsureDefaultValues();
                    var o = tf.Origin;
                    var s = tf.ScaleXYZ;
                    var t = tf.Translation;
                    var r = tf.Rotation;
                    const float deg2Rad = (float)(Math.PI / 180.0);
                    var mat = new Matrixf();
                    mat.Translate(o.X, o.Y, o.Z)
                        .Scale(s.X, s.Y, s.Z)
                        .Translate(t.X, t.Y, t.Z)
                        .Rotate(r.X * deg2Rad, (-180f + r.Y) * deg2Rad, r.Z * deg2Rad)
                        .Translate(-o.X, -o.Y, -o.Z);
                    return mat.Values;
                }

                private static Vec3f ComputeShapeCenter(ICoreClientAPI capi, CollectibleObject obj)
                {
                    var shapeBase = (obj is Block b ? b.Shape : (obj as Item)?.Shape)?.Base;
                    if (shapeBase == null) return null;
                    try
                    {
                        var shapeLoc = shapeBase.Clone();
                        if (!shapeLoc.Path.StartsWith("shapes/", StringComparison.OrdinalIgnoreCase))
                            shapeLoc.Path = "shapes/" + shapeLoc.Path;
                        if (!shapeLoc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            shapeLoc.Path += ".json";
                        var shape = Shape.TryGet(capi, shapeLoc);
                        if (shape?.Elements == null || shape.Elements.Length == 0) return null;

                        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
                        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
                        foreach (var el in shape.Elements)
                        {
                            if (el?.From == null || el.To == null || el.From.Length < 3 || el.To.Length < 3) continue;
                            minX = Math.Min(minX, Math.Min(el.From[0], el.To[0]));
                            minY = Math.Min(minY, Math.Min(el.From[1], el.To[1]));
                            minZ = Math.Min(minZ, Math.Min(el.From[2], el.To[2]));
                            maxX = Math.Max(maxX, Math.Max(el.From[0], el.To[0]));
                            maxY = Math.Max(maxY, Math.Max(el.From[1], el.To[1]));
                            maxZ = Math.Max(maxZ, Math.Max(el.From[2], el.To[2]));
                        }
                        if (minX > maxX) return null;
                        return new Vec3f((float)((minX + maxX) / 32.0), (float)((minY + maxY) / 32.0), (float)((minZ + maxZ) / 32.0));
                    }
                    catch { return null; }
                }

                private static List<object> ReadRecipeList(object regSys, string name)
                {
                    var result = new List<object>();
                    if (regSys == null) return result;
                    var t = regSys.GetType();
                    var val = (t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(regSys)
                            ?? t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(regSys));
                    if (val is System.Collections.IEnumerable en)
                    {
                        foreach (var item in en)
                            if (item != null) result.Add(item);
                    }
                    return result;
                }

                private static bool GridRecipeReferences(GridRecipe r, string code)
                {
                    if (r == null) return false;
                    if (string.Equals(r.Output?.Code?.ToString(), code, StringComparison.OrdinalIgnoreCase)) return true;
                    if (r.Ingredients != null)
                    {
                        foreach (var ing in r.Ingredients.Values)
                            if (string.Equals(ing?.Code?.ToString(), code, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                }

                private static bool RecipeReferencesCode(object recipe, string code)
                {
                    if (recipe == null) return false;
                    var t = recipe.GetType();
                    var outObj = t.GetField("Output")?.GetValue(recipe) ?? t.GetProperty("Output")?.GetValue(recipe);
                    var outCode = outObj?.GetType().GetField("Code")?.GetValue(outObj)?.ToString()
                               ?? outObj?.GetType().GetProperty("Code")?.GetValue(outObj)?.ToString();
                    if (string.Equals(outCode, code, StringComparison.OrdinalIgnoreCase)) return true;

                    var ingsObj = t.GetField("Ingredients")?.GetValue(recipe) ?? t.GetProperty("Ingredients")?.GetValue(recipe);
                    if (ingsObj is System.Collections.IEnumerable en)
                    {
                        foreach (var ing in en)
                        {
                            if (ing == null) continue;
                            var it = ing.GetType();
                            var iCode = (it.GetField("Code")?.GetValue(ing) ?? it.GetProperty("Code")?.GetValue(ing))?.ToString();
                            if (string.Equals(iCode, code, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                    }
                    return false;
                }

                private static object GrabScreenshotCrossVersion(ICoreClientAPI capi, int w, int h, bool scaleScreenshot, bool flip)
                {
                    var argTypes = new[] { typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool) };
                    var args = new object[] { w, h, scaleScreenshot, flip, false };

                    // Path A: 1.22.x / 1.23.0+ IRenderAPI.GrabScreenshot
                    var renderMi = capi.Render.GetType().GetMethod("GrabScreenshot", BindingFlags.Instance | BindingFlags.Public, null, argTypes, null);
                    if (renderMi != null)
                    {
                        return renderMi.Invoke(capi.Render, args);
                    }

                    // Path B: 1.21.x ScreenManager.Platform.GrabScreenshot fallback
                    var platform = ResolveScreenManagerPlatform(capi);
                    var platMi = platform.GetType().GetMethod("GrabScreenshot", BindingFlags.Instance | BindingFlags.Public, null, argTypes, null)
                                 ?? throw new MissingMethodException("Platform.GrabScreenshot(int,int,bool,bool,bool) not found.");
                    return platMi.Invoke(platform, args);
                }

                private ItemStack CreateItemStack(string itemCode, string blockCode, int stackSize, string attributesJson)
                {
                    int size = Math.Max(1, stackSize);
                    CollectibleObject obj = null;
                    if (!string.IsNullOrWhiteSpace(itemCode))
                    {
                        obj = _api.World.GetItem(new AssetLocation(itemCode))
                              ?? (CollectibleObject)_api.World.GetBlock(new AssetLocation(itemCode));
                    }
                    else if (!string.IsNullOrWhiteSpace(blockCode))
                    {
                        obj = _api.World.GetBlock(new AssetLocation(blockCode));
                    }

                    if (obj == null)
                    {
                        var requested = itemCode ?? blockCode ?? "";
                        var hints = FindSimilarCodes(requested, 5);
                        var suffix = hints.Count > 0 ? $" Did you mean: {string.Join(", ", hints)}?" : "";
                        throw new InvalidOperationException($"Could not resolve item/block '{requested}'.{suffix}");
                    }

                    var stack = new ItemStack(obj, size);
                    if (!string.IsNullOrWhiteSpace(attributesJson))
                    {
                        try
                        {
                            var jObj = JObject.Parse(attributesJson);
                            var tree = new TreeAttribute();
                            ApplyJsonToTree(tree, jObj);
                            stack.Attributes = tree;
                        }
                        catch (JsonException)
                        {
                            var attr = JsonObject.FromJson(attributesJson).ToAttribute();
                            if (attr is ITreeAttribute tree)
                            {
                                stack.Attributes = tree;
                            }
                        }
                    }
                    return stack;
                }

                private static object DescribeSlot(ItemSlot slot) =>
                    slot?.Itemstack == null ? null : DescribeStack(slot.Itemstack);

                private static object DescribeStack(ItemStack stack) => stack == null
                    ? null
                    : new
                    {
                        code = stack.Collectible?.Code?.ToString(),
                        stackSize = stack.StackSize,
                        attributes = stack.Attributes?.ToJsonToken()
                    };
            }
        }
        """;

    private static string EscapeXml(string value) =>
        SecurityElement.Escape(value) ?? "";
}
