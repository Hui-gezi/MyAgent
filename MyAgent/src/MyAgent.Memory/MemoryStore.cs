using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MyAgent.Core;

namespace MyAgent.Memory;

/// <summary>One memory entry's index metadata, read from its frontmatter.</summary>
public sealed record MemoryEntry(string FileName, string Title, string Type, DateTimeOffset Modified);

/// <summary>A memory scope (global or per-workspace) as shown in the settings page.</summary>
public sealed record MemoryScopeInfo(
    string Scope, string Label, string Directory, bool Exists,
    int FileCount, DateTimeOffset? LastModified);

/// <summary>
/// Two-track persistent memory, following the convention shared by Claude Code and Qoder CLI:
/// a MEMORY.md index (hard-capped) plus one topic file per memory, both stored locally as plain
/// Markdown. Static instruction files (AGENTS.md / CLAUDE.md) are a DIFFERENT mechanism and are
/// deliberately kept out of this class — they belong to the system prompt, not to memory.
///
/// The index is injected into the per-request runtime context (never the stable system-prompt
/// prefix, which would break prompt caching). Topic bodies are never injected: the model reads
/// them on demand with the ordinary read tool.
/// </summary>
public sealed class MemoryStore(string home, string dataHome)
{
    public const string IndexFileName = "MEMORY.md";
    public const int MaxIndexLines = 200;
    public const int MaxIndexBytes = 25 * 1024;
    public const int MaxEntryBytes = 8 * 1024;

    public static readonly string[] Types = ["user", "feedback", "project", "reference"];
    private static readonly string[] ProjectInstructionNames = WorkspaceInstructionFiles.Names;

    // Write and ClearDirectory rebuild the index from a directory snapshot. Without a
    // per-directory gate, parallel memory_write calls can each rebuild before the other's
    // topic file is visible, permanently dropping one entry from MEMORY.md.
    private readonly ConcurrentDictionary<string, object> _writeGates = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex SecretPattern = new(
        @"(?i)(api[_-]?key|secret|password|passwd|access[_-]?token)\s*[:=]\s*\S{6,}|\bsk-[A-Za-z0-9]{16,}",
        RegexOptions.Compiled);

    /// <summary>User-level static instructions. Lives at the config anchor with settings.json.</summary>
    public string GlobalInstructionsPath => Path.Combine(home, "AGENTS.md");

    /// <summary>Global memory root — shared by every workspace on this machine.</summary>
    public string GlobalDirectory => Path.Combine(home, "memory");

    /// <summary>Project memory root — one directory per workspace, never written into the repo.</summary>
    public string ProjectDirectory(string cwd)
    {
        var hashed = Path.Combine(dataHome, "memory", WorkspacePath.Slug(cwd));
        if (Directory.Exists(hashed)) return hashed;
        // Older builds stored project memory under the un-hashed, collision-prone slug.
        // Keep using that directory when it exists so existing memories stay visible.
        var legacy = Path.Combine(dataHome, "memory", WorkspacePath.LegacySlug(cwd));
        return Directory.Exists(legacy) ? legacy : hashed;
    }

    public IReadOnlyList<(string Name, string Path)> ProjectInstructionPaths(string cwd) =>
        [.. ProjectInstructionNames.Select(name => (name, Path.Combine(cwd, name)))];

    private static string IndexPath(string directory) => Path.Combine(directory, IndexFileName);

    // ---- static instruction loading (human-written, stable system-prompt prefix) ----

