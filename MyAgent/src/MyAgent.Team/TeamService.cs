using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyAgent.Core;

namespace MyAgent.Team;

public enum TeamTaskStatus { Pending, InProgress, Completed, Deleted }

public sealed record TeamTask(
    string Id,
    int Revision,
    string Subject,
    string Description,
    TeamTaskStatus Status,
    string? OwnerId,
    string? OwnerName,
    List<string> BlockedBy,
    List<string> WriteScopes);

public sealed record TeamTaskView(
    TeamTask Task,
    bool Ready,
    List<string> WriteScopeWarnings);

/// <summary>
/// Shared task board rooted at the caller's subagent tree. Tasks are durable whole-snapshot
/// records carried by <c>team/task</c> events with compare-and-set revisions, and readiness is
/// derived from the blockedBy DAG. Mirrors dsh-agent-team's task-board + task-graph.
/// </summary>
public sealed class TeamService
{
    public const int DefaultMaxTasks = 256;
    private const int EventVersion = 2;

    private readonly int _maxTasks;
    private readonly ConcurrentDictionary<string, object> _transactionGates = new(StringComparer.Ordinal);

    public Func<Session, Session>? RootSessionResolver { get; set; }
    public Func<Session, string, string?>? ResolveOwnerName { get; set; }
    public Func<Session, bool>? IsLead { get; set; }

    public TeamService(int maxTasks = DefaultMaxTasks) => _maxTasks = maxTasks;

    public const string PolicySection = """
        Agent Teams is available in this session. The Team Lead and teammates share the working directory and filesystem.
        Split write work into disjoint scopes and record expected write scopes on shared tasks; use task dependencies when
        work must be ordered. Write-scope overlap is advisory, not a lock. Shared-task workflow is:
        list, get, claim with the current revision, perform the work, then complete. Task readiness never starts an owner.
        The root agent must wait for required teammates before giving the final answer.
        """;

    private Session Root(Session session) => RootSessionResolver?.Invoke(session) ?? session;
    private bool Lead(Session caller, Session root) => IsLead?.Invoke(caller) ?? caller.Id == root.Id;
    private object TransactionGate(Session root) => _transactionGates.GetOrAdd(root.Id, _ => new object());

    private List<TeamTask> Fold(Session session, bool includeDeleted = false)
    {
        var byId = new Dictionary<string, TeamTask>(StringComparer.Ordinal);
        foreach (var evt in session.Events)
        {
            if (evt.Type != SessionEventTypes.TeamTask) continue;
            if (!evt.Data.TryGetProperty("task", out var taskEl)) continue;
            TeamTask? task;
            try { task = taskEl.Deserialize<TeamTask>(Session.JsonOptions); }
            catch (JsonException) { continue; }
            if (task?.Id is null) continue;
            byId[task.Id] = task;
        }
        return [.. byId.Values.Where(t => includeDeleted || t.Status != TeamTaskStatus.Deleted)];
    }

    /// <summary>All non-deleted tasks, folded from the durable root log.</summary>
    public List<TeamTask> Tasks(Session session) => Fold(Root(session));

    public TeamTaskView? Get(Session session, string id)
    {
        var root = Root(session);
        RequireEnabled(root);
        var all = Fold(root, includeDeleted: true);
        var task = all.FirstOrDefault(t => t.Id == id);
        return task is null ? null : View(task, all);
    }

