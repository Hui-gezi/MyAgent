using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>Process-wide fleet manager (mirrors the harness mcp-manager): settings-driven
/// reconciliation where the whole entry is the identity — any field change except enabled
/// rebuilds only that connection; unchanged siblings keep running. Lifecycle operations
/// serialize on one queue; probes run independently.</summary>
public sealed class McpService : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _opQueue = new(1, 1);
    private readonly Dictionary<string, McpConnection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _identities = new(StringComparer.Ordinal);
    private readonly List<McpServerConfig> _configs = [];
    private bool _disposed;

    /// <summary>Raised (coalesced) whenever any server's status or tool set changes.</summary>
    public event Action? Changed;

    /// <summary>Configured entries (including disabled ones), in configuration order.</summary>
    public IReadOnlyList<McpServerConfig> Configs
    {
        get { lock (_gate) return _configs.ToList(); }
    }

    /// <summary>Live connections keyed by server name (enabled entries only).</summary>
    public IReadOnlyList<McpConnection> Servers
    {
        get { lock (_gate) return _connections.Values.ToList(); }
    }

    public McpConnection? Get(string name)
    {
        lock (_gate) return _connections.GetValueOrDefault(name);
    }

    /// <summary>All currently advertised tools across connected servers, as native ITool adapters.
    /// Name collisions with an existing registration are rejected WHOLE-SERVER (never a partial set).</summary>
    public IReadOnlyList<ITool> CreateToolAdapters(Func<string, bool> isNameTaken)
    {
        var result = new List<ITool>();
        foreach (var connection in Servers)
        {
            var tools = connection.Tools;
            if (tools.Count == 0) continue;
            var batch = new List<ITool>();
            var conflict = false;
            foreach (var tool in tools)
            {
                var adapter = new McpToolAdapter(connection, tool);
                if (isNameTaken(adapter.Name) || batch.Any(b => b.Name == adapter.Name))
                {
                    conflict = true;
                    break;
                }
                batch.Add(adapter);
            }
            // Atomic per-server generation: a conflicting update is rejected as a whole.
            if (!conflict) result.AddRange(batch);
        }
        return result;
    }

    /// <summary>The three shared resource tools (one instance set per session registry).</summary>
    public IReadOnlyList<ITool> CreateResourceTools() =>
    [
        new ListMcpResourcesTool(this),
        new ListMcpResourceTemplatesTool(this),
        new ReadMcpResourceTool(this),
    ];

    /// <summary>Applies a new configuration list: validates, then reconciles the fleet.
    /// Invalid entries throw before anything is persisted or changed.</summary>
    public async Task ReloadAsync(IReadOnlyList<McpServerConfig> configs)
    {
        McpServerConfig.ValidateAll(configs);
        if (!await EnterAsync()) return; // shutting down: the queue was disposed under us
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
            }

            var wanted = configs.Where(c => c.Enabled).ToDictionary(c => c.Name, c => c, StringComparer.Ordinal);
            List<McpConnection> toDispose = [];
            List<McpConnection> toStart = [];

            lock (_gate)
            {
                // Remove or rebuild entries whose identity changed.
                foreach (var (name, connection) in _connections.ToList())
                {
                    if (!wanted.TryGetValue(name, out var config))
                    {
                        _connections.Remove(name);
                        _identities.Remove(name);
                        toDispose.Add(connection);
                    }
                    else if (_identities[name] != config.IdentityJson())
                    {
                        _connections.Remove(name);
                        _identities.Remove(name);
                        toDispose.Add(connection);
                    }
                }
                // Mount new enabled entries.
                foreach (var (name, config) in wanted)
                {
                    if (_connections.ContainsKey(name)) continue;
                    var connection = new McpConnection(config);
                    connection.Changed += OnConnectionChanged;
                    _connections[name] = connection;
                    _identities[name] = config.IdentityJson();
                    toStart.Add(connection);
                }
            }

            // Old connections must finish cleanup before replacements start (harness rule).
            foreach (var connection in toDispose)
                await connection.DisposeAsync();
            foreach (var connection in toStart)
                connection.Start();

            // R2 fix: publish the config list only AFTER reconciliation completed — if a
            // dispose threw midway, Configs must still describe the connections that exist.
            lock (_gate)
            {
                _configs.Clear();
                _configs.AddRange(configs);
            }
            Publish();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Manual restart of one server (resets its reconnect budget).</summary>
    public async Task RestartAsync(string name)
    {
        if (!await EnterAsync()) return;
        try
        {
            McpConnection? connection;
            lock (_gate) connection = _connections.GetValueOrDefault(name);
            connection?.Restart();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Serializes lifecycle operations. False once the service is disposed — without
    /// this guard a reload racing shutdown throws ObjectDisposedException out of a void caller.</summary>
    private async Task<bool> EnterAsync()
    {
        try
        {
            await _opQueue.WaitAsync();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void Exit()
    {
        try
        {
            _opQueue.Release();
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Probe any entry (even disabled ones) without touching live connections.</summary>
    public static Task<McpProbeResult> ProbeAsync(McpServerConfig config, CancellationToken ct = default)
    {
        if (config.Validate() is { } error)
            return Task.FromResult(new McpProbeResult(false, "", "", [], error));
        return McpConnection.ProbeAsync(config, TimeSpan.FromSeconds(30), ct);
    }

    /// <summary>Status snapshot for UI broadcasts and the settings/tab views.</summary>
    public object Snapshot()
    {
        List<McpConnection> servers;
        List<McpServerConfig> configs;
        lock (_gate)
        {
            servers = _connections.Values.ToList();
            configs = _configs.ToList();
        }
        var live = servers.ToDictionary(c => c.Config.Name, StringComparer.Ordinal);
        return new
        {
            servers = configs.Select(config =>
            {
                live.TryGetValue(config.Name, out var connection);
                return new
                {
                    name = config.Name,
                    transport = config.Transport,
                    enabled = config.Enabled,
                    status = connection?.Status ?? "disabled",
                    error = connection?.Error,
                    exhausted = connection?.Exhausted ?? false,
                    serverTitle = connection?.ServerTitle ?? "",
                    toolCount = connection?.Tools.Count ?? 0,
                    supportsResources = connection?.SupportsResources ?? false,
                    tools = (connection?.Tools ?? []).Select(t => new
                    {
                        name = McpNaming.PublicName(config.Name, t.RawName),
                        rawName = t.RawName,
                        description = t.Description,
                    }).ToList(),
                    stderrTail = connection?.StderrTail ?? "",
                };
            }).ToList(),
        };
    }

    /// <summary>System-prompt section: server instructions with attribution + the resource-tool
    /// server-name catalog. Empty string when nothing is configured/connected (zero tokens).</summary>
    public string RenderPromptSection()
    {
        var servers = Servers;
        if (servers.Count == 0) return "";
        var sb = new StringBuilder();
        var instructions = servers
            .Where(c => c.Instructions.Length > 0)
            .ToList();
        if (instructions.Count > 0)
        {
            sb.AppendLine("<mcp-servers>");
            sb.AppendLine("External MCP servers are connected. Their tools appear as mcp__<server>__<tool>. Server instructions:");
            foreach (var connection in instructions)
            {
                sb.AppendLine($"[server: {connection.Config.Name}]");
                sb.AppendLine(connection.Instructions);
            }
            sb.AppendLine("</mcp-servers>");
        }
        var names = JsonSerializer.Serialize(servers.Select(c => c.Config.Name).ToList());
        sb.Append($"MCP resource servers: use list_mcp_resources, list_mcp_resource_templates, or read_mcp_resource with one of these names as the server argument: {names}.");
        return sb.ToString();
    }

    private int _publishPending;
    private void OnConnectionChanged()
    {
        // Coalesce bursts (status + tools + instructions publish in quick succession).
        if (Interlocked.Exchange(ref _publishPending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            Interlocked.Exchange(ref _publishPending, 0);
            Publish();
        });
    }

    private void Publish() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        List<McpConnection> connections;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            connections = _connections.Values.ToList();
            _connections.Clear();
            _identities.Clear();
        }
        foreach (var connection in connections)
        {
            // Detach before disposing: a late status publish must not reach a subsystem
            // that is already tearing down.
            connection.Changed -= OnConnectionChanged;
            await connection.DisposeAsync();
        }
        _opQueue.Dispose();
    }
}
