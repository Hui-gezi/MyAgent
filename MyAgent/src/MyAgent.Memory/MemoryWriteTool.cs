using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Memory;

/// <summary>
/// Explicit, user-directed memory write. This is NOT automatic extraction: nothing is written
/// unless the user asks ("记住这个") or edits the Markdown files by hand. Automatic extraction
/// at turn boundaries is a separate, later phase.
/// </summary>
public sealed class MemoryWriteTool(MemoryStore store, Func<string> resolveCwd, Func<string, bool> isScopeEnabled) : ITool
{
    public string Name => "memory_write";

    public string Description =>
        "Save a durable fact for future conversations. ONLY record things that cannot be derived " +
        "from the code or repository: user preferences (type=user), corrections to how the agent " +
        "should work (feedback), project background / reasons behind a decision (project), or " +
        "locations of external resources (reference). " +
        "NEVER record file paths, class names, architecture, build/test commands, API keys, " +
        "credentials, secrets, or short-lived task state — those are either readable from the " +
        "repo or will go stale. Memory is context, not an enforced policy: to actually block an " +
        "action use the permission/sandbox settings. " +
        "SCOPE RULE: use scope=global for communication style, personal habits, and preferences " +
        "that should hold in every project (types user/feedback); use scope=project for decisions, " +
        "gotchas, conventions, and references tied to this workspace. " +
        "If the user's wording does not make the scope clear, ASK which scope to use before writing — " +
        "do not guess. The user may say '记住（全局）…' or '记住（本项目）…' to be explicit. " +
        "A scope disabled in settings cannot be written to.";

    public JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            scope = new { type = "string", @enum = new[] { "global", "project" }, description = "global (all projects) or project (this workspace)" },
            type = new { type = "string", @enum = new[] { "user", "feedback", "project", "reference" } },
            title = new { type = "string", description = "One short line for the memory index" },
            content = new { type = "string", description = "The durable fact itself, no code-derived details" },
        },
        required = new[] { "scope", "type", "title", "content" },
    });

    public string? PromptSection =>
        "Memory: use memory_write only for durable facts that cannot be derived from the code. " +
        "Read the memory index in the per-request runtime context and load a topic file with read only when relevant. " +
        "Cross-project preferences go to scope=global, workspace-specific notes to scope=project; ask when ambiguous.";

    public int PromptOrder => 1250;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        string scope, type, title, content;
        try
        {
            scope = GetString(args, "scope");
            type = GetString(args, "type");
            title = GetString(args, "title");
            content = GetString(args, "content");
        }
        catch (HarnessError ex)
        {
            return Task.FromResult(ToolResult.Error(ex.Message, ex.Code));
        }

        // Per-scope switch: turning off global memory must not block project memory writes.
        if (!isScopeEnabled(scope))
        {
            var label = scope == "global" ? "全局记忆" : "项目记忆";
            return Task.FromResult(ToolResult.Error(
                $"{label}已在设置中关闭，本次写入未执行。", "memory_disabled"));
        }

        try
        {
            var message = store.Write(scope, resolveCwd(), type, title, content);
            return Task.FromResult(new ToolResult(message));
        }
        catch (HarnessError ex)
        {
            return Task.FromResult(ToolResult.Error(ex.Message, ex.Code));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolResult.Error($"记忆写入失败：{ex.Message}", "memory_io"));
        }
    }

    private static string GetString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : throw new HarnessError("invalid_args", $"Missing required string argument '{name}'.");
}