    public List<TeamTaskView> List(
        Session session,
        TeamTaskStatus? status = null,
        string? owner = null,
        bool? unowned = null,
        bool? ready = null,
        int cursor = 0,
        int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 100);
        cursor = Math.Max(0, cursor);
        var root = Root(session);
        RequireEnabled(root);
        var all = Fold(root);
        var views = all.Select(t => View(t, all)).AsEnumerable();
        if (status is not null) views = views.Where(v => v.Task.Status == status);
        if (owner is not null) views = views.Where(v => v.Task.OwnerName == owner || v.Task.OwnerId == owner);
        if (unowned is not null) views = views.Where(v => (v.Task.OwnerId is null) == unowned.Value);
        if (ready is not null) views = views.Where(v => v.Ready == ready.Value);
        return [.. views.Skip(cursor).Take(limit)];
    }

    public TeamTask Create(
        Session session, string subject, string description,
        IReadOnlyList<string>? blockedBy = null, IReadOnlyList<string>? writeScopes = null)
    {
        var root = Root(session);
        lock (TransactionGate(root))
        {
            RequireEnabled(root);
            subject = RequiredText(subject, "subject", 200);
            description = RequiredText(description, "description", 16_384);
            var all = Fold(root, includeDeleted: true);
            if (all.Count(t => t.Status != TeamTaskStatus.Deleted) >= _maxTasks)
                throw new HarnessError("team_task_limit", $"Team task limit ({_maxTasks}) reached.");

            var task = new TeamTask(
                $"t_{Guid.NewGuid():N}", 1, subject, description, TeamTaskStatus.Pending,
                null, null, Dependencies(all, null, blockedBy ?? []), WriteScopes(writeScopes ?? []));
            if (HasCycle(all, task.Id, task.BlockedBy))
                throw new HarnessError("team_dependency_cycle", "Dependencies would create a cycle.");
            Commit(root, task);
            return task;
        }
    }

    /// <summary>Compare-and-set mutation; mirrors the 8 TeamTaskAction verbs.</summary>
    public TeamTask Update(
        Session session, string taskId, int expectedRevision, string action,
        string? subject = null, string? description = null,
        IReadOnlyList<string>? blockedBy = null, IReadOnlyList<string>? writeScopes = null,
        string? owner = null)
    {
        var root = Root(session);
        lock (TransactionGate(root))
        {
            RequireEnabled(root);
            var all = Fold(root, includeDeleted: true);
            var current = all.FirstOrDefault(t => t.Id == taskId)
                ?? throw new HarnessError("team_task_not_found", $"Task '{taskId}' not found.");
            if (current.Revision != expectedRevision)
                throw new HarnessError("team_stale_revision",
                    $"Expected revision {expectedRevision}, current is {current.Revision}.");
            if (current.Status == TeamTaskStatus.Deleted)
                throw new HarnessError("team_task_deleted", $"Task '{taskId}' is deleted.");

            var lead = Lead(session, root);
            void AuthorizeOwner()
            {
                if (!lead && current.OwnerId != session.Id)
                    throw new HarnessError("team_task_unauthorized", "Task mutation requires its owner or Team Lead.");
            }

            var next = current with { Revision = expectedRevision + 1 };
            switch (action)
            {
                case "claim":
                    if (current.OwnerId is not null && current.OwnerId != session.Id)
                        throw new HarnessError("team_task_already_claimed", $"Task '{taskId}' is owned by another member.");
                    if (current.Status != TeamTaskStatus.Pending || !View(current, all).Ready)
                        throw new HarnessError("team_task_blocked", $"Task '{taskId}' is not ready to claim.");
                    next = next with
                    {
                        Status = TeamTaskStatus.InProgress,
                        OwnerId = session.Id,
                        OwnerName = ResolveOwnerName?.Invoke(session, session.Id) ?? (lead ? "lead" : session.Id),
                    };
                    break;
                case "release":
                    AuthorizeOwner();
                    if (current.Status != TeamTaskStatus.InProgress)
                        throw new HarnessError("team_task_invalid_transition", "Only an in-progress task can be released.");
                    next = next with { Status = TeamTaskStatus.Pending, OwnerId = null, OwnerName = null };
                    break;
                case "edit":
                    AuthorizeOwner();
                    if (subject is null && description is null && writeScopes is null)
                        throw new HarnessError("team_invalid_action", "Task edit requires subject, description, or write_scopes.");
                    next = next with
                    {
                        Subject = subject is null ? current.Subject : RequiredText(subject, "subject", 200),
                        Description = description is null ? current.Description : RequiredText(description, "description", 16_384),
                        WriteScopes = writeScopes is null ? current.WriteScopes : WriteScopes(writeScopes),
                    };
                    break;
                case "set_dependencies":
                    AuthorizeOwner();
                    if (blockedBy is null)
                        throw new HarnessError("team_invalid_action", "set_dependencies requires blocked_by.");
                    next = next with { BlockedBy = Dependencies(all, taskId, blockedBy) };
                    break;
                case "complete":
                    AuthorizeOwner();
                    if (current.Status != TeamTaskStatus.InProgress)
                        throw new HarnessError("team_task_invalid_transition", "Only an in-progress task can complete.");
                    next = next with { Status = TeamTaskStatus.Completed };
                    break;
                case "reopen":
                    AuthorizeOwner();
                    if (current.Status != TeamTaskStatus.Completed)
                        throw new HarnessError("team_task_invalid_transition", "Only a completed task can reopen.");
                    next = next with { Status = TeamTaskStatus.Pending, OwnerId = null, OwnerName = null };
                    break;
                case "reassign":
                    if (!lead)
                        throw new HarnessError("team_lead_required", "Only the Team Lead can reassign tasks.");
                    if (current.Status is not (TeamTaskStatus.Pending or TeamTaskStatus.InProgress))
                        throw new HarnessError("team_task_invalid_transition", "Only pending or in-progress tasks can be reassigned.");
                    if (owner is null)
                        next = next with { Status = TeamTaskStatus.Pending, OwnerId = null, OwnerName = null };
                    else
                    {
                        if (!View(current, all).Ready)
                            throw new HarnessError("team_task_blocked", $"Task '{taskId}' is blocked.");
                        var (ownerId, ownerName) = ResolveAssignee(session, root, owner);
                        next = next with { Status = TeamTaskStatus.InProgress, OwnerId = ownerId, OwnerName = ownerName };
                    }
                    break;
                case "delete":
                    AuthorizeOwner();
                    if (all.Any(t => t.Id != taskId && t.Status != TeamTaskStatus.Deleted && t.BlockedBy.Contains(taskId)))
                        throw new HarnessError("team_task_has_dependents", $"Task '{taskId}' still blocks another task.");
                    next = next with { Status = TeamTaskStatus.Deleted };
                    break;
                default:
                    throw new HarnessError("team_invalid_action", $"Unknown action '{action}'.");
            }

            if (HasCycle(all, taskId, next.BlockedBy))
                throw new HarnessError("team_dependency_cycle", "Dependencies would create a cycle.");
            Commit(root, next);
            return next;
        }
    }

    public void SetMode(Session session, bool enabled)
    {
        var root = Root(session);
        if (!Lead(session, root))
            throw new HarnessError("team_lead_required", "Change Team mode from the root Session.");
        if (IsEnabled(root) != enabled)
            root.Append(SessionEventTypes.TeamMode, new { enabled });
    }

    public bool IsEnabled(Session session)
    {
        var enabled = false;
        foreach (var evt in Root(session).Events)
            if (evt.Type == SessionEventTypes.TeamMode && evt.Data.TryGetProperty("enabled", out var e))
                enabled = e.ValueKind == JsonValueKind.True;
        return enabled;
    }

    private void RequireEnabled(Session root)
    {
        if (!IsEnabled(root))
            throw new HarnessError("team_disabled", "Enable Agent Teams before using the task board.");
    }

    private (string Id, string Name) ResolveAssignee(Session caller, Session root, string owner)
    {
        if (owner == "lead" || owner == root.Id)
            return (root.Id, ResolveOwnerName?.Invoke(caller, root.Id) ?? "lead");
        var name = ResolveOwnerName?.Invoke(caller, owner);
        return name is null
            ? throw new HarnessError("team_member_not_found", $"Agent '{owner}' is not a live member of this Team.")
            : (owner, name);
    }

    private static TeamTaskView View(TeamTask task, IReadOnlyList<TeamTask> all)
    {
        var ready = task.Status == TeamTaskStatus.Pending &&
                    task.BlockedBy.All(id => all.Any(t => t.Id == id && t.Status == TeamTaskStatus.Completed));
        var warnings = new List<string>();
        if (task.OwnerId is not null && task.WriteScopes.Count > 0)
        {
            foreach (var other in all.Where(t => t.Id != task.Id && t.OwnerId == task.OwnerId && t.Status == TeamTaskStatus.InProgress))
            {
                var overlap = task.WriteScopes.Intersect(other.WriteScopes, StringComparer.Ordinal).ToList();
                if (overlap.Count > 0)
                    warnings.Add($"Write scope overlaps task '{other.Id}': {string.Join(", ", overlap)}");
            }
        }
        return new TeamTaskView(task, ready, warnings);
    }

    private static List<string> Dependencies(
        IReadOnlyList<TeamTask> all, string? self, IReadOnlyList<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in values)
        {
            if (id == self)
                throw new HarnessError("team_dependency_cycle", "A team task cannot block itself.");
            if (!seen.Add(id))
                throw new HarnessError("team_invalid_action", $"Duplicate blocker '{id}'.");
            if (!all.Any(t => t.Id == id && t.Status != TeamTaskStatus.Deleted))
                throw new HarnessError("team_task_not_found", $"Blocker task '{id}' not found.");
            result.Add(id);
        }
        return result;
    }

    private static List<string> WriteScopes(IReadOnlyList<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in values)
        {
            var value = raw.Replace('\\', '/');
            while (value.StartsWith("./", StringComparison.Ordinal)) value = value[2..];
            value = value.TrimEnd('/');
            var segments = value.Split('/');
            if (value.Length == 0 || Path.IsPathRooted(value) || value.Contains(':') ||
                segments.Any(s => s.Length == 0 || s is "." or ".."))
                throw new HarnessError("team_invalid_write_scope", $"Invalid workspace-relative write scope '{raw}'.");
            if (seen.Add(value)) result.Add(value);
        }
        return result;
    }

    private static string RequiredText(string? value, string field, int maxLength)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0)
            throw new HarnessError("team_invalid_action", $"{field} must be non-empty.");
        if (text.Length > maxLength)
            throw new HarnessError("team_invalid_action", $"{field} exceeds {maxLength} characters.");
        return text;
    }

    private static bool HasCycle(IReadOnlyList<TeamTask> all, string taskId, IReadOnlyList<string> blockedBy)
    {
        var byId = all.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(blockedBy);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id == taskId) return true;
            if (!visited.Add(id)) continue;
            if (byId.TryGetValue(id, out var t))
                foreach (var dep in t.BlockedBy) stack.Push(dep);
        }
        return false;
    }

    private static void Commit(Session session, TeamTask task) =>
        session.Append(SessionEventTypes.TeamTask, new { version = EventVersion, teamId = session.Id, task });
}
