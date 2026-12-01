using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>One advertised MCP tool (the raw protocol identity). The public model-facing
/// name is a pure function of (serverName, rawName) — see McpNaming.</summary>
public sealed record McpToolInfo(string RawName, string Description, JsonElement InputSchema);

/// <summary>Result of a one-shot probe: connect → handshake → list tools → close,
/// without registering anything (mirrors the harness probeServer).</summary>
public sealed record McpProbeResult(bool Ok, string ServerTitle, string ProtocolVersion,
    IReadOnlyList<string> ToolNames, string? Error, bool Truncated = false);

public sealed record McpToolList(IReadOnlyList<McpToolInfo> Tools, bool Truncated);

/// <summary>Supervisor for one configured server. Owns connection generations, the
/// reconnect policy (500ms doubling to 30s, 10 consecutive failures, budget reset after
/// 30s of stability) and atomic tool-generation swaps: a failed sync keeps the previous
/// generation; a rejected sync never leaves a partial tool set.</summary>
public sealed class McpConnection : IAsyncDisposable
{
    public const string PreferredProtocolVersion = "2025-03-26";
    private static readonly string[] FallbackVersions = ["2024-11-05"];
    private const int MaxInstructionsBytes = 32_768;
    private const int MaxAttempts = 10;
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StabilityWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private JsonRpcClient? _client;
    private IMcpTransport? _transport;
    private long _generation;
    private int _attempts;
    private bool _exhausted;
    private bool _disposed;
    private string _status = "connecting";
    private string? _error;
    private IReadOnlyList<McpToolInfo> _tools = [];
    private string _instructions = "";
    private bool _supportsResources;
    private string _serverTitle = "";
    private string _protocolVersion = PreferredProtocolVersion;
    private DateTimeOffset _connectedAt;
    private long _connectedGeneration;

    public McpServerConfig Config { get; }

    /// <summary>Raised (outside locks) whenever status, tools or instructions change.</summary>
    public event Action? Changed;

    public McpConnection(McpServerConfig config)
    {
        Config = config;
    }

    // ---- observable state (snapshot reads) ----
    public string Status { get { lock (_gate) return _status; } }
    public string? Error { get { lock (_gate) return _error; } }
    public IReadOnlyList<McpToolInfo> Tools { get { lock (_gate) return _tools; } }
    public string Instructions { get { lock (_gate) return _instructions; } }
    public bool SupportsResources { get { lock (_gate) return _supportsResources; } }
    public string ServerTitle { get { lock (_gate) return _serverTitle; } }
    public string ProtocolVersion { get { lock (_gate) return _protocolVersion; } }
    public bool Exhausted { get { lock (_gate) return _exhausted; } }

    public string StderrTail => (_transport as StdioTransport)?.StderrTail ?? "";

    /// <summary>Starts the supervisor; returns immediately (connection proceeds in background).</summary>
    public void Start() => KickSupervisor();

    // B1 fix: exactly one supervisor loop at a time. Without this gate, a fast-crashing
    // server could stack loops (each death event spawned another while one was mid-handshake),
    // leaking orphan child processes. The flag is released on exit and the state re-checked,
    // so a kick that races the exit is never lost.
    private int _supervisorRunning;

