using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>One configured MCP server (global, stored in settings.json).
/// Mirrors the harness mcp-manager entry shape: the whole entry is the identity —
/// any field change except <c>enabled</c> rebuilds the connection.</summary>
public sealed class McpServerConfig
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>"stdio" (local child process) or "http" (Streamable HTTP).</summary>
    [JsonPropertyName("transport")]
    public string Transport { get; set; } = "stdio";

    // ---- stdio ----
    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = [];

    [JsonPropertyName("env")]
    public Dictionary<string, string> Env { get; set; } = new();

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = "";

    // ---- http ----
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; set; } = new();

    /// <summary>Per tools/call and resource request timeout.</summary>
    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; set; } = 60;

    [JsonIgnore]
    public TimeSpan CallTimeout => TimeSpan.FromSeconds(Math.Clamp(TimeoutSeconds, 1, 3600));

    private static readonly Regex NamePattern = new("^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled);

    /// <summary>Write-time validation (mirrors the harness manager: bad entries are
    /// rejected at the write site, never persisted). Returns an error naming the field, or null.</summary>
    public string? Validate()
    {
        if (!NamePattern.IsMatch(Name))
            return $"服务器名称 '{Name}' 非法：只允许字母/数字/下划线/连字符，长度 1-32。";
        if (Transport is not ("stdio" or "http"))
            return $"服务器 '{Name}'：transport 必须是 stdio 或 http。";
        if (TimeoutSeconds < 1 || TimeoutSeconds > 3600)
            return $"服务器 '{Name}'：timeoutSeconds 必须在 1-3600 之间。";
        if (Transport == "stdio")
        {
            if (string.IsNullOrWhiteSpace(Command))
                return $"服务器 '{Name}'：stdio 传输必须填写 command。";
            if (!string.IsNullOrEmpty(Url) || Headers.Count > 0)
                return $"服务器 '{Name}'：stdio 传输不能填写 url/headers（跨传输字段）。";
            if (Cwd.Length > 0 && !Path.IsPathFullyQualified(Cwd))
                return $"服务器 '{Name}'：cwd 必须是绝对路径。";
        }
        else
        {
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return $"服务器 '{Name}'：http 传输必须填写合法的 http(s) url。";
            if (!string.IsNullOrEmpty(Command) || Args.Count > 0 || Env.Count > 0 || Cwd.Length > 0)
                return $"服务器 '{Name}'：http 传输不能填写 command/args/env/cwd（跨传输字段）。";
        }
        return null;
    }

    /// <summary>Identity comparison for reconciliation: everything except name/enabled.</summary>
    public string IdentityJson() => JsonSerializer.Serialize(new
    {
        transport = Transport,
        command = Command,
        args = Args,
        env = Env.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
        cwd = Cwd,
        url = Url,
        headers = Headers.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
        timeoutSeconds = TimeoutSeconds,
    });

    /// <summary>Validates a whole list (uniqueness + per-entry rules). Throws HarnessError on the first problem.</summary>
    public static void ValidateAll(IEnumerable<McpServerConfig> configs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var config in configs)
        {
            if (config.Validate() is { } error)
                throw new HarnessError("mcp_config_invalid", error);
            if (!seen.Add(config.Name))
                throw new HarnessError("mcp_config_invalid", $"MCP 服务器名称 '{config.Name}' 重复。");
        }
    }

    /// <summary>Parses the community import format: {"mcpServers":{name:{command,args,env,url,headers,type}}}
    /// (a bare {name:{...}} map is also accepted). "type"/"transport" of sse/http/streamable-http maps to http.</summary>
    public static List<McpServerConfig> ParseImport(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new HarnessError("mcp_config_invalid", $"JSON 解析失败：{ex.Message}"); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new HarnessError("mcp_config_invalid", "导入内容必须是 JSON 对象。");
            if (root.TryGetProperty("mcpServers", out var wrapped)) root = wrapped;
            if (root.ValueKind != JsonValueKind.Object)
                throw new HarnessError("mcp_config_invalid", "mcpServers 必须是对象（键为服务器名）。");

            var result = new List<McpServerConfig>();
            foreach (var entry in root.EnumerateObject())
            {
                var v = entry.Value;
                if (v.ValueKind != JsonValueKind.Object)
                    throw new HarnessError("mcp_config_invalid", $"服务器 '{entry.Name}' 的定义必须是对象。");
                var config = new McpServerConfig { Name = entry.Name };
                var type = GetString(v, "transport") ?? GetString(v, "type") ?? "";
                if (v.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
                    config.Url = url.GetString() ?? "";
                if (v.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String)
                    config.Command = command.GetString() ?? "";
                config.Transport = type is "http" or "sse" or "streamable-http" || (config.Url.Length > 0 && config.Command.Length == 0)
                    ? "http" : "stdio";
                config.Args = ReadStringArray(v, "args");
                config.Env = ReadStringMap(v, "env");
                config.Headers = ReadStringMap(v, "headers");
                config.Cwd = GetString(v, "cwd") ?? "";
                if (v.TryGetProperty("timeoutSeconds", out var t) && t.TryGetInt32(out var seconds))
                    config.TimeoutSeconds = seconds;
                if (v.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.False or JsonValueKind.True)
                    config.Enabled = en.GetBoolean();
                result.Add(config);
            }
            ValidateAll(result);
            return result;
        }

        static string? GetString(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static List<string> ReadStringArray(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToList()
                : [];

        static Dictionary<string, string> ReadStringMap(JsonElement obj, string name)
        {
            // Not ToDictionary: JsonDocument happily parses repeated keys, and a duplicate
            // would surface as an ArgumentException instead of an import error.
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Object) return map;
            foreach (var pair in v.EnumerateObject())
                if (pair.Value.ValueKind == JsonValueKind.String)
                    map[pair.Name] = pair.Value.GetString() ?? ""; // last one wins
            return map;
        }
    }
}
