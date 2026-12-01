using System.Text;
using System.Text.Json;
using MyAgent.Core;

namespace MyAgent.Mcp;

/// <summary>Adapts one advertised MCP tool into the native ITool contract. The model sees the
/// server-qualified public name; tools/call always receives the RAW name. Result content is
/// projected to text: text blocks in order, images/audio/embedded resources become bounded
/// diagnostic placeholders (v1 has no multimodal attachment pipeline).</summary>
public sealed class McpToolAdapter(McpConnection connection, McpToolInfo tool) : ITool
{
    public string Name { get; } = McpNaming.PublicName(connection.Config.Name, tool.RawName);

    public string Description =>
        $"[MCP server: {connection.Config.Name}] {(tool.Description.Length > 0 ? tool.Description : tool.RawName)}";

    public JsonElement InputSchema => tool.InputSchema;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        JsonElement result;
        try
        {
            result = await connection.CallToolAsync(tool.RawName, args, cancellationToken);
        }
        catch (McpException ex)
        {
            return ToolResult.Error(ex.Message, ex.Code);
        }

        var isError = result.TryGetProperty("isError", out var e)
            && e.ValueKind == JsonValueKind.True;
        var text = ProjectContent(result);

        if (isError)
            return ToolResult.Error(text.Length > 0 ? text : "(server reported an error without content)", McpErrorCodes.ToolError);
        return new ToolResult(text.Length > 0 ? text : "(empty result)");
    }

    /// <summary>Ordered text projection of the MCP content array (shared with resource rendering).</summary>
    internal static string ProjectContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            // structuredContent-only results are still useful to the model.
            return result.TryGetProperty("structuredContent", out var structured)
                ? structured.GetRawText() : "";
        }

        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            var type = block.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "text":
                    if (block.TryGetProperty("text", out var text))
                        sb.AppendLine(text.GetString());
                    break;
                case "image":
                    var mime = block.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "image" : "image";
                    var bytes = block.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString()!.Length : 0;
                    sb.AppendLine($"[image: {mime}, {bytes} base64 characters; image display is not supported in this client]");
                    break;
                case "audio":
                    sb.AppendLine("[audio content is not supported in this client]");
                    break;
                case "resource_link":
                    var uri = block.TryGetProperty("uri", out var u) ? u.GetString() ?? "" : "";
                    var name = block.TryGetProperty("name", out var n) ? n.GetString() ?? uri : uri;
                    sb.AppendLine($"[resource link: {name} ({uri}) — read it with read_mcp_resource if needed]");
                    break;
                case "resource":
                    if (block.TryGetProperty("resource", out var embedded))
                        sb.AppendLine(RenderEmbeddedResource(embedded));
                    break;
                default:
                    sb.AppendLine($"[unsupported MCP content block: {type}]");
                    break;
            }
        }
        return sb.ToString().TrimEnd();
    }

    internal static string RenderEmbeddedResource(JsonElement resource)
    {
        var uri = resource.TryGetProperty("uri", out var u) ? u.GetString() ?? "" : "";
        if (resource.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            return $"[embedded resource: {uri}]\n{text.GetString()}";
        var blobLength = resource.TryGetProperty("blob", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString()!.Length : 0;
        return $"[binary resource: {uri}, {blobLength} base64 characters; binary payloads are not shown]";
    }
}
