using System.Text;

namespace MyAgent.Core;

/// <summary>
/// Workspace path derivation shared by the session store and the per-workspace memory store.
/// Kept in Core so both scopes land in the same directory name for a given cwd — the memory
/// index and a session's workspace folder must agree on identity.
/// </summary>
public static class WorkspacePath
{
    public static string Slug(string cwd)
    {
        var slug = new StringBuilder();
        foreach (var ch in cwd)
            slug.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return $"--{slug.ToString().Trim('-')}--";
    }
}
