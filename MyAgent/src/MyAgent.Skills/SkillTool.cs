using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Skills;

/// <summary>skill 工具：按名称加载技能完整指令（渐进披露的第二级——
/// 系统提示词只常驻 name+description 目录，正文在模型判断相关时经此工具进入上下文）。
/// 附属文件不随正文返回，模型用 read 工具按返回的相对路径按需读取（第三级）。</summary>
public sealed class SkillTool(
    SkillCatalog catalog,
    SkillActivationService activation,
    Func<string, bool> isDisabled) : ITool
{
    public string Name => "skill";

    public string Description =>
        "Load the full instructions of a skill by name. Skills are reusable instruction packages; " +
        "the available skills and when to use them are listed in the system prompt. " +
        "When a task matches a skill's description, call this tool FIRST and follow the returned instructions. " +
        "The result includes the skill directory and attachment file paths — read attachments with the read tool as needed.";

    public JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "The skill name (as listed in the system prompt)" }
          },
          "required": ["name"]
        }
        """).RootElement;

    public string PromptSection =>
        "Use the skill tool to load a skill's full instructions when the task matches its description; " +
        "follow the loaded instructions before acting. Skills with allowed-tools restrict which tools you may call while active.";

    public int PromptOrder => 1250;

    /// <summary>没有任何可用的生效技能（全部禁用/未安装/冲突落选）时向模型隐藏本工具：
    /// 不占 schema/PromptSection 的上下文 Token。仍保持注册可执行——
    /// 用户 / 手动触发或设置页新建技能后无需重启即恢复可见。
    /// 仅手动技能也算可用：/ 展开后模型仍需要本工具加载正文。</summary>
    public bool IsVisible => catalog.Active.Any(s => !isDisabled(s.Name));

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var name = args.TryGetProperty("name", out var n) ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(ToolResult.Error("name is required.", "invalid_args"));
        var skill = catalog.Get(name);
        if (skill is null || skill.Suppressed)
        {
            var available = string.Join(", ", catalog.Active.Select(s => s.Name));
            return Task.FromResult(ToolResult.Error(
                $"Skill '{name}' not found. Available skills: {(available.Length > 0 ? available : "(none)")}.", "skill_not_found"));
        }
        if (isDisabled(skill.Name))
            return Task.FromResult(ToolResult.Error($"Skill '{skill.Name}' is disabled by the user.", "skill_disabled"));

        if (skill.DisableModelInvocation &&
            !activation.ConsumeManualInvocation(context.Session.Id, skill.Name))
        {
            return Task.FromResult(ToolResult.Error(
                $"Skill '{skill.Name}' can only be invoked manually with /{skill.Name}.",
                "skill_manual_only"));
        }

        activation.Activate(context.Session.Id, skill);

        var sb = new StringBuilder();
        sb.AppendLine($"# Skill: {skill.Name}");
        if (skill.Description.Length > 0) sb.AppendLine(skill.Description);
        sb.AppendLine();
        sb.AppendLine(skill.Body);
        sb.AppendLine();
        sb.AppendLine($"Skill directory: {skill.Directory}");
        var attachments = skill.Attachments;
        if (attachments.Count > 0)
        {
            sb.AppendLine("Attachment files (read with the read tool when the instructions reference them):");
            foreach (var a in attachments) sb.AppendLine($"- {Path.Combine(skill.Directory, a)}");
        }
        if (skill.AllowedTools is not null)
            sb.AppendLine($"Tool restriction active while this skill runs: only [{string.Join(", ", skill.AllowedTools)}] may be called; other tools will be rejected until the turn ends.");
        return Task.FromResult(new ToolResult(sb.ToString().TrimEnd()));
    }
}
