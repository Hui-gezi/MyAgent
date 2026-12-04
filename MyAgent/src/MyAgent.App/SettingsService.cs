using System.Text.Json;
using System.Text.Json.Serialization;
using MyAgent.Core;

namespace MyAgent.App;

public sealed class ProviderProfile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "";

    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = "";

    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = "";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("modelCatalog")]
    public List<string> ModelCatalog { get; set; } = [];

    [JsonPropertyName("thinking")]
    public bool Thinking { get; set; } = true;

    [JsonPropertyName("contextWindow")]
    public int ContextWindow { get; set; } = 1_048_576;

    [JsonPropertyName("maxOutputTokens")]
    public int MaxOutputTokens { get; set; } = 8192;

    [JsonPropertyName("effort")]
    public string Effort { get; set; } = "high";
}

public sealed class HarnessSettings
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "mock";

    [JsonPropertyName("enabledProviders")]
    public List<string> EnabledProviders { get; set; } = [];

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

    [JsonPropertyName("providerProfiles")]
    public Dictionary<string, ProviderProfile> ProviderProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>静态指令与记忆是两条独立轨道，各自可关。
    /// 全局静态指令 = ~/.myagent/AGENTS.md；项目静态指令 = 工作区 AGENTS.md / CLAUDE.md / AGENTS.local.md；
    /// 记忆 = memory/ 下的 MEMORY.md 索引 + 主题文件（机器维护）。</summary>
    [JsonPropertyName("globalInstructionsEnabled")]
    public bool GlobalInstructionsEnabled { get; set; } = true;

    [JsonPropertyName("projectInstructionsEnabled")]
    public bool ProjectInstructionsEnabled { get; set; } = true;

    /// <summary>记忆总开关（兼容旧配置）。有效状态 = MemoryEnabled &amp;&amp; 对应的分开关。</summary>
    [JsonPropertyName("memoryEnabled")]
    public bool MemoryEnabled { get; set; } = true;

    /// <summary>全局记忆独立开关：只影响 ~/.myagent/memory/，关掉后其他项目记忆照常。</summary>
    [JsonPropertyName("globalMemoryEnabled")]
    public bool GlobalMemoryEnabled { get; set; } = true;

    /// <summary>项目记忆独立开关：只影响 &lt;dataHome&gt;/memory/&lt;工作区&gt;/。</summary>
    [JsonPropertyName("projectMemoryEnabled")]
    public bool ProjectMemoryEnabled { get; set; } = true;

    public bool IsGlobalMemoryEnabled => MemoryEnabled && GlobalMemoryEnabled;
    public bool IsProjectMemoryEnabled => MemoryEnabled && ProjectMemoryEnabled;

    public string ActiveProtocol =>
        GetProviderProfile(Provider)?.Protocol is { Length: > 0 } protocol
            ? protocol
            : HarnessSettings.ProtocolForProvider(Provider);

    public string ActiveName =>
        GetProviderProfile(Provider)?.Name is { Length: > 0 } name
            ? name
            : HarnessSettings.DefaultProviderName(ActiveProtocol);

    public ProviderProfile? GetProviderProfile(string provider)
    {
        var normalized = NormalizeProviderName(provider);
        return ProviderProfiles.TryGetValue(normalized, out var profile) ? profile : null;
    }

    internal void RememberCurrentProvider()
    {
        var provider = NormalizeProviderName(Provider);
        Provider = provider;
        var profile = GetProviderProfile(provider);
        if (profile is null)
        {
            profile = new ProviderProfile();
            ProviderProfiles[provider] = profile;
        }
        if (string.IsNullOrWhiteSpace(profile.Protocol))
            profile.Protocol = ProtocolForProvider(provider);
        if (string.IsNullOrWhiteSpace(profile.Name))
            profile.Name = DefaultProviderName(profile.Protocol);
        profile.ApiKey = ApiKey;
        profile.BaseUrl = BaseUrl;
        profile.Model = Model;
        profile.ModelCatalog = ModelCatalog is { } catalog ? [.. catalog] : [];
        profile.Thinking = Thinking;
        profile.ContextWindow = ContextWindow;
        profile.MaxOutputTokens = MaxOutputTokens;
        profile.Effort = Effort;
    }

    internal void RestoreProvider(string provider)
    {
        var normalized = NormalizeProviderName(provider);
        var profile = GetProviderProfile(normalized)
            ?? throw new HarnessError("provider_not_found", $"服务商配置 '{normalized}' 不存在。");
        Provider = normalized;
        ApiKey = profile.ApiKey ?? "";
        BaseUrl = profile.BaseUrl ?? "";
        Model = string.IsNullOrEmpty(profile.Model) ? DefaultModel(profile.Protocol) : profile.Model;
        ModelCatalog = profile.ModelCatalog is { } catalog ? [.. catalog] : [];
        ModelCatalogProvider = normalized;
        Thinking = profile.Thinking;
        ContextWindow = profile.ContextWindow;
        MaxOutputTokens = profile.MaxOutputTokens;
        Effort = profile.Effort;
    }

    internal static string NormalizeProviderName(string? provider) =>
        string.IsNullOrWhiteSpace(provider) ? "mock" : provider == "deepseek" ? "anthropic" : provider;

    internal static string ProtocolForProvider(string provider) => provider switch
    {
        "mock" => "mock",
        "anthropic" => "anthropic",
        _ => "openai-compat",
    };

    internal static string DefaultProviderName(string protocol) => protocol switch
    {
        "mock" => "Mock（无 Key 演示）",
        "anthropic" => "Anthropic 协议",
        _ => "OpenAI 兼容",
    };

    public static bool IsSupportedProtocol(string? protocol) =>
        protocol is "mock" or "anthropic" or "openai-compat";

    internal static string DefaultModel(string protocol) => protocol switch
    {
        "mock" => "mock",
        "openai-compat" => "deepseek-chat",
        _ => MyAgent.Llm.ModelIds.Flash,
    };

    // ---- permission & sandbox (mirrors dsh-permission-presets / dsh-sandbox-policy settings) ----

    /// <summary>Preset pinned into a newly created session (workspace-write / danger-full-access).</summary>
    [JsonPropertyName("permissionPreset")]
    public string PermissionPreset { get; set; } = "workspace-write";

    /// <summary>Whether permissionPreset was explicitly stored; an absent value is inferred from the independent defaults.</summary>
    [JsonIgnore]
    public bool PermissionPresetConfigured { get; set; }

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
    private bool _loadBlocked;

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

    /// <summary>Non-null when settings.json could not be parsed; the original is quarantined
    /// (or, if that failed, protected from being overwritten by Update).</summary>
    public string? LoadWarning { get; private set; }

    public event Action? Changed;

    public SettingsService(string home)
    {
        _path = Path.Combine(home, "settings.json");
        Current = Load();
    }

    private HarnessSettings Load()
    {
        HarnessSettings settings;
        var json = File.Exists(_path) ? File.ReadAllText(_path) : null;
        try
        {
            settings = json is null
                ? new HarnessSettings()
                : JsonSerializer.Deserialize<HarnessSettings>(json) ?? new HarnessSettings();
            if (json is not null)
            {
                using var document = JsonDocument.Parse(json);
                settings.PermissionPresetConfigured = document.RootElement.TryGetProperty(
                    "permissionPreset", out _);
            }
        }
        catch (JsonException ex)
        {
            QuarantineCorrupt(ex);
            settings = new HarnessSettings();
        }

        settings.Provider = HarnessSettings.NormalizeProviderName(settings.Provider);
        settings.ApiKey ??= "";
        settings.BaseUrl ??= "";
        settings.Model ??= HarnessSettings.DefaultModel(
            HarnessSettings.ProtocolForProvider(settings.Provider));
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
        settings.ProviderProfiles = NormalizeProfiles(settings.ProviderProfiles);
        settings.RememberCurrentProvider();
        settings.EnabledProviders = NormalizeEnabledProviders(
            settings.ProviderProfiles, settings.EnabledProviders, settings.Provider);
        if (!settings.EnabledProviders.Contains(settings.Provider, StringComparer.OrdinalIgnoreCase))
            settings.RestoreProvider(settings.EnabledProviders[0]);
        return settings;
    }

    /// <summary>
    /// Never silently replace an unreadable settings file with defaults: move it aside so the
    /// user's API keys/MCP config survive, and surface the fact. If even the move fails, block
    /// writes rather than letting a later Update overwrite the only remaining copy.
    /// </summary>
    private void QuarantineCorrupt(Exception parseError)
    {
        var directory = Path.GetDirectoryName(_path);
        var destination = Path.Combine(directory ?? ".",
            $"settings.corrupt-{DateTimeOffset.UtcNow.Ticks}-{Guid.NewGuid():N}.json");
        try
        {
            File.Move(_path, destination);
            LoadWarning = $"settings.json 无法解析（{parseError.Message}），原文件已隔离到 {destination}；本次使用默认配置。";
        }
        catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _loadBlocked = true;
            LoadWarning = $"settings.json 无法解析且无法隔离原文件（{moveError.Message}）；为防止覆盖原文件，设置保存已暂停。";
        }
    }

    private static Dictionary<string, ProviderProfile> NormalizeProfiles(
        Dictionary<string, ProviderProfile>? profiles, bool strict = false)
    {
        var normalized = new Dictionary<string, ProviderProfile>(StringComparer.OrdinalIgnoreCase);
        if (profiles is null)
        {
            if (strict) throw new HarnessError("settings_invalid", "至少需要保留一个服务商配置。");
            return normalized;
        }
        foreach (var pair in profiles.OrderBy(p => p.Key == HarnessSettings.NormalizeProviderName(p.Key) ? 0 : 1))
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
            {
                if (strict) throw new HarnessError("settings_invalid", "服务商配置 ID 和内容不能为空。");
                continue;
            }
            var provider = HarnessSettings.NormalizeProviderName(pair.Key);
            if (normalized.ContainsKey(provider)) continue;
            var profile = pair.Value;
            var inferredProtocol = HarnessSettings.ProtocolForProvider(provider);
            if (!HarnessSettings.IsSupportedProtocol(profile.Protocol))
            {
                if (strict && !string.IsNullOrWhiteSpace(profile.Protocol))
                    throw new HarnessError("settings_invalid", $"服务商配置 '{provider}' 的协议不受支持。");
                profile.Protocol = inferredProtocol;
            }
            profile.Name = string.IsNullOrWhiteSpace(profile.Name)
                ? HarnessSettings.DefaultProviderName(profile.Protocol)
                : profile.Name.Trim();
            profile.ApiKey ??= "";
            profile.BaseUrl ??= "";
            profile.Model = string.IsNullOrWhiteSpace(profile.Model)
                ? HarnessSettings.DefaultModel(profile.Protocol)
                : profile.Model.Trim();
            profile.ModelCatalog ??= [];
            profile.ModelCatalog = profile.ModelCatalog
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Select(model => model.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            profile.Effort = string.IsNullOrWhiteSpace(profile.Effort) ? "high" : profile.Effort;
            if (profile.ContextWindow < 8_192 || profile.MaxOutputTokens < 256)
            {
                if (strict)
                    throw new HarnessError("settings_invalid", $"服务商配置 '{provider}' 的上下文或输出上限不合法。");
                profile.ContextWindow = profile.ContextWindow < 8_192 ? 1_048_576 : profile.ContextWindow;
                profile.MaxOutputTokens = profile.MaxOutputTokens < 256 ? 8_192 : profile.MaxOutputTokens;
            }
            normalized.Add(provider, profile);
        }
        if (normalized.Count == 0 && strict)
            throw new HarnessError("settings_invalid", "不能删除最后一个服务商配置。");
        return normalized;
    }

    private static List<string> NormalizeEnabledProviders(
        IReadOnlyDictionary<string, ProviderProfile> profiles,
        IEnumerable<string>? enabledProviders,
        string selectedProvider)
    {
        var normalized = new List<string>();
        if (enabledProviders is not null)
        {
            foreach (var provider in enabledProviders)
            {
                var id = HarnessSettings.NormalizeProviderName(provider);
                if (profiles.ContainsKey(id) && !normalized.Contains(id, StringComparer.OrdinalIgnoreCase))
                    normalized.Add(id);
            }
        }
        var selected = HarnessSettings.NormalizeProviderName(selectedProvider);
        if (normalized.Count == 0 && profiles.ContainsKey(selected)) normalized.Add(selected);
        if (normalized.Count == 0 && profiles.Count > 0) normalized.Add(profiles.Keys.First());
        return normalized;
    }

    public HarnessSettings Update(JsonElement patch)
    {
        lock (_gate)
        {
            if (_loadBlocked)
                throw new HarnessError("settings_storage_unavailable",
                    LoadWarning ?? "settings.json 无法安全读取，设置保存已暂停。");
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
            catch (JsonException ex)
            {
                throw new HarnessError("settings_invalid", $"settings JSON 不合法：{ex.Message}");
            }
            catch (FormatException ex)
            {
                throw new HarnessError("settings_invalid", $"settings 字段格式不合法：{ex.Message}");
            }
            // Publish memory only after the atomic disk swap succeeds.
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
            Current = updated;
        }
        Changed?.Invoke();
        return Current;
    }

    private static void ApplyPatch(JsonElement patch, HarnessSettings updated)
    {
        string? requestedProvider = null;
        List<string>? requestedEnabledProviders = null;
        var profilesChanged = false;
        var legacyProviderCreated = false;
        if (patch.TryGetProperty("providerProfiles", out var profilesValue))
        {
            updated.ProviderProfiles = NormalizeProfiles(
                JsonSerializer.Deserialize<Dictionary<string, ProviderProfile>>(profilesValue.GetRawText()), strict: true);
            profilesChanged = true;
        }
        if (patch.TryGetProperty("provider", out var providerValue))
            requestedProvider = HarnessSettings.NormalizeProviderName(providerValue.GetString());

        foreach (var property in patch.EnumerateObject())
        {
            switch (property.Name)
            {
                case "provider": break;
                case "enabledProviders":
                    requestedEnabledProviders = property.Value.EnumerateArray()
                        .Select(v => v.GetString() ?? "")
                        .ToList();
                    break;
                case "providerProfiles": break;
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
                case "permissionPreset":
                    updated.PermissionPreset = property.Value.GetString() ?? updated.PermissionPreset;
                    updated.PermissionPresetConfigured = true;
                    break;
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
                case "globalInstructionsEnabled":
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updated.GlobalInstructionsEnabled = property.Value.GetBoolean();
                    break;
                case "projectInstructionsEnabled":
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updated.ProjectInstructionsEnabled = property.Value.GetBoolean();
                    break;
                case "memoryEnabled":
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updated.MemoryEnabled = property.Value.GetBoolean();
                    break;
                case "globalMemoryEnabled":
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updated.GlobalMemoryEnabled = property.Value.GetBoolean();
                    break;
                case "projectMemoryEnabled":
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        updated.ProjectMemoryEnabled = property.Value.GetBoolean();
                    break;
            }
        }
        if (requestedProvider is not null)
        {
            if (!profilesChanged && updated.GetProviderProfile(requestedProvider) is null &&
                requestedProvider is "mock" or "anthropic" or "openai-compat")
            {
                updated.ProviderProfiles[requestedProvider] = new ProviderProfile
                {
                    Name = HarnessSettings.DefaultProviderName(HarnessSettings.ProtocolForProvider(requestedProvider)),
                    Protocol = HarnessSettings.ProtocolForProvider(requestedProvider),
                    Model = HarnessSettings.DefaultModel(HarnessSettings.ProtocolForProvider(requestedProvider)),
                };
                legacyProviderCreated = true;
            }
            updated.Provider = requestedProvider;
            if (!legacyProviderCreated)
                updated.RestoreProvider(requestedProvider);
        }
        else if (profilesChanged)
        {
            if (updated.GetProviderProfile(updated.Provider) is null)
            {
                var fallback = updated.ProviderProfiles.ContainsKey("mock") ? "mock" : updated.ProviderProfiles.Keys.First();
                updated.RestoreProvider(fallback);
            }
            else
            {
                updated.RestoreProvider(updated.Provider);
            }
        }
        var enabledProviders = requestedEnabledProviders is null
            ? updated.EnabledProviders
            : requestedEnabledProviders;
        if (requestedProvider is not null)
        {
            enabledProviders = enabledProviders.Append(requestedProvider).ToList();
        }
        updated.EnabledProviders = NormalizeEnabledProviders(
            updated.ProviderProfiles, enabledProviders, updated.Provider);
        if (!updated.EnabledProviders.Contains(updated.Provider, StringComparer.OrdinalIgnoreCase))
            updated.RestoreProvider(updated.EnabledProviders[0]);
        updated.RememberCurrentProvider();
    }
}
