using System.Text.RegularExpressions;

namespace MyAgent.Skills;

/// <summary>一个已解析的技能（Claude Agent Skills 兼容）。
/// Issues 是给设置页看的警示（缺描述 / name 非法兜底 / frontmatter 无效 / 正文超 500 行建议拆分），
/// 不阻止技能加载。正文永不截断（对齐 Claude：靠渐进披露而非截断控制 Token）。</summary>
public sealed record SkillDef(
    string Name,
    string Description,
    string Directory,
    string Body,
    bool DisableModelInvocation,
    IReadOnlyList<string>? AllowedTools,
    string? ArgumentHint,
    IReadOnlyList<string> Issues,
    int BodyLines,
    bool Suppressed = false)
{
    /// <summary>附属文件（相对技能目录，仅排除根 SKILL.md；子目录里的 SKILL.md 也是附属资源）。
    /// 模型用 read 工具按需读取。</summary>
    public IReadOnlyList<string> Attachments
    {
        get
        {
            try
            {
                return [.. System.IO.Directory.EnumerateFiles(Directory, "*", System.IO.SearchOption.AllDirectories)
                    .Where(f => !string.Equals(System.IO.Path.GetRelativePath(Directory, f), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                    .Select(f => System.IO.Path.GetRelativePath(Directory, f))
                    .OrderBy(f => f, StringComparer.Ordinal)
                    .Take(200)];
            }
            catch (IOException) { return []; }
        }
    }
}

/// <summary>技能目录扫描与 SKILL.md 解析。
/// 目录形态：&lt;skillHome&gt;/&lt;folder&gt;/SKILL.md（+ 任意附属文件）。
/// frontmatter 认 Claude 字段：name / description / disable-model-invocation / allowed-tools / argument-hint；
/// 未知字段忽略（向前兼容）。解析失败兜底：文件夹名当 name、全文当正文，并记 Issue。</summary>
public sealed class SkillCatalog
{
    public const string SkillFileName = "SKILL.md";
    private static readonly Regex NamePattern = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled);

    private readonly object _gate = new();
    private Dictionary<string, SkillDef> _skills = new(StringComparer.OrdinalIgnoreCase);

    public string Directory { get; private set; }

    public SkillCatalog(string directory)
    {
        Directory = directory;
        Reload();
    }

    public IReadOnlyList<SkillDef> All
    {
        get { lock (_gate) return [.. _skills.Values.OrderBy(s => s.Name, StringComparer.Ordinal)]; }
    }

    /// <summary>生效技能（排除同名冲突落选者）。系统提示词目录、/ 补全、工具注册都用这个。</summary>
    public IReadOnlyList<SkillDef> Active
    {
        get { lock (_gate) return [.. _skills.Values.Where(s => !s.Suppressed).OrderBy(s => s.Name, StringComparer.Ordinal)]; }
    }

    public SkillDef? Get(string name)
    {
        lock (_gate) return _skills.GetValueOrDefault(name);
    }

    public void Reload() => Reload(Directory);

    public void Reload(string directory)
    {
        var found = new Dictionary<string, SkillDef>(StringComparer.OrdinalIgnoreCase);
        if (System.IO.Directory.Exists(directory))
        {
            foreach (var dir in System.IO.Directory.EnumerateDirectories(directory))
            {
                var file = Path.Combine(dir, SkillFileName);
                if (!File.Exists(file)) continue;
                SkillDef def;
                try { def = Parse(file, dir); }
                catch (IOException) { continue; }
                // 同级同名（两个文件夹声明同一 name）：取先扫描到的，后来者标记 Suppressed——
                // 仅供设置页展示警示；系统提示词目录、/ 补全、skill 工具都只认生效项。
                if (found.TryGetValue(def.Name, out var existing))
                {
                    var conflicted = def with
                    {
                        Suppressed = true,
                        Issues = [.. def.Issues, $"名称与「{Path.GetFileName(existing.Directory)}」冲突，本技能未生效"],
                    };
                    found[def.Name + "\u0000conflict:" + Path.GetFileName(dir)] = conflicted;
                    continue;
                }
                found[def.Name] = def;
            }
        }
        lock (_gate)
        {
            Directory = directory;
            _skills = found;
        }
    }

    private static SkillDef Parse(string file, string dir)
    {
        var text = File.ReadAllText(file);
        var issues = new List<string>();
        var folder = Path.GetFileName(dir);

        string? name = null, description = null, argumentHint = null;
        var disableModelInvocation = false;
        List<string>? allowedTools = null;
        var body = text;

        var (frontmatter, rest) = SplitFrontmatter(text);
        if (frontmatter is null)
        {
            if (text.TrimStart().StartsWith("---"))
                issues.Add("frontmatter 无效（未找到结束的 ---），全文按正文处理");
        }
        else
        {
            body = rest;
            string? pendingListKey = null;
            foreach (var rawLine in frontmatter.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                if (trimmed.StartsWith("- ") && pendingListKey is not null)
                {
                    if (pendingListKey == "allowed-tools")
                        (allowedTools ??= []).Add(Unquote(trimmed[2..].Trim()));
                    continue;
                }
                var colon = trimmed.IndexOf(':');
                if (colon <= 0) { pendingListKey = null; continue; }
                var key = trimmed[..colon].Trim().ToLowerInvariant();
                var value = Unquote(trimmed[(colon + 1)..].Trim());
                pendingListKey = null;
                switch (key)
                {
                    case "name": name = value; break;
                    case "description": description = value; break;
                    case "argument-hint": argumentHint = value.Length > 0 ? value : null; break;
                    case "disable-model-invocation":
                        disableModelInvocation = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "allowed-tools":
                        if (value.Length > 0)
                            allowedTools = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
                        else
                            pendingListKey = key; // YAML 列表形式，后续 "- item" 行
                        break;
                    // 未知字段忽略（向前兼容 Claude 生态的扩展字段）
                }
            }
        }

        // name 校验：小写字母/数字/连字符，≤64；非法/缺失用文件夹名净化兜底。
        if (string.IsNullOrEmpty(name) || name.Length > 64 || !NamePattern.IsMatch(name))
        {
            if (!string.IsNullOrEmpty(name))
                issues.Add($"name「{name}」不符合规范（小写字母/数字/连字符，≤64 字符），已用文件夹名代替");
            name = SanitizeName(folder);
        }
        if (string.IsNullOrEmpty(description))
            issues.Add("缺少 description，模型难以自动触发（建议写明做什么、什么时候用）");
        else if (description.Length > 1024)
            issues.Add("description 超过 1024 字符（Claude 规范上限），建议精简");

        // allowed-tools 语义：只能收窄不能放权；默认补 read（读附属文件）与 skill（加载/切换技能）。
        if (allowedTools is not null)
        {
            allowedTools = [.. allowedTools.Select(t => t.ToLowerInvariant()).Distinct()];
            if (!allowedTools.Contains("read")) allowedTools.Add("read");
            if (!allowedTools.Contains("skill")) allowedTools.Add("skill");
        }

        var bodyTrimmed = body.TrimStart('\r', '\n');
        var bodyLines = bodyTrimmed.Length == 0 ? 0 : bodyTrimmed.Split('\n').Length;
        if (bodyLines > 500)
            issues.Add($"正文 {bodyLines} 行（Claude 建议 ≤500 行），建议拆分为附属文件按需加载");

        return new SkillDef(name, description ?? "", dir, bodyTrimmed,
            disableModelInvocation, allowedTools, argumentHint, issues, bodyLines);
    }

    /// <summary>切出 frontmatter（首行 --- 到下一行 --- 之间）。无 frontmatter 返回 (null, 原文)。
    /// 定界行容忍尾随空白（"--- "），与 Claude 的宽松解析一致；"----" 等仍不算定界。</summary>
    private static (string? Frontmatter, string Body) SplitFrontmatter(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        var firstLineEnd = normalized.IndexOf('\n');
        if (firstLineEnd < 0 || normalized[..firstLineEnd].TrimEnd() != "---") return (null, text);
        var searchFrom = firstLineEnd + 1;
        while (searchFrom <= normalized.Length)
        {
            var lineEnd = normalized.IndexOf('\n', searchFrom);
            var line = lineEnd < 0 ? normalized[searchFrom..] : normalized[searchFrom..lineEnd];
            if (line.TrimEnd() == "---")
            {
                var frontmatter = normalized[(firstLineEnd + 1)..searchFrom];
                var body = lineEnd < 0 ? "" : normalized[(lineEnd + 1)..];
                return (frontmatter, body);
            }
            if (lineEnd < 0) break;
            searchFrom = lineEnd + 1;
        }
        return (null, text);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    public static string SanitizeName(string folder)
    {
        var chars = folder.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')
            .ToArray();
        var name = new string(chars).Trim('-');
        while (name.Contains("--")) name = name.Replace("--", "-");
        if (name.Length > 64) name = name[..64].TrimEnd('-');
        // 纯非 ASCII（如中文）文件夹名净化后为空：用短哈希兜底，保证不同文件夹得到不同名字，
        // 避免全部落到 "skill" 而互相冲突。
        if (name.Length == 0)
        {
            var hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(folder));
            name = "skill-" + Convert.ToHexString(hash[..3]).ToLowerInvariant();
        }
        return name;
    }

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 64 && NamePattern.IsMatch(name);
}