    private void KickSupervisor()
    {
        if (Interlocked.CompareExchange(ref _supervisorRunning, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await SuperviseAsync(_disposeCts.Token);
            }
            finally
            {
                Interlocked.Exchange(ref _supervisorRunning, 0);
                // Re-check after releasing the flag: state may have changed between the
                // loop's exit decision and this point (e.g. a death event just arrived).
                // (No `return` here: leaving a finally block is illegal — CS0157.)
                bool reKick;
                lock (_gate)
                {
                    reKick = !(_disposed || _exhausted || _client is { IsAlive: true });
                }
                if (reKick) KickSupervisor();
            }
        });
    }

    /// <summary>Manual restart from the UI: resets the attempt budget and reconnects now.</summary>
    public void Restart()
    {
        JsonRpcClient? client;
        lock (_gate)
        {
            if (_disposed) return;
            _attempts = 0;
            _exhausted = false;
            client = _client;
        }
        // Wake the supervisor by tearing down the current generation (if any);
        // its Closed event kicks the (single) supervisor loop.
        if (client is not null)
            _ = client.DisposeAsync().AsTask();
        else
            KickSupervisor();
        Publish();
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        // One supervisor loop per connection object; re-entrant calls (Restart with no live
        // client) are serialized by the sync lock so two loops never race a generation swap.
        while (!ct.IsCancellationRequested)
        {
            bool exhausted;
            lock (_gate)
            {
                if (_disposed) return;
                exhausted = _exhausted;
                if (_client is { IsAlive: true }) return; // a live generation exists
            }
            if (exhausted) return; // budget spent: wait for Restart()

            await _syncLock.WaitAsync(ct);
            try
            {
                lock (_gate)
                {
                    if (_disposed || _exhausted || _client is { IsAlive: true }) continue;
                }
                await ConnectOnceAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            finally
            {
                _syncLock.Release();
            }

            int attempts;
            lock (_gate) { attempts = _attempts; }
            if (attempts >= MaxAttempts)
            {
                lock (_gate)
                {
                    _exhausted = true;
                    _tools = [];
                    _instructions = "";
                    _status = "failed";
                }
                Publish();
                return;
            }
            var delay = TimeSpan.FromMilliseconds(
                Math.Min(MaxDelay.TotalMilliseconds, InitialDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempts - 1))));
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        SetStatus("connecting", null);
        JsonRpcClient? client = null;
        DateTimeOffset connectedAt = default;
        try
        {
            IMcpTransport transport = Config.Transport == "http"
                ? new HttpTransport(Config)
                : new StdioTransport(Config);
            client = new JsonRpcClient(transport);
            var generation = Interlocked.Increment(ref _generation);
            client.Closed += _ => OnGenerationClosed(generation);
            client.Start((method, parameters) =>
            {
                if (method == "notifications/tools/list_changed")
                    _ = ResyncToolsAsync(generation);
            });

            var (serverTitle, instructions, supportsResources, version) = await HandshakeAsync(client, ct);
            if (Encoding.UTF8.GetByteCount(instructions) > MaxInstructionsBytes)
                throw new McpException(McpErrorCodes.InstructionsTooLarge,
                    $"服务器 '{Config.Name}' 的 instructions 超过 32KB 上限。");

            var listing = await ListToolsAsync(client, ct);

            lock (_gate)
            {
                if (_disposed) throw new OperationCanceledException();
                _client = client;
                _transport = transport;
                _serverTitle = serverTitle;
                _instructions = instructions;
                _supportsResources = supportsResources;
                _protocolVersion = version;
                _tools = listing.Tools;
                _status = "ready";
                _error = null;
                connectedAt = DateTimeOffset.UtcNow;
                _connectedAt = connectedAt;
                _connectedGeneration = generation;
            }
            transport.SetProtocolVersion(version);
            transport.BeginServerStream();
            Publish();
        }
        catch (OperationCanceledException)
        {
            if (client is not null) await client.DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            if (client is not null) await client.DisposeAsync();
            lock (_gate)
            {
                _attempts++;
                // Stability belongs to this generation, never to an older live connection.
                if (connectedAt != default && DateTimeOffset.UtcNow - connectedAt >= StabilityWindow)
                    _attempts = 1;
                _status = "failed";
                _error = ex.Message;
                // Keep the last known tools visible during the outage (calls fail loudly).
            }
            Publish();
        }
    }

    private void OnGenerationClosed(long generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            // Stability reset applies only to the generation that actually became ready.
            if (_connectedGeneration == generation && _connectedAt != default &&
                DateTimeOffset.UtcNow - _connectedAt >= StabilityWindow)
                _attempts = 0;
            _status = "failed";
            _error ??= "连接已断开，正在自动重连。";
            _client = null;
            if (_connectedGeneration == generation) _connectedAt = default;
        }
        Publish();
        KickSupervisor();
    }

    private async Task ResyncToolsAsync(long generation)
    {
        // All syncs (initial / notification / reconnect) serialize on one queue.
        await _syncLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
        try
        {
            JsonRpcClient? client;
            lock (_gate)
            {
                if (_disposed || generation != _generation || _client is not { IsAlive: true }) return;
                client = _client;
            }
            var listing = await ListToolsAsync(client, _disposeCts.Token);
            lock (_gate)
            {
                if (generation != _generation) return;
                _tools = listing.Tools; // atomic generation swap
            }
            Publish();
        }
        catch
        {
            // Failed sync keeps the previous generation (harness: "要么完整世代，要么没有").
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private static async Task<(string Title, string Instructions, bool Resources, string Version)> HandshakeAsync(
        JsonRpcClient client, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var version in new[] { PreferredProtocolVersion }.Concat(FallbackVersions))
        {
            JsonElement result;
            try
            {
                result = await client.RequestAsync("initialize", new
                {
                    protocolVersion = version,
                    capabilities = new { },
                    clientInfo = new { name = "MyAgent", version = "1.0.0" },
                }, HandshakeTimeout, ct);
            }
            catch (McpException ex) when (ex.Code == McpErrorCodes.RequestFailed)
            {
                last = ex; // unsupported version: try the next one
                continue;
            }

            var negotiated = result.TryGetProperty("protocolVersion", out var pv) ? pv.GetString() ?? version : version;
            if (negotiated != version && !FallbackVersions.Contains(negotiated) && negotiated != PreferredProtocolVersion)
            {
                last = new McpException(McpErrorCodes.LocalFailure, $"服务器返回不支持的协议版本 '{negotiated}'。");
                continue;
            }
            var title = result.TryGetProperty("serverInfo", out var si) && si.TryGetProperty("name", out var n)
                ? n.GetString() ?? "" : "";
            var instructions = result.TryGetProperty("instructions", out var ins) && ins.ValueKind == JsonValueKind.String
                ? ins.GetString() ?? "" : "";
            var resources = result.TryGetProperty("capabilities", out var caps)
                && caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("resources", out _);
            await client.NotifyAsync("notifications/initialized", null);
            return (title, instructions.Trim(), resources, negotiated);
        }
        throw last ?? new McpException(McpErrorCodes.LocalFailure, "MCP 握手失败。");
    }

    private static async Task<McpToolList> ListToolsAsync(
        JsonRpcClient client, CancellationToken ct, bool allowTruncated = false)
    {
        var tools = new List<McpToolInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < 64; page++)
        {
            var result = await client.RequestAsync("tools/list",
                cursor is null ? new { } : new { cursor }, TimeSpan.FromSeconds(60), ct);
            if (!result.TryGetProperty("tools", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new McpException(McpErrorCodes.InvalidResult, "tools/list 结果缺少 tools 数组。");
            foreach (var tool in array.EnumerateArray())
            {
                var name = tool.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name))
                    throw new McpException(McpErrorCodes.InvalidResult, "tools/list 包含无名工具。");
                if (!seen.Add(name))
                    throw new McpException(McpErrorCodes.InvalidResult, $"tools/list 重复列出工具 '{name}'（整批拒绝）。");
                var description = tool.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() ?? "" : "";
                var schema = tool.TryGetProperty("inputSchema", out var s) && s.ValueKind == JsonValueKind.Object
                    ? s.Clone()
                    : JsonDocument.Parse("""{"type":"object"}""").RootElement;
                tools.Add(new McpToolInfo(name, description, schema));
            }
            cursor = result.TryGetProperty("nextCursor", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() : null;
            if (string.IsNullOrEmpty(cursor)) break;
            if (page == 63)
            {
                if (allowTruncated) return new McpToolList(tools, true);
                throw new McpException(McpErrorCodes.InvalidResult,
                    "tools/list exceeded 64 pages; the tool generation was rejected as incomplete.");
            }
        }
        return new McpToolList(tools, false);
    }

    /// <summary>Sends tools/call with the RAW tool name (never the public projected name).</summary>
    public async Task<JsonElement> CallToolAsync(string rawName, JsonElement arguments, CancellationToken ct)
    {
        JsonRpcClient client;
        lock (_gate)
        {
            client = _client ?? throw new McpException(McpErrorCodes.ServerUnavailable,
                $"MCP 服务器 '{Config.Name}' 当前未连接（请求未发送）。");
            if (!client.IsAlive)
                throw new McpException(McpErrorCodes.ServerUnavailable,
                    $"MCP 服务器 '{Config.Name}' 当前未连接（请求未发送）。");
        }
        return await client.RequestAsync("tools/call",
            new { name = rawName, arguments }, Config.CallTimeout, ct);
    }

    /// <summary>Resource operations. Servers without the resources capability answer empty
    /// pages locally without contacting the server (mirrors mcp-resources).</summary>
    public async Task<JsonElement> ResourceRequestAsync(string method, object? parameters, CancellationToken ct)
    {
        JsonRpcClient client;
        bool supports;
        lock (_gate)
        {
            supports = _supportsResources;
            client = _client ?? throw new McpException(McpErrorCodes.ServerUnavailable,
                $"MCP 服务器 '{Config.Name}' 当前未连接（请求未发送）。");
            if (!client.IsAlive)
                throw new McpException(McpErrorCodes.ServerUnavailable,
                    $"MCP 服务器 '{Config.Name}' 当前未连接（请求未发送）。");
        }
        if (!supports)
        {
            if (method is "resources/list" or "resources/templates/list")
                return JsonDocument.Parse(method == "resources/list"
                    ? """{"resources":[]}""" : """{"resourceTemplates":[]}""").RootElement;
            throw new McpException(McpErrorCodes.RequestFailed,
                $"服务器 '{Config.Name}' 未声明 resources 能力。");
        }
        return await client.RequestAsync(method, parameters, Config.CallTimeout, ct);
    }

    private void SetStatus(string status, string? error)
    {
        lock (_gate) { _status = status; _error = error; }
        Publish();
    }

    private void Publish() => Changed?.Invoke();

    /// <summary>One-shot probe: connect, handshake, list tool names, close. Registers nothing.</summary>
    public static async Task<McpProbeResult> ProbeAsync(McpServerConfig config, TimeSpan timeout, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        JsonRpcClient? client = null;
        try
        {
            IMcpTransport transport = config.Transport == "http" ? new HttpTransport(config) : new StdioTransport(config);
            client = new JsonRpcClient(transport);
            client.Start((_, _) => { });
            var (title, _, _, version) = await HandshakeAsync(client, budget.Token);
            var listing = await ListToolsAsync(client, budget.Token, allowTruncated: true);
            return new McpProbeResult(true, title, version,
                listing.Tools.Select(t => t.RawName).ToList(), null, listing.Truncated);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new McpProbeResult(false, "", "", [], $"探测超时（{timeout.TotalSeconds:0}s）。");
        }
        catch (Exception ex)
        {
            return new McpProbeResult(false, "", "", [], ex.Message);
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        JsonRpcClient? client;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            client = _client;
            _client = null;
            _tools = [];
            _instructions = "";
            _status = "disabled";
        }
        _disposeCts.Cancel();
        if (client is not null) await client.DisposeAsync();
        Publish();
    }
}
