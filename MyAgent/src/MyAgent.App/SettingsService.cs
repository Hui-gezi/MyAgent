using System.Text.Json;
using System.Text.Json.Serialization;
using MyAgent.Core;

namespace MyAgent.App;

public sealed class HarnessSettings
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "mock";

    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = "";

    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = "";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "deepseek-flash";

    [JsonPropertyName("thinking")]
    public bool Thinking { get; set; } = true;

    /// <summary>Real context window of the configured model (tokens). Compaction and the
    /// occupancy meter use this; a wrong (too large) value makes the provider reject the
    /// request before local compaction ever fires.</summary>
    [JsonPropertyName("contextWindow")]
    public int ContextWindow { get; set; } = 1_048_576;

    /// <summary>单次回复的最大输出 tokens（thinking + 正文 + 工具调用共享此配额）。
    /// 填得过小会让长思考在正文开始前就被服务端截断（finish_reason=length）；
    /// 按所配置模型的真实输出上限填写，例如 8192 / 32768 / 65536。</summary>
    [JsonPropertyName("maxOutputTokens")]
    public int MaxOutputTokens { get; set; } = 8192;

    [JsonPropertyName("effort")]
    public string Effort { get; set; } = "high";

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "system";

    [JsonPropertyName("modelCatalog")]
    public List<string> ModelCatalog { get; set; } = [];

    [JsonPropertyName("modelCatalogProvider")]
    public string ModelCatalogProvider { get; set; } = "";

    // ---- permission & sandbox (mirrors dsh-permission-presets / dsh-sandbox-policy settings) ----

    /// <summary>Preset pinned into a newly created session (workspace-write / danger-full-access).</summary>
    [JsonPropertyName("permissionPreset")]
    public string PermissionPreset { get; set; } = "workspace-write";

    /// <summary>Deployment default file-sandbox mode beneath a session override.</summary>
    [JsonPropertyName("sandboxMode")]
    public string SandboxMode { get; set; } = "workspace-write";

    /// <summary>Extra absolute directories workspace-write may also write under (file tools only on Windows).</summary>
    [JsonPropertyName("sandboxWritableRoots")]
    public List<string> SandboxWritableRoots { get; set; } = [];

    /// <summary>Composer statistics detail: "detailed" (counts + dialogs) or "compact" (speed + cache hit only).
    /// Mirrors the harness performanceUsage chat setting (default detailed).</summary>
    [JsonPropertyName("performanceUsage")]
    public string PerformanceUsage { get; set; } = "detailed";

    /// <summary>Composer send shortcut: "enter" (Enter sends, Shift+Enter newline),
    /// "ctrl-enter" (Ctrl+Enter sends, Enter newline) or "alt-enter" (Alt+Enter sends,
    /// Enter newline). Default keeps the historical Enter-to-send behavior.</summary>
    [JsonPropertyName("sendKey")]
    public string SendKey { get; set; } = "enter";

    /// <summary>会话/定时任务/日志的数据目录。空串 = 跟随配置锚点（~/.myagent）。
    /// settings.json 本身永远住在锚点，不随此项移动；重启后生效。
    /// MYAGENT_HOME 环境变量在运行时覆盖此项（测试隔离等场景）。</summary>
    [JsonPropertyName("dataHome")]
    public string DataHome { get; set; } = "";

    /// <summary>待迁移的旧数据目录。设置页更改 dataHome 时写入（此时无会话在运行），
    /// 下次启动解析数据目录前把它的 sessions/、schedules.json、logs/ 合并进新目录，
    /// 完成后清空。旧目录文件保留不删除。</summary>
    [JsonPropertyName("dataHomeMigrateFrom")]
    public string DataHomeMigrateFrom { get; set; } = "";

    /// <summary>技能安装目录（全局技能，每个技能一个文件夹 + SKILL.md）。
    /// 空串 = 默认锚点 ~/.myagent/skills，与数据目录完全分离；重启后生效。
    /// MYAGENT_SKILLS 环境变量在运行时覆盖此项（测试隔离等场景）。</summary>
    [JsonPropertyName("skillHome")]
    public string SkillHome { get; set; } = "";

    /// <summary>待迁移的旧技能目录。设置页更改 skillHome 时写入，
    /// 下次启动把旧目录技能合并进新目录后清空。旧目录文件保留不删除。</summary>
    [JsonPropertyName("skillHomeMigrateFrom")]
    public string SkillHomeMigrateFrom { get; set; } = "";

    /// <summary>被禁用的技能名列表（只记禁用项，默认全启用）。启用/禁用即时生效。</summary>
    [JsonPropertyName("disabledSkills")]
    public List<string> DisabledSkills { get; set; } = [];

    /// <summary>全局 MCP 服务器配置（所有会话与子代理共享）。写入期校验，
    /// 差量对账：除 enabled 外任何字段变化只重建那一台连接。</summary>
    [JsonPropertyName("mcpServers")]
    public List<MyAgent.Mcp.McpServerConfig> McpServers { get; set; } = [];
}

