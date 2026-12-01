using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace MyAgent.Mcp;

/// <summary>Message-oriented transport under the JSON-RPC client. Messages are complete
/// JSON-RPC payloads (one per line on stdio, one per HTTP response / SSE event).</summary>
internal interface IMcpTransport : IAsyncDisposable
{
    void Start(Action<string> onMessage, Action<Exception?> onClosed);
    Task SendAsync(string message, CancellationToken cancellationToken);
    Task CloseAsync(TimeSpan budget);

    /// <summary>HTTP only: open the optional GET SSE notification stream after initialize.</summary>
    void BeginServerStream() { }

    /// <summary>HTTP only: attach the negotiated protocol version header to later requests.</summary>
    void SetProtocolVersion(string version) { }
}

/// <summary>stdio transport: child process, newline-delimited JSON on stdin/stdout.
/// The child environment is scrubbed of secret-looking variables (KEY|PASSWORD|SECRET|TOKEN,
/// case-insensitive) and all MYAGENT_* names before the configured env is merged on top —
/// the host API key must never leak into a third-party server process.</summary>
internal sealed partial class StdioTransport(McpServerConfig config) : IMcpTransport
{
    private static readonly Regex SecretName = SecretNameRegex();
    [GeneratedRegex("KEY|PASSWORD|SECRET|TOKEN", RegexOptions.IgnoreCase)]
    private static partial Regex SecretNameRegex();

    private Process? _process;
    private Action<string>? _onMessage;
    private Action<Exception?>? _onClosed;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly StringBuilder _stderrTail = new();
    private int _closed;

    public string StderrTail
    {
        get { lock (_stderrTail) return _stderrTail.ToString(); }
    }

    public void Start(Action<string> onMessage, Action<Exception?> onClosed)
    {
        _onMessage = onMessage;
        _onClosed = onClosed;

        var (fileName, argumentList, arguments) = ResolveCommand(config.Command, config.Args);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in argumentList) psi.ArgumentList.Add(arg);
        if (!string.IsNullOrEmpty(config.Cwd)) psi.WorkingDirectory = config.Cwd;

        // Scrub secrets from the inherited environment, then merge explicit overrides.
        var remove = psi.Environment.Keys
            .Where(k => SecretName.IsMatch(k) || k.StartsWith("MYAGENT_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in remove) psi.Environment.Remove(key);
        foreach (var (key, value) in config.Env) psi.Environment[key] = value;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.Exited += (_, _) => SignalClosed(null);
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new McpException(McpErrorCodes.LocalFailure, $"无法启动 MCP 服务器进程 '{config.Command}'：{ex.Message}", ex);
        }
        _process = process;
        _ = PumpStdoutAsync(process);
        _ = PumpStderrAsync(process);
    }

    private async Task PumpStdoutAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length > 0) _onMessage?.Invoke(line);
            }
            SignalClosed(null);
        }
        catch (Exception ex)
        {
            SignalClosed(ex);
        }
    }

    private async Task PumpStderrAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                lock (_stderrTail)
                {
                    _stderrTail.AppendLine(line);
                    // Bounded tail (~8 KB): keep only the most recent diagnostics.
                    if (_stderrTail.Length > 16_384)
                        _stderrTail.Remove(0, _stderrTail.Length - 8_192);
                }
            }
        }
        catch { /* stderr pump is best-effort */ }
    }

    private void SignalClosed(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            _onClosed?.Invoke(error);
    }

    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        var process = _process;
        if (process is null || Volatile.Read(ref _closed) != 0 || process.HasExited)
            throw new McpException(McpErrorCodes.ConnectionClosed, "MCP 服务器进程已退出。");
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await process.StandardInput.WriteLineAsync(message.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            throw new McpException(McpErrorCodes.ConnectionClosed, "写入 MCP 服务器 stdin 失败（进程可能已退出）。", ex);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task CloseAsync(TimeSpan budget)
    {
        var process = _process;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                // Closing stdin is the polite EOF shutdown signal for stdio servers.
                try { process.StandardInput.Close(); } catch { }
                using var cts = new CancellationTokenSource(budget);
                try { await process.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { }
            }
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { /* the process may have exited between checks */ }
        SignalClosed(null);
    }

    public ValueTask DisposeAsync()
    {
        _process?.Dispose();
        _writeGate.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Windows .cmd/.bat shims (npx, npm-installed CLIs) cannot be spawned directly
    /// with CreateProcess — route them through cmd.exe /d /s /c with a quoted command line.</summary>
    private static (string FileName, List<string> ArgumentList, string Arguments) ResolveCommand(
        string command, IReadOnlyList<string> args)
    {
        var ext = Path.GetExtension(command);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var line = $"{Quote(command)} {string.Join(" ", args.Select(Quote))}".TrimEnd();
            return ("cmd.exe", [], $"/d /s /c \"{line}\"");
        }
        return (command, args.ToList(), "");
    }

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(char.IsWhiteSpace) && !arg.Contains('"')) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }
}

