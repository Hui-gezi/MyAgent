using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>Three shared resource tools across ALL configured servers (mirrors the harness
/// mcp-resources package): fixed schema cost regardless of server count; connection state
/// never changes these definitions (calls fail at dispatch time instead). Content enters
/// the conversation only when the model explicitly reads it.</summary>
public abstract class McpResourceToolBase(McpService service, string name) : ITool
{
    public string Name { get; } = name;
    public abstract string Description { get; }
    public abstract JsonElement InputSchema { get; }

    public int PromptOrder => 1300;

    /// <summary>Hidden while no servers are configured: zero schema/prompt tokens.</summary>
    public bool IsVisible => Service.Servers.Count > 0;

    protected McpService Service { get; } = service;

    protected McpConnection? Resolve(JsonElement args, out ToolResult? error)
    {
        error = null;
        var server = args.TryGetProperty("server", out var s) ? s.GetString() : null;
        if (string.IsNullOrWhiteSpace(server))
        {
            error = ToolResult.Error("server is required (one of the configured MCP server names).", "invalid_args");
            return null;
        }
        var connection = Service.Get(server);
        if (connection is null)
        {
            var names = string.Join(", ", Service.Servers.Select(c => c.Config.Name));
            error = ToolResult.Error($"Unknown MCP server '{server}'. Configured servers: {names}.", "invalid_args");
            return null;
        }
        return connection;
    }

    public abstract Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken);

    /// <summary>Renders a resource result with server attribution; string blob values become
    /// bounded placeholders (binary payloads never enter the model context).</summary>
    protected static ToolResult Render(string server, JsonElement result)
    {
        var rendered = ReplaceBlobs(result).GetRawText();
        return new ToolResult($"MCP server: {server}\n{rendered}");
    }

    private static JsonElement ReplaceBlobs(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteReplacing(writer, element);
        return JsonDocument.Parse(stream.ToArray()).RootElement;
    }

    private static void WriteReplacing(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (property.Name == "blob" && property.Value.ValueKind == JsonValueKind.String)
                        writer.WriteStringValue(
                            $"[binary resource: {property.Value.GetString()!.Length} base64 characters; binary payloads are not shown]");
                    else
                        WriteReplacing(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteReplacing(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    protected static async Task<ToolResult> RunAsync(Func<Task<JsonElement>> operation, string server)
    {
        try
        {
            return Render(server, await operation());
        }
        catch (McpException ex)
        {
            return ToolResult.Error(ex.Message, ex.Code);
        }
    }
}

public sealed class ListMcpResourcesTool(McpService service) : McpResourceToolBase(service, "list_mcp_resources")
{
    public override string Description =>
        "List the resources (readable documents/data) advertised by one MCP server. " +
        "Pass the server name; optionally pass the nextCursor from a previous page as cursor.";

    public override JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "server": { "type": "string", "description": "Configured MCP server name" },
            "cursor": { "type": "string", "description": "Opaque pagination cursor from a previous response" }
          },
          "required": ["server"]
        }
        """).RootElement;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var connection = Resolve(args, out var error);
        if (connection is null) return error!;
        var cursor = args.TryGetProperty("cursor", out var c) ? c.GetString() : null;
        return await RunAsync(() => connection.ResourceRequestAsync("resources/list",
            string.IsNullOrEmpty(cursor) ? new { } : new { cursor }, cancellationToken), connection.Config.Name);
    }
}

public sealed class ListMcpResourceTemplatesTool(McpService service) : McpResourceToolBase(service, "list_mcp_resource_templates")
{
    public override string Description =>
        "List the resource URI templates advertised by one MCP server (e.g. file:///{path}). " +
        "Expand a template with concrete values, then read it with read_mcp_resource.";

    public override JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "server": { "type": "string", "description": "Configured MCP server name" },
            "cursor": { "type": "string", "description": "Opaque pagination cursor from a previous response" }
          },
          "required": ["server"]
        }
        """).RootElement;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var connection = Resolve(args, out var error);
        if (connection is null) return error!;
        var cursor = args.TryGetProperty("cursor", out var c) ? c.GetString() : null;
        return await RunAsync(() => connection.ResourceRequestAsync("resources/templates/list",
            string.IsNullOrEmpty(cursor) ? new { } : new { cursor }, cancellationToken), connection.Config.Name);
    }
}

public sealed class ReadMcpResourceTool(McpService service) : McpResourceToolBase(service, "read_mcp_resource")
{
    public override string Description =>
        "Read one resource from an MCP server by URI (from list_mcp_resources or an expanded template). " +
        "Text content enters the conversation; binary payloads are shown as bounded placeholders.";

    public override JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "server": { "type": "string", "description": "Configured MCP server name" },
            "uri": { "type": "string", "description": "The resource URI to read" }
          },
          "required": ["server", "uri"]
        }
        """).RootElement;

    public override async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var connection = Resolve(args, out var error);
        if (connection is null) return error!;
        var uri = args.TryGetProperty("uri", out var u) ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(uri))
            return ToolResult.Error("uri is required.", "invalid_args");
        return await RunAsync(() => connection.ResourceRequestAsync("resources/read",
            new { uri }, cancellationToken), connection.Config.Name);
    }
}
