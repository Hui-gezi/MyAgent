using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>Hand-rolled JSON-RPC 2.0 client over an IMcpTransport (same zero-dependency
/// style as the Llm providers). Requests correlate by id; notifications dispatch to a
/// handler; transport death fails every pending request with CONNECTION_CLOSED.</summary>
internal sealed class JsonRpcClient(IMcpTransport transport) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _nextId;
    private Action<string, JsonElement>? _onNotification;
    private int _dead;

    public bool IsAlive => Volatile.Read(ref _dead) == 0;

    /// <summary>Set once per connection generation. Called on transport death with the cause.</summary>
    public event Action<Exception?>? Closed;

    public void Start(Action<string, JsonElement> onNotification)
    {
        _onNotification = onNotification;
        transport.Start(Dispatch, Fail);
    }

    private void Dispatch(string raw)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch (JsonException) { return; } // malformed line: ignore (stdio servers may log noise)
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number
                && idElement.TryGetInt64(out var id) && _pending.TryRemove(id, out var tcs))
            {
                if (root.TryGetProperty("error", out var error))
                {
                    var code = error.TryGetProperty("code", out var c) ? c.ToString() : "?";
                    var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "unknown error";
                    tcs.TrySetException(new McpException(McpErrorCodes.RequestFailed,
                        $"MCP 服务器返回错误 (code {code})：{message}"));
                }
                else if (root.TryGetProperty("result", out var result))
                {
                    tcs.TrySetResult(result.Clone());
                }
                else
                {
                    tcs.TrySetException(new McpException(McpErrorCodes.InvalidResult, "JSON-RPC 响应缺少 result/error。"));
                }
                return;
            }

            if (root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String)
            {
                var method = methodElement.GetString()!;
                var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                if (!root.TryGetProperty("id", out _))
                {
                    _onNotification?.Invoke(method, parameters);
                }
                else
                {
                    // Server-to-client requests (ping etc.): answer minimally so servers
                    // that probe liveness do not stall. Unsupported methods get -32601.
                    _ = RespondToServerRequestAsync(idElement, method);
                }
            }
        }
    }

    private async Task RespondToServerRequestAsync(JsonElement id, string method)
    {
        // R1 fix: build with Utf8JsonWriter — string interpolation of a server-controlled
        // method name could produce invalid JSON (quotes/backslashes) on the wire.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            if (method == "ping")
            {
                writer.WriteStartObject("result");
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject("error");
                writer.WriteNumber("code", -32601);
                writer.WriteString("message", $"Method not supported: {method}");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        var raw = Encoding.UTF8.GetString(buffer.ToArray());
        try { await transport.SendAsync(raw, CancellationToken.None); }
        catch { /* connection is dying anyway */ }
    }

    private void Fail(Exception? error)
    {
        if (Interlocked.Exchange(ref _dead, 1) != 0) return;
        var closed = new McpException(McpErrorCodes.ConnectionClosed,
            "MCP 连接已断开（请求结果未知）。", error);
        foreach (var (_, tcs) in _pending)
            tcs.TrySetException(closed);
        _pending.Clear();
        Closed?.Invoke(error);
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!IsAlive)
            throw new McpException(McpErrorCodes.ServerUnavailable, "MCP 服务器当前未连接（请求未发送）。");

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = parameters,
        }, Session.JsonOptions);

        try
        {
            await transport.SendAsync(payload, cancellationToken);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            if (cancellationToken.IsCancellationRequested)
            {
                // Tell the server to stop working on the cancelled request (best effort).
                _ = NotifyAsync("notifications/cancelled", new { requestId = id, reason = "client cancelled" });
                throw;
            }
            throw new McpException(McpErrorCodes.Timeout,
                $"MCP 请求 '{method}' 超时（{timeout.TotalSeconds:0}s，请求已发送、结果未知）。");
        }
    }

    public async Task NotifyAsync(string method, object? parameters)
    {
        if (!IsAlive) return;
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }, Session.JsonOptions);
        try { await transport.SendAsync(payload, CancellationToken.None); }
        catch { /* notifications are best-effort */ }
    }

    public async ValueTask DisposeAsync()
    {
        Fail(null);
        await transport.CloseAsync(TimeSpan.FromSeconds(5));
        await transport.DisposeAsync();
    }
}
