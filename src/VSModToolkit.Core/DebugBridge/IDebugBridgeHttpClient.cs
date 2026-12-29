using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.DebugBridge;

public interface IDebugBridgeHttpClient
{
    Task<DebugBridgeResponse> SendAsync(
        int port,
        string token,
        string method,
        string path,
        JObject? body,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class LoopbackDebugBridgeHttpClient : IDebugBridgeHttpClient
{
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly HttpClient _client;

    public LoopbackDebugBridgeHttpClient() : this(SharedClient) { }

    internal LoopbackDebugBridgeHttpClient(HttpClient client) => _client = client;

    public async Task<DebugBridgeResponse> SendAsync(
        int port,
        string token,
        string method,
        string path,
        JObject? body,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var normalizedPath = path.StartsWith('/') ? path : "/" + path;
        var uri = new Uri($"http://127.0.0.1:{port}{normalizedPath}");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = new StringContent(
                body.ToString(Formatting.None),
                Encoding.UTF8,
                "application/json");
        }

        try
        {
            using var response = await _client.SendAsync(request, cts.Token).ConfigureAwait(false);
            var raw = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseResponse(raw, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DebugBridgeResponse(false, null, null, $"Bridge request timed out after {timeout.TotalSeconds:0.#}s.", "TimeoutException", null);
        }
        catch (Exception ex)
        {
            return new DebugBridgeResponse(false, null, null, ex.Message, ex.GetType().Name, null);
        }
    }

    internal static DebugBridgeResponse ParseResponse(string raw, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new DebugBridgeResponse(
                statusCode is >= 200 and < 300,
                null,
                null,
                statusCode is >= 200 and < 300 ? null : $"HTTP {statusCode} with empty body.",
                null,
                null);
        }

        try
        {
            var obj = JObject.Parse(raw);
            return new DebugBridgeResponse(
                obj.Value<bool?>("ok") ?? (statusCode is >= 200 and < 300),
                obj.Value<string>("side"),
                obj["data"],
                obj.Value<string>("error"),
                obj.Value<string>("exceptionType"),
                obj.Value<string>("stackTrace"));
        }
        catch (JsonException)
        {
            return new DebugBridgeResponse(
                false,
                null,
                null,
                $"HTTP {statusCode}: non-JSON bridge response: {raw[..Math.Min(raw.Length, 200)]}",
                "JsonException",
                null);
        }
    }
}