public sealed class SettingsService
{
    private readonly string _path;
    private readonly object _gate = new();

    /// <summary>数据目录可写校验：建目录 + 试写临时文件 + 删除。
    /// 切换目录时当场调用，不可写立即报错，而不是等下次启动才发现。</summary>
    public static bool TryProbeWritable(string directory, out string? error)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public HarnessSettings Current { get; private set; }
    public event Action? Changed;

    public SettingsService(string home)
    {
        _path = Path.Combine(home, "settings.json");
        Current = Load();
    }

    private HarnessSettings Load()
    {
        HarnessSettings settings;
        try
        {
            settings = File.Exists(_path)
                ? JsonSerializer.Deserialize<HarnessSettings>(File.ReadAllText(_path)) ?? new HarnessSettings()
                : new HarnessSettings();
        }
        catch (JsonException)
        {
            settings = new HarnessSettings();
        }

        if (settings.Provider == "deepseek") settings.Provider = "anthropic";
        if (settings.ModelCatalogProvider == "deepseek") settings.ModelCatalogProvider = "anthropic";
        var envKey = Environment.GetEnvironmentVariable("MYAGENT_API_KEY");
        if (!string.IsNullOrEmpty(envKey) && string.IsNullOrEmpty(settings.ApiKey))
        {
            settings.ApiKey = envKey;
            if (settings.Provider == "mock") settings.Provider = "anthropic";
        }
        var envBase = Environment.GetEnvironmentVariable("MYAGENT_BASE_URL");
        if (!string.IsNullOrEmpty(envBase) && string.IsNullOrEmpty(settings.BaseUrl))
            settings.BaseUrl = envBase;
        return settings;
    }

    public HarnessSettings Update(JsonElement patch)
    {
        lock (_gate)
        {
            var merged = JsonSerializer.SerializeToElement(Current);
            var updated = JsonSerializer.Deserialize<HarnessSettings>(merged.GetRawText())!;
            try
            {
                ApplyPatch(patch, updated);
            }
            catch (InvalidOperationException ex)
            {
                // Wrong JSON kind for a field (e.g. a string where a bool is expected): reject
                // the whole patch instead of letting the raw CLR exception escape to the UI.
                throw new HarnessError("settings_invalid", $"settings 字段类型不合法：{ex.Message}");
            }
            catch (FormatException ex)
            {
                throw new HarnessError("settings_invalid", $"settings 字段格式不合法：{ex.Message}");
            }
            Current = updated;
            // Atomic swap: a crash mid-write must never leave settings.json empty (it holds the API key).
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
        }
        Changed?.Invoke();
        return Current;
    }

