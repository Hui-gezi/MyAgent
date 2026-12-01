using System.Collections.Concurrent;
using System.Text.Json;
using Jint;
using Jint.Native;
using MyAgent.Core;
using MyAgent.Subagents;

namespace MyAgent.Workflow;

public sealed record WorkflowMeta(
    string Name,
    string Description,
    string? WhenToUse = null,
    List<WorkflowPhase>? Phases = null);

public sealed record WorkflowPhase(string Title, string? Detail = null);

public enum WorkflowStopReason { Completed, Cancelled, Error }

public sealed record WorkflowResult(
    JsonElement Value,
    WorkflowStopReason StopReason,
    string? Error,
    string? ErrorCode,
    int AgentsStarted);

/// <summary>
/// PTC-equivalent workflow engine. Runs a model-authored JavaScript body inside Jint (no fs,
/// network, timer or Node APIs) with hooks: agent / pipeline / parallel / phase / log / args.
/// `agent()` starts a real subagent through SubagentRuntime and returns a Promise; a failed
/// child resolves to null. `run_in_background` registers a job (handled by the WorkflowTool).
/// </summary>
public sealed class WorkflowService
{
    public const int MaxItemsPerCall = 4096;
    public const int DefaultMaxAgentsPerRun = 40;

    private readonly SubagentRuntime _subagents;
    private readonly int _maxAgentsPerRun;

    public WorkflowService(SubagentRuntime subagents, int maxAgentsPerRun = DefaultMaxAgentsPerRun)
    {
        _subagents = subagents;
        _maxAgentsPerRun = maxAgentsPerRun;
    }

