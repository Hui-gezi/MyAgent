using System.Security.Cryptography;
using System.Text;

namespace MyAgent.Core;

/// <summary>
/// Workspace path derivation shared by the session store and the per-workspace memory store.
/// Kept in Core so both scopes land in the same directory name for a given cwd — the memory
/// index and a session's workspace folder must agree on identity.
///
/// The old slug (all non-alphanumerics replaced by '-') collided for distinct paths such as
/// "C:\repo\foo\bar" and "C:\repo\foo-bar". New slugs carry a short hash of the normalized
/// full path; LegacySlug is retained ONLY for reading data written by older builds.
/// </summary>
public static class WorkspacePath
{
    public static string Slug(string cwd)
    {
        var normalized = Normalize(cwd);
        // Windows paths are case-insensitive: both the readable prefix and the hash must be
        // derived from the same normalized identity, otherwise C:\Repo and c:\repo split.
        var identity = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        var readable = Readable(identity.ToLowerInvariant(), 80);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..10].ToLowerInvariant();
        return $"--{readable}-{hash}--";
    }

    /// <summary>Exactly the pre-hash directory name, for reading existing sessions/memory.</summary>
    public static string LegacySlug(string cwd) => $"--{Readable(cwd, int.MaxValue)}--";

    private static string Readable(string value, int max)
    {
        var slug = new StringBuilder();
        foreach (var ch in value)
            slug.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        var text = slug.ToString().Trim('-');
        if (text.Length > max) text = text[..max].TrimEnd('-');
        return text;
    }

    private static string Normalize(string cwd)
    {
        try
        {
            return Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return cwd.TrimEnd('\\', '/');
        }
    }
}