/// <summary>Streamable HTTP transport: each client message is a POST; the response is either
/// application/json (one message) or text/event-stream (SSE events, pumped in the background).
/// Mcp-Session-Id is captured and echoed; an optional GET SSE stream carries server notifications.</summary>
internal sealed class HttpTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _disposeCts = new();
    private Action<string>? _onMessage;
    private Action<Exception?>? _onClosed;
    private string? _sessionId;
    private string? _protocolVersion;
    private int _closed;
    private int _streamStarted;

    public HttpTransport(McpServerConfig config)
    {
        _config = config;
        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // SSE streams stay open; the per-call timeout must not kill them.
        })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Start(Action<string> onMessage, Action<Exception?> onClosed)
    {
        _onMessage = onMessage;
        _onClosed = onClosed;
    }

    public void SetProtocolVersion(string version) => _protocolVersion = version;

    public void BeginServerStream()
    {
        if (Interlocked.Exchange(ref _streamStarted, 1) != 0) return;
        _ = RunServerStreamAsync(_disposeCts.Token);
    }

    private HttpRequestMessage NewRequest(HttpMethod method)
    {
        var request = new HttpRequestMessage(method, _config.Url);
        foreach (var (key, value) in _config.Headers)
            request.Headers.TryAddWithoutValidation(key, value);
        if (_sessionId is { } session)
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        if (_protocolVersion is { } version)
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);
        return request;
    }

    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new McpException(McpErrorCodes.ConnectionClosed, "MCP HTTP 连接已关闭。");
        using var request = NewRequest(HttpMethod.Post);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(message, Encoding.UTF8, "application/json");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException(McpErrorCodes.ConnectionClosed, "MCP HTTP 连接已关闭。");
        }
        catch (HttpRequestException ex)
        {
            throw new McpException(McpErrorCodes.ServerUnavailable, $"无法连接 MCP 服务器 '{_config.Name}'：{ex.Message}", ex);
        }

        // NOTE: no `using` here — on the SSE path ownership transfers to the background pump,
        // which disposes the response when the stream ends. Every other path disposes explicitly.
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            _sessionId = ids.FirstOrDefault();

        if ((int)response.StatusCode == 404 && _sessionId is not null)
        {
            response.Dispose();
            // Session expired server-side: the whole connection must be re-established.
            SignalClosed(new McpException(McpErrorCodes.ConnectionClosed, "MCP 会话已过期（404）。"));
            throw new McpException(McpErrorCodes.ConnectionClosed, "MCP 会话已过期（404）。");
        }
        if (!response.IsSuccessStatusCode)
        {
            var body = await SafeReadBodyAsync(response, linked.Token);
            response.Dispose();
            throw new McpException(McpErrorCodes.RequestFailed,
                $"MCP 服务器返回 HTTP {(int)response.StatusCode}：{Truncate(body, 500)}");
        }
        if ((int)response.StatusCode == 202)
        {
            response.Dispose(); // notification accepted
            return;
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            // Pump in the background: the JSON-RPC response arrives via onMessage and the
            // stream may legitimately stay open afterwards. B2 fix: bind the pump to the
            // CONNECTION lifetime, not this call's token — cancelling one tool call must
            // not kill the shared SSE stream (the pending request fails via its own timeout).
            _ = PumpSseAsync(response, _disposeCts.Token);
            return;
        }
        try
        {
            var json = await response.Content.ReadAsStringAsync(linked.Token);
            if (json.Length > 0) _onMessage?.Invoke(json);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task PumpSseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // The response object ownership transfers here (SendAsync's using has already run
        // for the header-only path); dispose when the stream ends.
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var data = new StringBuilder();
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.Length == 0)
                {
                    if (data.Length > 0)
                    {
                        _onMessage?.Invoke(data.ToString());
                        data.Clear();
                    }
                    continue;
                }
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                }
                // event:/id:/retry: fields are irrelevant to message delivery.
            }
            if (data.Length > 0) _onMessage?.Invoke(data.ToString());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SignalClosed(ex);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task RunServerStreamAsync(CancellationToken cancellationToken)
    {
        // Optional GET notification stream. Servers that do not support it answer 405/501 —
        // skip silently. A stream that ends is retried a few times, then given up on.
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                using var request = NewRequest(HttpMethod.Get);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if ((int)response.StatusCode is 405 or 501 or 400) return;
                if (!response.IsSuccessStatusCode) return;
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
                    _sessionId = ids.FirstOrDefault();
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                if (!mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)) return;

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var data = new StringBuilder();
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    if (line.Length == 0)
                    {
                        if (data.Length > 0) { _onMessage?.Invoke(data.ToString()); data.Clear(); }
                        continue;
                    }
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length > 0) data.Append('\n');
                        data.Append(line.AsSpan(5).TrimStart());
                    }
                }
                // Stream ended normally: retry after a short pause unless disposed.
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (OperationCanceledException) { return; }
            catch { return; }
        }
    }

    private void SignalClosed(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            _onClosed?.Invoke(error);
    }

    public async Task CloseAsync(TimeSpan budget)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (_sessionId is not null)
        {
            // Best-effort session termination per the Streamable HTTP spec.
            try
            {
                using var request = NewRequest(HttpMethod.Delete);
                using var cts = new CancellationTokenSource(budget);
                await _http.SendAsync(request, cts.Token);
            }
            catch { }
        }
        _disposeCts.Cancel();
        _onClosed?.Invoke(null);
    }

    public ValueTask DisposeAsync()
    {
        _disposeCts.Cancel();
        _http.Dispose();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct); }
        catch { return ""; }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
