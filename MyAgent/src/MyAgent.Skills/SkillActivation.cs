using System.Collections.Concurrent;

namespace MyAgent.Skills;

/// <summary>会话级技能激活状态：skill 工具加载技能时登记 allowed-tools 白名单，
/// 回合结束由宿主清除（避免永久锁死后续对话）。白名单只能收窄不能放权——
/// 沙箱/审批体系照常生效，这里只是额外的一道工具闸门。</summary>
public sealed class SkillActivationService
{
    private sealed record Activation(string SkillName, IReadOnlyList<string>? AllowedTools);

    private readonly ConcurrentDictionary<string, Activation> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Dictionary<string, int>> _manualInvocations =
        new(StringComparer.Ordinal);

    public void Activate(string sessionId, SkillDef skill)
    {
        _active.AddOrUpdate(sessionId,
            new Activation(skill.Name, skill.AllowedTools),
            (_, current) =>
            {
                if (current.AllowedTools is null) return current;
                if (skill.AllowedTools is null) return current;
                var allowed = current.AllowedTools
                    .Intersect(skill.AllowedTools, StringComparer.OrdinalIgnoreCase).ToList();
                return new Activation($"{current.SkillName}, {skill.Name}", allowed);
            });
    }

    public void AllowManualInvocation(string sessionId, string skillName)
    {
        var allowed = _manualInvocations.GetOrAdd(sessionId, _ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        lock (allowed) allowed[skillName] = allowed.GetValueOrDefault(skillName) + 1;
    }

    public bool ConsumeManualInvocation(string sessionId, string skillName)
    {
        if (!_manualInvocations.TryGetValue(sessionId, out var allowed)) return false;
        lock (allowed)
        {
            if (!allowed.TryGetValue(skillName, out var count) || count <= 0) return false;
            if (count == 1) allowed.Remove(skillName);
            else allowed[skillName] = count - 1;
            return true;
        }
    }

    public void Clear(string sessionId)
    {
        _active.TryRemove(sessionId, out _);
        _manualInvocations.TryRemove(sessionId, out _);
    }

    public string? ActiveSkill(string sessionId) =>
        _active.TryGetValue(sessionId, out var a) ? a.SkillName : null;

    /// <summary>工具是否被当前激活技能允许。无激活或无白名单 = 全部允许。</summary>
    public bool IsToolAllowed(string sessionId, string toolName)
    {
        if (!_active.TryGetValue(sessionId, out var a) || a.AllowedTools is null) return true;
        return a.AllowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);
    }

    public string DenyMessage(string sessionId, string toolName)
    {
        var a = _active.GetValueOrDefault(sessionId);
        var allowed = a?.AllowedTools is null ? "" : string.Join(", ", a.AllowedTools);
        return $"Tool '{toolName}' is blocked by the active skill '{a?.SkillName}'. " +
               $"This skill restricts tools to: {allowed}. Continue using only those tools.";
    }
}

/// <summary>/技能名 手动触发的展开逻辑（与 UI 解耦，便于测试）。
/// 匹配已启用技能 → 展开为明确指令；未匹配 / 被禁用 / 非行首斜杠命令 → 返回 null（原样发送）。</summary>
public static class SkillSlash
{
    /// <summary>解析消息行首的 /token（不含空白）。返回 (技能名, 补充说明) 或 null。</summary>
    public static (string Name, string Remainder)? Parse(string text)
    {
        if (string.IsNullOrEmpty(text) || text[0] != '/') return null;
        var span = text.AsSpan();
        var end = span.IndexOfAny(" \t\r\n".AsSpan());
        var name = (end < 0 ? span[1..] : span[1..end]).ToString();
        if (name.Length == 0) return null;
        var rest = end < 0 ? "" : text[(end + 1)..].Trim();
        return (name, rest);
    }

    /// <summary>尝试展开 /技能名 消息。catalog 中不存在或被禁用返回 null。</summary>
    public static string? Expand(string text, SkillCatalog catalog, IReadOnlyCollection<string> disabled)
    {
        var parsed = Parse(text);
        if (parsed is null) return null;
        var (name, rest) = parsed.Value;
        var skill = catalog.Get(name);
        if (skill is null || disabled.Contains(skill.Name, StringComparer.OrdinalIgnoreCase)) return null;
        var task = rest.Length > 0 ? $"任务：{rest}" : "没有额外任务说明：按技能指令询问用户或按技能默认流程执行。";
        return $"使用 skill 工具加载「{skill.Name}」技能的完整指令，并严格按其指令执行。{task}";
    }
}
