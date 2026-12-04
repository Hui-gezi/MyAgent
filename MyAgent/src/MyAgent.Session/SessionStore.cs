using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Sessions;

public sealed record SessionSummary(
    string Id,
    string? Title,
    string Cwd,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Archived);

public sealed class SessionStore
{
    public const int SessionFormatVersion = 4;
    public const string SessionFileName = "session.v4.jsonl";
    public const string MoveMarkerFileName = "move-pending.json";

    private sealed record MoveMarker(string Id, string FromCwd, string ToCwd);

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly ConcurrentDictionary<string, byte> _persistenceBroken = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised once per failure episode; the host turns it into a durable-in-UI card.</summary>
    public event Action<string, string>? PersistenceFailed;

    /// <summary>Setup-only events that every fresh session carries. A session with nothing else
    /// is "blank": it has no user/assistant/tool content and can safely change workspace.</summary>
    private static readonly HashSet<string> SetupEventTypes = new(StringComparer.Ordinal)
    {
        SessionEventTypes.PermissionPreset,
        SessionEventTypes.SandboxMode,
        SessionEventTypes.ApprovalPolicy,
    };

    /// <summary>配置锚点（settings.json / workspaces.json 所在目录）。
    /// 默认永远是 ~/.myagent，不随 MYAGENT_HOME 或数据目录设置移动——
    /// "数据目录在哪"这个配置本身必须住在固定位置，否则鸡生蛋。</summary>
    public string Home { get; }

    /// <summary>数据目录（sessions/、schedules.json、logs/ 所在目录）。
    /// 优先级：显式传入 > MYAGENT_HOME 环境变量 > 配置锚点。
    /// 桌面端启动时把 settings.json 里的 dataHome 解析后经参数传入。</summary>
    public string DataHome { get; }

    public string Root { get; }