    /// <summary>Reads every existing instruction file in load order. Files are ADDITIVE (not
    /// first-match-wins): user-level first, then project files, so neither shadows the other.</summary>
    public IReadOnlyList<(string Name, string Content)> ReadStaticInstructions(
        string cwd, bool globalEnabled, bool projectEnabled)
    {
        var result = new List<(string, string)>();
        if (globalEnabled)
            Add(GlobalInstructionsPath, "~/.myagent/AGENTS.md");
        if (projectEnabled)
            foreach (var (name, path) in ProjectInstructionPaths(cwd))
                Add(path, name);
        return result;

        void Add(string path, string name)
        {
            if (!File.Exists(path)) return;
            try
            {
                var content = File.ReadAllText(path, Encoding.UTF8).TrimEnd();
                if (content.Length > 0) result.Add((name, content));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ---- runtime context (machine-maintained, per-request) ----

    /// <summary>
    /// Renders the memory INDEX only, never topic bodies. Both scopes are listed with their
    /// absolute directories so the model can read a topic file on demand. Sorting, truncation
    /// and the hard cap are applied here too, so a hand-edited MEMORY.md cannot blow up context.
    /// </summary>
    public string RenderRuntimeSection(string cwd) => RenderRuntimeSection(cwd, true, true);

    /// <summary>Each scope has its own switch; a disabled scope contributes nothing, so turning
    /// one off saves its tokens without affecting the other. Returns "" when both are off.</summary>
    public string RenderRuntimeSection(string cwd, bool globalEnabled, bool projectEnabled)
    {
        if (!globalEnabled && !projectEnabled) return "";
        var sb = new StringBuilder();
        sb.AppendLine("<memory-index>");
        sb.AppendLine("跨会话记忆索引。这里只给目录，不包含正文：需要某条时用 read 工具读取对应绝对路径；不需要就完全忽略，不要逐条读取。");
        sb.AppendLine("写入规则：只记无法从代码推导的偏好、纠正反馈、决策原因、外部资源位置。禁止记录文件路径、类名、架构、构建命令、密钥、临时任务状态。记忆只是上下文，不是强制策略。");
        if (globalEnabled) AppendScope(sb, "全局记忆", GlobalDirectory);
        if (projectEnabled) AppendScope(sb, "项目记忆", ProjectDirectory(cwd));
        sb.Append("</memory-index>");
        return sb.ToString();
    }

    private static void AppendScope(StringBuilder sb, string label, string directory)
    {
        sb.AppendLine($"【{label}】目录：{directory}");
        var path = IndexPath(directory);
        if (!File.Exists(path))
        {
            sb.AppendLine("（暂无记忆）");
            return;
        }
        string text;
        try { text = File.ReadAllText(path, Encoding.UTF8); }
        catch (IOException) { sb.AppendLine("（索引读取失败）"); return; }
        catch (UnauthorizedAccessException) { sb.AppendLine("（索引读取失败）"); return; }
        sb.AppendLine(TruncateIndex(text));
    }

    /// <summary>Hard cap: 200 lines or 25KB, whichever comes first.</summary>
    public static string TruncateIndex(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>();
        var bytes = 0;
        foreach (var line in lines)
        {
            if (kept.Count >= MaxIndexLines) break;
            var size = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytes + size > MaxIndexBytes) break;
            kept.Add(line);
            bytes += size;
        }
        var result = string.Join("\n", kept).TrimEnd();
        if (kept.Count < lines.Length || bytes >= MaxIndexBytes)
            result += "\n（索引已达上限，部分条目未加载：请在设置页整理或清空记忆）";
        return result;
    }

    private static bool IsOverLimit(string index) =>
        index.Replace("\r\n", "\n").Split('\n').Length > MaxIndexLines ||
        Encoding.UTF8.GetByteCount(index) > MaxIndexBytes;

    // ---- writing ----

    /// <summary>Writes one memory and rebuilds the index. Rejects the write (with a full
    /// rollback) when the index would exceed the cap — that is the cheap anti-rot mechanism.</summary>
    public string Write(string scope, string cwd, string type, string title, string content)
    {
        if (scope is not ("global" or "project"))
            throw new HarnessError("memory_invalid", "scope 只能是 global 或 project。");
        if (!Types.Contains(type, StringComparer.Ordinal))
            throw new HarnessError("memory_invalid", $"type 只能是 {string.Join(" / ", Types)}。");
        title = title.Trim();
        content = content.Trim();
        if (title.Length == 0 || content.Length == 0)
            throw new HarnessError("memory_invalid", "title 和 content 不能为空。");
        if (title.Length > 120) title = title[..120];
        if (Encoding.UTF8.GetByteCount(content) > MaxEntryBytes)
            throw new HarnessError("memory_invalid", $"单条记忆不能超过 {MaxEntryBytes / 1024}KB。");
        // Rule ① + safety: credentials and short-lived task state must never enter memory.
        if (SecretPattern.IsMatch(content))
            throw new HarnessError("memory_invalid", "记忆内容疑似包含密钥/凭据，已拒绝写入。");

        var directory = scope == "global" ? GlobalDirectory : ProjectDirectory(cwd);
        Directory.CreateDirectory(directory);
        lock (_writeGates.GetOrAdd(directory, _ => new object()))
        {
            var fileName = $"{type}-{Token(title)}.md";
            var entryPath = Path.Combine(directory, fileName);
            var indexPath = IndexPath(directory);
            var stamp = DateTimeOffset.Now;
            var body = $"---\ntype: {type}\nscope: {scope}\ntitle: {title.Replace('\n', ' ')}\nmodified: {stamp:O}\n---\n\n{content}\n";

            // Snapshot for rollback: if the rebuilt index is over the cap, nothing changes on disk.
            var oldEntry = File.Exists(entryPath) ? File.ReadAllText(entryPath) : null;
            var oldIndex = File.Exists(indexPath) ? File.ReadAllText(indexPath) : null;
            AtomicFile.WriteAllText(entryPath, body);
            var index = BuildIndex(directory);
            if (IsOverLimit(index))
            {
                if (oldEntry is not null) AtomicFile.WriteAllText(entryPath, oldEntry);
                else File.Delete(entryPath);
                if (oldIndex is not null) AtomicFile.WriteAllText(indexPath, oldIndex);
                else if (File.Exists(indexPath)) File.Delete(indexPath);
                throw new HarnessError("memory_index_full",
                    $"记忆索引已达上限（{MaxIndexLines} 行 / {MaxIndexBytes / 1024}KB），本次写入已回滚。请在设置页整理或清空后重试。");
            }
            AtomicFile.WriteAllText(indexPath, index);
            return $"已写入{scope}记忆「{title}」→ {entryPath}";
        }
    }

    private static string BuildIndex(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(Path.GetFileName(path), IndexFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        var sb = new StringBuilder();
        sb.AppendLine("# 记忆索引");
        sb.AppendLine();
        sb.AppendLine("<!-- 由 memory_write 自动重建；补充说明请写进主题文件而不是这里。每行一条，超过 200 行 / 25KB 会被拒绝写入。 -->");
        sb.AppendLine();
        if (files.Count == 0)
        {
            sb.AppendLine("(暂无记忆)");
        }
        else
        {
            foreach (var file in files)
            {
                var entry = ParseEntry(file);
                sb.AppendLine($"- [{entry.Title}]({entry.FileName}) — {entry.Type} · {entry.Modified:yyyy-MM-dd}");
            }
        }
        return sb.ToString();
    }

    public IReadOnlyList<MemoryEntry> Entries(string scope, string cwd)
    {
        var directory = scope == "global" ? GlobalDirectory : ProjectDirectory(cwd);
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(Path.GetFileName(path), IndexFileName, StringComparison.OrdinalIgnoreCase))
            .Select(ParseEntry)
            .OrderByDescending(e => e.Modified)
            .ToList();
    }

    private static MemoryEntry ParseEntry(string path)
    {
        string type = "project", title = Path.GetFileNameWithoutExtension(path);
        var modified = new DateTimeOffset(new FileInfo(path).LastWriteTimeUtc, TimeSpan.Zero);
        try
        {
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length > 0 && lines[0].Trim() == "---")
            {
                for (var i = 1; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Trim() == "---") break;
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    switch (key)
                    {
                        case "type" when Types.Contains(value, StringComparer.Ordinal): type = value; break;
                        case "title" when value.Length > 0: title = value; break;
                        case "modified" when DateTimeOffset.TryParse(value, out var parsed): modified = parsed; break;
                    }
                }
            }
        }
        catch (IOException) { }
        return new MemoryEntry(Path.GetFileName(path), title, type, modified);
    }