    private static void ApplyPatch(JsonElement patch, HarnessSettings updated)
    {
        foreach (var property in patch.EnumerateObject())
        {
            switch (property.Name)
            {
                case "provider": updated.Provider = property.Value.GetString() ?? updated.Provider; break;
                case "apiKey": updated.ApiKey = property.Value.GetString() ?? ""; break;
                case "baseUrl": updated.BaseUrl = property.Value.GetString() ?? ""; break;
                case "model": updated.Model = property.Value.GetString() ?? updated.Model; break;
                case "thinking": updated.Thinking = property.Value.GetBoolean(); break;
                case "contextWindow":
                    if (property.Value.TryGetInt32(out var window) && window >= 8_192)
                        updated.ContextWindow = window;
                    break;
                case "maxOutputTokens":
                    if (property.Value.TryGetInt32(out var outputTokens) && outputTokens >= 256)
                        updated.MaxOutputTokens = outputTokens;
                    break;
                case "effort": updated.Effort = property.Value.GetString() ?? updated.Effort; break;
                case "theme": updated.Theme = property.Value.GetString() ?? updated.Theme; break;
                case "modelCatalog":
                    updated.ModelCatalog = property.Value.EnumerateArray()
                        .Select(v => v.GetString() ?? "")
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;
                case "modelCatalogProvider": updated.ModelCatalogProvider = property.Value.GetString() ?? ""; break;
                case "permissionPreset": updated.PermissionPreset = property.Value.GetString() ?? updated.PermissionPreset; break;
                case "sandboxMode": updated.SandboxMode = property.Value.GetString() ?? updated.SandboxMode; break;
                case "performanceUsage":
                    var mode = property.Value.GetString();
                    if (mode is "compact" or "detailed") updated.PerformanceUsage = mode;
                    break;
                case "sendKey":
                    var sendKey = property.Value.GetString();
                    if (sendKey is "enter" or "ctrl-enter" or "alt-enter") updated.SendKey = sendKey;
                    break;
                case "dataHome":
                    // 空串合法（回到默认锚点）；非空必须是绝对路径，相对路径拒绝写入。
                    var dataHome = property.Value.GetString() ?? "";
                    if (dataHome.Length == 0 || Path.IsPathFullyQualified(dataHome))
                        updated.DataHome = dataHome.TrimEnd('\\', '/');
                    break;
                case "dataHomeMigrateFrom":
                    var migrateFrom = property.Value.GetString() ?? "";
                    if (migrateFrom.Length == 0 || Path.IsPathFullyQualified(migrateFrom))
                        updated.DataHomeMigrateFrom = migrateFrom.TrimEnd('\\', '/');
                    break;
                case "skillHome":
                    var skillHome = property.Value.GetString() ?? "";
                    if (skillHome.Length == 0 || Path.IsPathFullyQualified(skillHome))
                        updated.SkillHome = skillHome.TrimEnd('\\', '/');
                    break;
                case "skillHomeMigrateFrom":
                    var skillMigrateFrom = property.Value.GetString() ?? "";
                    if (skillMigrateFrom.Length == 0 || Path.IsPathFullyQualified(skillMigrateFrom))
                        updated.SkillHomeMigrateFrom = skillMigrateFrom.TrimEnd('\\', '/');
                    break;
                case "disabledSkills":
                    updated.DisabledSkills = property.Value.EnumerateArray()
                        .Select(v => v.GetString() ?? "")
                        .Where(s => s.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    break;
                case "sandboxWritableRoots":
                    updated.SandboxWritableRoots = property.Value.EnumerateArray()
                        .Select(v => v.GetString() ?? "")
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;
                case "mcpServers":
                    // 写入期校验（harness mcp-manager 同款）：坏配置在写入处被拒绝，绝不落盘。
                    var servers = JsonSerializer.Deserialize<List<MyAgent.Mcp.McpServerConfig>>(
                        property.Value.GetRawText()) ?? [];
                    MyAgent.Mcp.McpServerConfig.ValidateAll(servers);
                    updated.McpServers = servers;
                    break;
            }
        }
    }
}