    public async Task<WorkflowResult> RunAsync(
        Session session,
        WorkflowMeta meta,
        string script,
        JsonElement args,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        string? runId = null)
    {
        runId ??= $"wf_{Guid.NewGuid():N}";
        EmitRunStart(session, runId, meta.Name);
        foreach (var phase in meta.Phases ?? [])
            EmitPhase(session, runId, phase.Title);

        var state = new RunState(session, runId, log);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var engine = new Engine(options =>
            {
                options.LimitMemory(64_000_000);
                options.TimeoutInterval(TimeSpan.FromMinutes(10));
                options.MaxStatements(200_000);
                options.CancellationToken(cancellationToken);
                options.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
            });

            // Parse args as real JSON so arrays/maps become genuine JS values (List<T> wrappers
            // produced by FromObject are not JS arrays and break pipeline/iteration).
            engine.SetValue("__argsJson", args.GetRawText());
            engine.Execute("var args = JSON.parse(__argsJson);");
            engine.SetValue("phase", new Action<string>(title => EmitPhase(session, runId, title)));
            engine.SetValue("log", new Action<string>(message =>
            {
                EmitLog(session, runId, message);
                log?.Invoke(message);
            }));
            engine.SetValue("__workflowCancelled", new Func<bool>(() => cancellationToken.IsCancellationRequested));
            engine.SetValue("agent", new Func<string, JsValue?, Task<object?>>((prompt, opts) =>
                RunAgent(state, prompt, opts, cancellationToken)));

            // Promise microtasks prevent Jint from driving an async thunk's first await inline.
            // Each pipeline item and parallel thunk therefore starts before any result is awaited.
            engine.Execute("""
                var pipeline = function(items, ...stages) {
                    return Promise.all(items.map(function(item, index) {
                        return Promise.resolve().then(async function() {
                            var current = item;
                            for (var i = 0; i < stages.length; i++) {
                                try { current = await stages[i](current, item, index); }
                                catch (error) {
                                    if (__workflowCancelled()) throw error;
                                    return null;
                                }
                            }
                            return current;
                        });
                    }));
                };
                var parallel = function(thunks) {
                    return Promise.all(thunks.map(function(thunk) {
                        return Promise.resolve().then(thunk).catch(function(error) {
                            if (__workflowCancelled()) throw error;
                            return null;
                        });
                    }));
                };
                """);

            var wrapped = "(async () => {\n" + script + "\n})()";
            var result = engine.Evaluate(wrapped);
            var value = result.IsPromise() ? result.UnwrapIfPromise() : result;
            await Task.WhenAll(state.AgentTasks).WaitAsync(cancellationToken);

            JsonElement materialized;
            try
            {
                materialized = JsonSerializer.SerializeToElement(
                    value.ToObject() ?? new Dictionary<string, object?>(), Session.JsonOptions);
            }
            catch (Exception)
            {
                await state.StopAgentsAsync();
                return Settle(session, state, WorkflowStopReason.Error,
                    "RESULT_UNSERIALIZABLE", "Workflow return value is not JSON-serializable.");
            }

            EmitRunEnd(session, runId, "completed", state.AgentsStarted, null, null);
            return new WorkflowResult(
                materialized, WorkflowStopReason.Completed, null, null, state.AgentsStarted);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await state.StopAgentsAsync();
            return Settle(session, state, WorkflowStopReason.Cancelled,
                "CANCELLED", "workflow run was cancelled");
        }
        catch (Exception ex)
        {
            await state.StopAgentsAsync();
            return Settle(session, state, WorkflowStopReason.Error,
                "RUN_FAILED", ex.Message);
        }
    }

    private Task<object?> RunAgent(
        RunState state, string prompt, JsValue? opts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var label = ReadOpt(opts, "label") ?? ShortLabel(prompt);
        var phase = ReadOpt(opts, "phase");
        var hasSchema = ReadOpt(opts, "schema") is not null;

        var seq = Interlocked.Increment(ref state.AgentsStarted);
        if (seq > _maxAgentsPerRun)
            throw new InvalidOperationException($"Workflow exceeded the {_maxAgentsPerRun} agent limit.");

        state.Session.Append(SessionEventTypes.WorkflowAgentStart, new
        {
            runId = state.RunId, seq, label, phase, childId = $"wfagent_{seq}",
        });

        try
        {
            var activation = _subagents.Start(
                state.Session, "spawn", label, prompt, name: null, delivery: "caller");
            state.Agents.Add(activation);
            var task = CompleteAgentAsync(state, activation, seq, label, phase, hasSchema, ct);
            state.AgentTasks.Add(task);
            return task;
        }
        catch (Exception ex)
        {
            state.Log?.Invoke($"agent {seq} failed: {ex.Message}");
            state.Session.Append(SessionEventTypes.WorkflowAgentEnd, new
            {
                runId = state.RunId, seq, label, phase, childId = $"wfagent_{seq}",
                outcome = "failed",
            });
            return Task.FromResult<object?>(null);
        }
    }

    private static async Task<object?> CompleteAgentAsync(
        RunState state, SubagentActivation activation, int seq, string label,
        string? phase, bool hasSchema, CancellationToken ct)
    {
        object? output = null;
        try
        {
            var result = await activation.Result.Task.WaitAsync(ct);
            if (result.StopReason == "completed")
                output = hasSchema
                    ? new Dictionary<string, object?> { ["text"] = result.Output }
                    : result.Output;
            else
                state.Log?.Invoke($"agent {seq} finished with {result.StopReason}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await activation.Agent.StopAsync();
            throw;
        }
        catch (Exception ex)
        {
            state.Log?.Invoke($"agent {seq} failed: {ex.Message}");
        }

        state.Session.Append(SessionEventTypes.WorkflowAgentEnd, new
        {
            runId = state.RunId, seq, label, phase, childId = activation.ChildId,
            outcome = output is null ? "failed" : "completed",
        });
        return output;
    }

    private static string? ReadOpt(JsValue? opts, string key)
    {
        if (opts is null || opts.IsUndefined() || opts.IsNull()) return null;
        try
        {
            var v = opts.AsObject().Get(key);
            return v.IsUndefined() || v.IsNull() ? null : v.ToString();
        }
        catch { return null; }
    }

    private static string ShortLabel(string prompt) =>
        prompt.Length > 40 ? prompt[..40] + "…" : prompt;

    private static WorkflowResult Settle(Session session, RunState state, WorkflowStopReason reason,
        string code, string message)
    {
        var stop = reason switch
        {
            WorkflowStopReason.Completed => "completed",
            WorkflowStopReason.Cancelled => "cancelled",
            _ => "error",
        };
        EmitRunEnd(session, state.RunId, stop, state.AgentsStarted, code, message);
        return new WorkflowResult(JsonDocument.Parse("null").RootElement, reason, message, code, state.AgentsStarted);
    }

    private static void EmitRunStart(Session s, string runId, string name) =>
        s.Append(SessionEventTypes.WorkflowStart, new { runId, name });
    private static void EmitPhase(Session s, string runId, string title) =>
        s.Append(SessionEventTypes.WorkflowPhase, new { runId, title });
    private static void EmitLog(Session s, string runId, string message) =>
        s.Append(SessionEventTypes.WorkflowLog, new { runId, message });
    private static void EmitRunEnd(Session s, string runId, string stopReason, int agents,
        string? errorCode, string? error) =>
        s.Append(SessionEventTypes.WorkflowEnd, new { runId, stopReason, agentsStarted = agents, errorCode, error });

    private sealed class RunState(Session session, string runId, Action<string>? log)
    {
        public Session Session { get; } = session;
        public string RunId { get; } = runId;
        public Action<string>? Log { get; } = log;
        public int AgentsStarted;
        public ConcurrentBag<SubagentActivation> Agents { get; } = new();
        public ConcurrentBag<Task> AgentTasks { get; } = new();

        public async Task StopAgentsAsync()
        {
            var agents = Agents.DistinctBy(a => a.ChildId).ToArray();
            foreach (var agent in agents) agent.Agent.Cancel();
            await Task.WhenAll(agents.Select(a => a.Agent.StopAsync()));
        }
    }
}
