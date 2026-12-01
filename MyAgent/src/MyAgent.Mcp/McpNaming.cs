using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MyAgent.Mcp;

/// <summary>Public tool naming is a pure function of the LOCAL identity (serverName, rawName) —
/// never the remote serverInfo.name. Names follow mcp__&lt;server&gt;__&lt;tool&gt; (the Claude
/// Code / Codex / harness shape). Lossy normalization appends a short SHA-256 hash so two
/// distinct identities can never collapse onto the same public name.</summary>
public static class McpNaming
{
    // DeepSeek/OpenAI function-name convention: letters, digits, underscore, hyphen; <= 64.
    private const int MaxNameLength = 64;
    private static readonly Regex InvalidChars = new("[^A-Za-z0-9_-]", RegexOptions.Compiled);

    public static string PublicName(string serverName, string rawName)
    {
        var ideal = $"mcp__{serverName}__{rawName}";
        if (ideal.Length <= MaxNameLength && !InvalidChars.IsMatch(ideal))
            return ideal;

        // Lossy path: sanitize + truncate, then append an 8-hex-char hash of the full identity.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ideal)))[..8].ToLowerInvariant();
        var sanitized = InvalidChars.Replace(ideal, "_");
        var keep = MaxNameLength - hash.Length - 1;
        return sanitized[..Math.Min(sanitized.Length, keep)] + "_" + hash;
    }
}
