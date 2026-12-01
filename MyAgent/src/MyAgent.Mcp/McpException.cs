namespace MyAgent.Mcp;

/// <summary>Error vocabulary mirrors the harness mcp-client bridge: callers must be able
/// to tell "the request was never sent" from "it was sent but the outcome is unknown".</summary>
public static class McpErrorCodes
{
    /// <summary>No live connection — the request was never sent. Safe to retry later.</summary>
    public const string ServerUnavailable = "MCP_SERVER_UNAVAILABLE";

    /// <summary>The request was sent but timed out — the outcome is unknown.</summary>
    public const string Timeout = "MCP_TIMEOUT";

    /// <summary>The request was sent but the connection died — the outcome is unknown.</summary>
    public const string ConnectionClosed = "MCP_CONNECTION_CLOSED";

    /// <summary>The server answered with a JSON-RPC error (code carried in the message).</summary>
    public const string RequestFailed = "MCP_REQUEST_FAILED";

    /// <summary>The server reported isError on a tools/call result.</summary>
    public const string ToolError = "MCP_TOOL_ERROR";

    /// <summary>The result violates the MCP result shape.</summary>
    public const string InvalidResult = "MCP_INVALID_RESULT";

    /// <summary>Server instructions exceed the byte budget.</summary>
    public const string InstructionsTooLarge = "MCP_INSTRUCTIONS_TOO_LARGE";

    /// <summary>Local failure: spawn, handshake, tool-list rejection, etc.</summary>
    public const string LocalFailure = "MCP_LOCAL_FAILURE";
}

public sealed class McpException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