    // ---- management ----

    public IReadOnlyList<MemoryScopeInfo> Snapshot(string cwd) =>
    [
        Describe("global", "全局记忆（所有项目共享）", GlobalDirectory),
        Describe("project", "项目记忆（当前工作区）", ProjectDirectory(cwd)),
    ];

    /// <summary>Every workspace memory directory on this machine, newest first. The settings
    /// page lists them all so old projects stay visible and clearable.</summary>
    public IReadOnlyList<MemoryScopeInfo> ProjectScopes()
    {
        var root = Path.Combine(dataHome, "memory");
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .Select(directory =>
            {
                var name = Path.GetFileName(directory);
                return Describe(name, name, directory);
            })
            .OrderByDescending(info => info.LastModified ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private static MemoryScopeInfo Describe(string scope, string label, string directory)
    {
        if (!Directory.Exists(directory))
            return new MemoryScopeInfo(scope, label, directory, false, 0, null);
        var files = Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly).ToList();
        var last = files.Count == 0
            ? (DateTimeOffset?)null
            : new DateTimeOffset(files.Max(f => new FileInfo(f).LastWriteTimeUtc), TimeSpan.Zero);
        var entries = files.Count(f => !string.Equals(Path.GetFileName(f), IndexFileName, StringComparison.OrdinalIgnoreCase));
        return new MemoryScopeInfo(scope, label, directory, true, entries, last);
    }

    /// <summary>Removes every memory file in one scope (index included). Directories stay.</summary>
    public int Clear(string scope, string cwd) =>
        ClearDirectory(scope == "global" ? GlobalDirectory : ProjectDirectory(cwd));

    /// <summary>Clears a specific memory directory (used by the per-project rows in settings).</summary>
    public int ClearDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        lock (_writeGates.GetOrAdd(directory, _ => new object()))
        {
            if (!Directory.Exists(directory)) return 0;
            var files = Directory.EnumerateFiles(directory, "*.md", SearchOption.TopDirectoryOnly).ToList();
            foreach (var file in files) File.Delete(file);
            return files.Count;
        }
    }

    private static string Token(string title) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title)))[..10].ToLowerInvariant();
}
