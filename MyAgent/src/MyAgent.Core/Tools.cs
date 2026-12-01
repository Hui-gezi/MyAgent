using System.Text.Json;

namespace MyAgent.Core;

public sealed record ToolResult(string Content, bool IsError = false, string? ErrorCode = null)
{
    public static ToolResult Error(string message, string code = "tool_error") =>
        new($"Error: {message}", true, code);
}

public sealed class ToolContext(Session session, string cwd)
{
    public Session Session { get; } = session;
    public string Cwd { get; } = cwd;

    /// <summary>The exact tool call being executed (approval prompts attach to it). Set by the batch runner.</summary>
    public string? CallId { get; internal set; }

    /// <summary>Optional pre-execution gate (e.g. an active skill's allowed-tools whitelist).
    /// Returns a rejection ToolResult to block the call, or null to allow it.</summary>
    public Func<string, ToolResult?>? Gate { get; init; }
}

public interface ITool
{
    string Name { get; }
    string Description { get; }
    JsonElement InputSchema { get; }
    bool Exclusive => false;
    string? PromptSection => null;
    int PromptOrder => 0;

    /// <summary>Whether the tool is advertised to the model (schema + prompt section).
    /// Hidden tools stay registered and executable, but cost no context tokens until
    /// they become relevant (e.g. the skill tool while no skills are installed).</summary>
    bool IsVisible => true;

    Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken);
}

public sealed class ToolRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);

    // Locked: MCP hot plug/unplug mutates the registry from background threads while
    // the agent loop reads it at each step.
    public IReadOnlyList<ITool> Tools { get { lock (_gate) return [.. _tools.Values]; } }

    public void Register(ITool tool) { lock (_gate) _tools[tool.Name] = tool; }

    /// <summary>Removes a registration (MCP hot plug/unplug). Returns whether a tool was removed.</summary>
    public bool Unregister(string name) { lock (_gate) return _tools.Remove(name); }

    public ITool? Get(string name) { lock (_gate) return _tools.GetValueOrDefault(name); }
}

public static class ToolBatch
{
    public const int DefaultMaxParallelToolCalls = 10;

    public static async Task ExecuteAsync(
        IReadOnlyList<ToolUseBlock> calls,
        ToolRegistry registry,
        ToolContext context,
        int maxParallelToolCalls,
        Action<ToolUseBlock, ToolResult> commit,
        CancellationToken cancellationToken)
    {
        var index = 0;
        while (index < calls.Count)
        {
            if (registry.Get(calls[index].Name)?.Exclusive == true)
            {
                var call = calls[index];
                var result = await RunOneAsync(call, registry, context, cancellationToken);
                commit(call, result);
                index++;
                continue;
            }

            var end = index;
            while (end < calls.Count && registry.Get(calls[end].Name)?.Exclusive != true) end++;
            var segment = calls.Skip(index).Take(end - index).ToList();

            var results = new ToolResult[segment.Count];
            using var gate = new SemaphoreSlim(Math.Max(1, maxParallelToolCalls));
            var tasks = segment.Select(async (call, i) =>
            {
                await gate.WaitAsync(cancellationToken);
                try { results[i] = await RunOneAsync(call, registry, context, cancellationToken); }
                finally { gate.Release(); }
            }).ToArray();
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
                for (var i = 0; i < segment.Count; i++)
                    results[i] ??= ToolResult.Error("Tool call cancelled before completion.", "cancelled");
            }
            for (var i = 0; i < segment.Count; i++)
                commit(segment[i], results[i] ?? ToolResult.Error("Tool call cancelled before completion.", "cancelled"));
            index = end;
        }
    }

    private static async Task<ToolResult> RunOneAsync(
        ToolUseBlock call, ToolRegistry registry, ToolContext context, CancellationToken cancellationToken)
    {
        var tool = registry.Get(call.Name);
        if (tool is null)
            return ToolResult.Error($"Unknown tool '{call.Name}'.", "unknown_tool");
        if (context.Gate?.Invoke(call.Name) is { } rejection)
            return rejection;
        try
        {
            // Per-call context: parallel calls must not share a mutable CallId.
            var callContext = new ToolContext(context.Session, context.Cwd) { CallId = call.Id, Gate = context.Gate };
            return await tool.ExecuteAsync(call.Input, callContext, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return ToolResult.Error("Tool call cancelled.", "cancelled");
        }
        catch (HarnessError ex)
        {
            return ToolResult.Error(ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(ex.Message, "tool_exception");
        }
    }
}