    /// <summary>默认配置锚点 ~/.myagent（含旧版 .dsh 目录的一次性迁移）。</summary>
    public static string DefaultHome
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var newHome = Path.Combine(profile, ".myagent");
            var oldHome = Path.Combine(profile, ".dsh");
            if (!Directory.Exists(newHome) && Directory.Exists(oldHome))
                Directory.Move(oldHome, newHome);
            return newHome;
        }
    }

    public SessionStore(string? home = null, string? dataHome = null)
    {
        Home = home ?? DefaultHome;
        DataHome = dataHome
            ?? Environment.GetEnvironmentVariable("MYAGENT_HOME")
            ?? Home;
        Root = Path.Combine(DataHome, "sessions");
        Directory.CreateDirectory(Root);
    }

    public Session CreateSession(string cwd)
    {
        var session = new Core.Session { Id = $"s_{Guid.NewGuid():N}", Cwd = cwd };
        var dir = SessionDirectory(session.Cwd, session.Id);
        Directory.CreateDirectory(dir);
        var header = new
        {
            type = "session",
            version = SessionFormatVersion,
            id = session.Id,
            createdAt = session.CreatedAt,
            cwd = session.Cwd,
        };
        File.WriteAllText(Path.Combine(dir, SessionFileName),
            JsonSerializer.Serialize(header, Core.Session.JsonOptions) + "\n", Utf8NoBom);
        AttachPersistence(session);
        return session;
    }

    public Core.Session? OpenSession(string id)
    {
        var dir = FindSessionDirectory(id);
        if (dir is null) return null;
        var path = Path.Combine(dir, SessionFileName);
        var lines = ReadLines(path);
        if (lines.Count == 0) return null;
        RecoverPendingMove(dir, path, lines);
        lines = ReadLines(path); // recovery may have rewritten the header
        if (lines.Count == 0) return null;

        using var headerDoc = JsonDocument.Parse(LineContent(lines[0].Bytes));
        var header = headerDoc.RootElement;
        if (header.GetProperty("version").GetInt32() != SessionFormatVersion)
            throw new HarnessError("session_format", $"Unsupported session format version in '{path}'.");

        var session = new Core.Session
        {
            Id = header.GetProperty("id").GetString()!,
            Cwd = header.GetProperty("cwd").GetString()!,
            CreatedAt = header.GetProperty("createdAt").GetDateTimeOffset(),
        };

        var events = new List<SessionEvent>();
        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var content = LineContent(line.Bytes);
            if (string.IsNullOrWhiteSpace(content)) continue;
            try
            {
                events.Add(JsonSerializer.Deserialize<SessionEvent>(content, Core.Session.JsonOptions)!);
            }
            catch (JsonException) when (i == lines.Count - 1)
            {
                Truncate(path, line.Start);
                break;
            }
        }
        session.Restore(events);
        // Persistence MUST be attached before the repair: CloseInterruptedTurn appends
        // tool/result + turn/end events, and if the writer is not attached yet those never
        // reach the file — every subsequent open would repair the same turn again.
        AttachPersistence(session);
        CloseInterruptedTurn(session);
        return session;
    }

    /// <summary>Lightweight blank check that reads event TYPES only — no Session object is
    /// created and no persistence handler is attached. New sessions always carry setup events,
    /// so counting Events == 0 would never match.</summary>
    public bool IsBlank(string id)
    {
        var dir = FindSessionDirectory(id);
        if (dir is null) return false;
        var path = Path.Combine(dir, SessionFileName);
        var lines = ReadLines(path);
        for (var i = 1; i < lines.Count; i++)
        {
            var content = LineContent(lines[i].Bytes);
            if (string.IsNullOrWhiteSpace(content)) continue;
            try
            {
                using var doc = JsonDocument.Parse(content);
                var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type is null || !SetupEventTypes.Contains(type)) return false;
            }
            catch (JsonException)
            {
                return false; // unreadable tail: treat as content, never move it
            }
        }
        return true;
    }

    /// <summary>Moves a blank session (same id) into another workspace directory and rewrites
    /// the header cwd. The live Session object is updated in place, so its Agent, file tools,
    /// runtime-context and memory scope all follow the new workspace without being rebuilt.</summary>
    public bool MoveSession(Core.Session session, string newCwd)
    {
        var oldDir = SessionDirectory(session.Cwd, session.Id);
        var newDir = SessionDirectory(newCwd, session.Id);
        if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) return false;

        var oldPath = Path.Combine(oldDir, SessionFileName);
        var lines = File.ReadAllLines(oldPath, Utf8NoBom);
        if (lines.Length == 0) return false;
        string id, oldHeader, newHeader;
        DateTimeOffset createdAt;
        using (var doc = JsonDocument.Parse(lines[0]))
        {
            var header = doc.RootElement;
            id = header.GetProperty("id").GetString()!;
            createdAt = header.GetProperty("createdAt").GetDateTimeOffset();
        }
        oldHeader = lines[0];
        newHeader = SerializeHeader(id, createdAt, newCwd);

        Directory.CreateDirectory(Path.GetDirectoryName(newDir)!);
        var markerPath = Path.Combine(oldDir, MoveMarkerFileName);
        // A crash between the header swap and Directory.Move is recovered by OpenSession
        // using this marker; without it the header would point at a workspace with no dir.
        AtomicFile.WriteAllText(markerPath,
            JsonSerializer.Serialize(new MoveMarker(id, session.Cwd, newCwd), Core.Session.JsonOptions),
            Utf8NoBom);

        try
        {
            lines[0] = newHeader;
            AtomicFile.WriteAllText(oldPath, string.Join("\n", lines) + "\n", Utf8NoBom);
            Directory.Move(oldDir, newDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing was moved: restore the old header so the session still matches its dir.
            if (Directory.Exists(oldDir))
            {
                try
                {
                    var rollback = File.ReadAllLines(oldPath, Utf8NoBom);
                    if (rollback.Length > 0)
                    {
                        rollback[0] = oldHeader;
                        AtomicFile.WriteAllText(oldPath, string.Join("\n", rollback) + "\n", Utf8NoBom);
                    }
                    File.Delete(markerPath);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // Best effort: the marker itself is also recovered on the next open.
                }
            }
            throw new HarnessError("session_move_failed",
                $"无法把会话移动到工作区 \"{newCwd}\"：{ex.Message}", ex);
        }

        try { File.Delete(Path.Combine(newDir, MoveMarkerFileName)); }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        session.Cwd = newCwd;
        return true;
    }

    private static string SerializeHeader(string id, DateTimeOffset createdAt, string cwd) =>
        JsonSerializer.Serialize(new
        {
            type = "session",
            version = SessionFormatVersion,
            id,
            createdAt,
            cwd,
        }, Core.Session.JsonOptions);

    /// <summary>
    /// Finish or undo a move interrupted by a crash. The marker is written BEFORE the header
    /// swap: header == toCwd (and the target dir exists) means the move completed; anything
    /// else means the header must be restored to fromCwd.
    /// </summary>
    private void RecoverPendingMove(string dir, string path, List<JsonLine> lines)
    {
        var markerPath = Path.Combine(dir, MoveMarkerFileName);
        if (!File.Exists(markerPath)) return;
        try
        {
            var marker = JsonSerializer.Deserialize<MoveMarker>(
                File.ReadAllText(markerPath), Core.Session.JsonOptions);
            using var doc = JsonDocument.Parse(LineContent(lines[0].Bytes));
            var header = doc.RootElement;
            var id = header.GetProperty("id").GetString()!;
            var createdAt = header.GetProperty("createdAt").GetDateTimeOffset();
            var headerCwd = header.GetProperty("cwd").GetString() ?? "";
            var targetDir = SessionDirectory(marker!.ToCwd, marker.Id);

            if (string.Equals(headerCwd, marker.ToCwd, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(dir, targetDir, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(markerPath); // move completed; marker cleanup was interrupted
                return;
            }

            var current = File.ReadAllLines(path, Utf8NoBom);
            if (current.Length > 0)
            {
                current[0] = SerializeHeader(id, createdAt, marker.FromCwd);
                AtomicFile.WriteAllText(path, string.Join("\n", current) + "\n", Utf8NoBom);
            }
            File.Delete(markerPath);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            // Leave the marker in place for the next open; never turn a recovery issue into
            // a startup failure.
        }
    }

    public IReadOnlyList<SessionSummary> ListSessions(bool includeArchived = false)
    {
        var summaries = new List<SessionSummary>();
        foreach (var workspaceDir in Directory.EnumerateDirectories(Root))
        {
            foreach (var sessionDir in Directory.EnumerateDirectories(workspaceDir))
            {
                var path = Path.Combine(sessionDir, SessionFileName);
                if (!File.Exists(path)) continue;
                var archived = File.Exists(Path.Combine(sessionDir, "archived"));
                if (archived && !includeArchived) continue;
                try
                {
                    summaries.Add(ReadSummary(path, archived));
                }
                catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException)
                {
                    continue;
                }
            }
        }
        return [.. summaries.OrderByDescending(s => s.UpdatedAt)];
    }

    public void RenameSession(string id, string title)
    {
        var session = OpenSession(id) ?? throw new HarnessError("session_not_found", $"Session '{id}' not found.");
        session.Append(SessionEventTypes.Rename, new { title });
    }

    public void DeleteSession(string id)
    {
        var dir = FindSessionDirectory(id) ?? throw new HarnessError("session_not_found", $"Session '{id}' not found.");
        Directory.Delete(dir, true);
    }

    public void ArchiveSession(string id, bool archived = true)
    {
        var dir = FindSessionDirectory(id) ?? throw new HarnessError("session_not_found", $"Session '{id}' not found.");
        var marker = Path.Combine(dir, "archived");
        if (archived) File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
        else if (File.Exists(marker)) File.Delete(marker);
    }

    private SessionSummary ReadSummary(string path, bool archived)
    {
        string? id = null, cwd = null, title = null;
        DateTimeOffset createdAt = default, updatedAt = default;
        var lines = ReadLines(path);
        for (var i = 0; i < lines.Count; i++)
        {
            var content = LineContent(lines[i].Bytes);
            if (string.IsNullOrWhiteSpace(content)) continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(content);
            }
            catch (JsonException) when (i == lines.Count - 1)
            {
                break;
            }
            using (doc)
            {
                var root = doc.RootElement;
                var type = root.GetProperty("type").GetString();
                if (type == "session")
                {
                    id = root.GetProperty("id").GetString();
                    cwd = root.GetProperty("cwd").GetString();
                    createdAt = root.GetProperty("createdAt").GetDateTimeOffset();
                    updatedAt = createdAt;
                }
                else
                {
                    if (root.TryGetProperty("time", out var time)) updatedAt = time.GetDateTimeOffset();
                    if (type == SessionEventTypes.UserMessage && title is null &&
                        root.TryGetProperty("data", out var userData) &&
                        !(userData.TryGetProperty("source", out var src) && Core.Session.IsNoticeSource(src.GetString())) &&
                        Core.Session.UserMessageTitle(userData) is { } userTitle)
                        title = userTitle;
                    if (type == SessionEventTypes.Rename &&
                        root.TryGetProperty("data", out var renameData) &&
                        renameData.TryGetProperty("title", out var renameTitle))
                        title = renameTitle.GetString();
                }
            }
        }
        return new SessionSummary(id ?? "", title, cwd ?? "", createdAt, updatedAt, archived);
    }

    private void CloseInterruptedTurn(Core.Session session)
    {
        var events = session.Events;
        var lastTurnStart = events.LastOrDefault(e => e.Type == SessionEventTypes.TurnStart);
        if (lastTurnStart is null) return;
        var hasTurnEnd = events.Any(e => e.Seq > lastTurnStart.Seq && e.Type == SessionEventTypes.TurnEnd);
        if (hasTurnEnd) return;

        var turnId = lastTurnStart.Data.GetProperty("turnId").GetString();
        var answered = events
            .Where(e => e.Seq > lastTurnStart.Seq && e.Type == SessionEventTypes.ToolResult)
            .Select(e => e.Data.GetProperty("toolCallId").GetString())
            .ToHashSet();
        foreach (var evt in events.Where(e => e.Seq > lastTurnStart.Seq && e.Type == SessionEventTypes.ToolCall))
        {
            var toolCallId = evt.Data.GetProperty("toolCallId").GetString()!;
            if (answered.Contains(toolCallId)) continue;
            session.Append(SessionEventTypes.ToolResult,
                new ToolResultData(toolCallId, "Error: Tool call interrupted by host restart.", true, "interrupted"));
        }
        var lastStep = events.LastOrDefault(e => e.Seq > lastTurnStart.Seq && e.Type == SessionEventTypes.StepStart);
        var stepIndex = lastStep?.Data.GetProperty("stepIndex").GetInt32() ?? 0;
        session.Append(SessionEventTypes.StepEnd, new { turnId, stepIndex });
        session.Append(SessionEventTypes.TurnEnd, new { turnId, stopReason = "interrupted" });
    }

    private sealed record JsonLine(byte[] Bytes, long Start);

    private static List<JsonLine> ReadLines(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var lines = new List<JsonLine>();
        long start = 0;
        while (start < bytes.Length)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', (int)start);
            var end = newline < 0 ? bytes.Length : newline;
            lines.Add(new JsonLine(bytes[(int)start..end], start));
            if (newline < 0) break;
            start = newline + 1;
        }
        return lines;
    }

    private static string LineContent(byte[] bytes)
    {
        ReadOnlySpan<byte> content = bytes;
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF)
            content = content[3..];
        return Encoding.UTF8.GetString(content);
    }

    private static void Truncate(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        stream.SetLength(length);
        stream.Flush(flushToDisk: true);
    }

    private void AttachPersistence(Core.Session session)
    {
        var gate = new object();
        session.EventAppended += evt =>
        {
            // Ignorable events are rebuildable per-step noise (runtime context): keep them in
            // memory for the live transcript, never on disk (see Session.Append).
            if (evt.Ignorable) return;
            // Resolve lazily: MoveSession can change Cwd, and subsequent events must land in
            // the NEW workspace directory instead of a captured stale path.
            var path = Path.Combine(SessionDirectory(session.Cwd, session.Id), SessionFileName);
            var line = JsonSerializer.Serialize(evt, Core.Session.JsonOptions) + "\n";
            try
            {
                lock (gate) File.AppendAllText(path, line, Utf8NoBom);
                _persistenceBroken.TryRemove(session.Id, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
            {
                // A disk/lock failure must NOT propagate through Session.Append into the
                // agent loop: the event is already in memory and the turn would be lost with
                // no turn/end and no error card. Report once, then keep trying on later events.
                if (_persistenceBroken.TryAdd(session.Id, 0))
                    PersistenceFailed?.Invoke(session.Id, ex.Message);
            }
        };
    }

    private string SessionDirectory(string cwd, string id)
    {
        // Sessions written by older builds live under the legacy (collision-prone) slug.
        // Keep reading them there; only genuinely new sessions use the hashed slug.
        var legacy = Path.Combine(Root, WorkspacePath.LegacySlug(cwd), EscapeSegment(id));
        if (Directory.Exists(legacy)) return legacy;
        return Path.Combine(Root, WorkspacePath.Slug(cwd), EscapeSegment(id));
    }

    private string? FindSessionDirectory(string id)
    {
        var escaped = EscapeSegment(id);
        foreach (var workspaceDir in Directory.EnumerateDirectories(Root))
        {
            var candidate = Path.Combine(workspaceDir, escaped);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string EscapeSegment(string value)
    {
        var slug = new StringBuilder();
        foreach (var ch in value)
            slug.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '-');
        return slug.ToString();
    }
}
