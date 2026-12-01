using MyAgent.Core;

namespace MyAgent.Sandbox;

/// <summary>
/// The writable-root derivation shared by every enforcement dialect (mirrors dsh-sandbox/roots):
/// workspace-write means "the workspace root, explicit extra directories, and platform temp areas".
/// The Windows ACL grants and the in-process filesystem fence both derive their allow-list here.
/// </summary>
public static class SandboxRoots
{
    /// <summary>
    /// Resolve a granted root to the path enforcement compares: canonical when it exists;
    /// the spelling as-is when resolution fails (a missing root matches nothing — conservative).
    /// </summary>
    public static string CanonicalPath(string path)
    {
        try
        {
            return ResolveLinks(Path.GetFullPath(path), 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string ResolveLinks(string fullPath, int depth)
    {
        if (depth > 64)
            throw new IOException("Too many symbolic links while resolving path.");

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return fullPath;
        var remainder = fullPath[root.Length..];
        var segments = remainder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (!Directory.Exists(current) && !File.Exists(current))
            {
                foreach (var tail in segments.Skip(i + 1))
                    current = Path.Combine(current, tail);
                break;
            }

            var link = Directory.Exists(current)
                ? new DirectoryInfo(current).LinkTarget
                : new FileInfo(current).LinkTarget;
            if (link is null) continue;

            var target = Path.IsPathRooted(link)
                ? link
                : Path.Combine(Path.GetDirectoryName(current)!, link);
            current = ResolveLinks(Path.GetFullPath(target), depth + 1);
        }
        return Path.GetFullPath(current);
    }

    /// <summary>Resolve an extra grant, rejecting missing, non-directory, and symlinked entries.</summary>
    private static string AdditionalRoot(string path)
    {
        DirectoryInfo info;
        try
        {
            info = new DirectoryInfo(path);
            if (!info.Exists) throw SandboxErrorCodes.InvalidRootError(path, "expected an existing directory");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw SandboxErrorCodes.InvalidRootError(path, $"cannot read the directory: {e.Message}");
        }
        if (info.LinkTarget is not null)
            throw SandboxErrorCodes.InvalidRootError(path, $"use the physical directory path; symlinked grants are not supported");
        return CanonicalPath(path);
    }

    /// <summary>
    /// The workspace-owned writable roots: workspace root plus explicit extra directories,
    /// canonical and deduplicated. Empty under read-only and danger-full-access.
    /// </summary>
    public static IReadOnlyList<string> WorkspaceWritableRoots(SandboxExecutionPolicy policy)
    {
        if (policy.Mode != SandboxMode.WorkspaceWrite) return [];
        var roots = new List<string> { CanonicalPath(policy.WorkspaceRoot) };
        foreach (var extra in policy.AdditionalWritableRoots ?? [])
            roots.Add(AdditionalRoot(extra));
        return roots.Distinct(PathComparison).ToList();
    }

    /// <summary>
    /// The roots one confined execution may WRITE under: workspace-owned roots plus the
    /// per-user platform temp dir. Empty exactly under read-only.
    /// </summary>
    public static IReadOnlyList<string> WritableRoots(SandboxExecutionPolicy policy)
    {
        if (policy.Mode != SandboxMode.WorkspaceWrite) return [];
        var roots = WorkspaceWritableRoots(policy).ToList();
        roots.Add(CanonicalPath(Path.GetTempPath()));
        return roots.Distinct(PathComparison).ToList();
    }

    public static StringComparer PathComparison =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Whether a canonical target is a writable root or lies beneath it. The target is
    /// canonicalized before containment so a junction in any ancestor cannot bypass the fence.
    /// </summary>
    public static bool IsPathUnder(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var canonicalTarget = CanonicalPath(path);
        var canonicalRoot = CanonicalPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(canonicalTarget, canonicalRoot, comparison)) return true;
        return canonicalTarget.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, comparison);
    }
}

/// <summary>
/// The in-process filesystem fence (mirrors dsh-fs-sandbox): every mutating file tool checks
/// its target against the resolved policy BEFORE touching the filesystem. Denials carry
/// FS_SANDBOX_DENIED so the tool layer maps them to the shared [sandbox: …] marker.
/// </summary>
public static class FsFence
{
    /// <summary>Resolve the exact path a mutation must use after checking the current policy.</summary>
    public static string ResolveWritablePath(SandboxExecutionPolicy policy, string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (policy.Mode == SandboxMode.DangerFullAccess) return fullPath;
        if (policy.Mode == SandboxMode.WorkspaceWrite)
        {
            var target = SandboxRoots.CanonicalPath(fullPath);
            foreach (var root in SandboxRoots.WritableRoots(policy))
                if (SandboxRoots.IsPathUnder(target, root)) return target;
        }
        throw new HarnessError(SandboxErrorCodes.FsDenied,
            $"file write to \"{path}\" is denied under {policy.Mode.Wire()} mode");
    }

    public static void EnsureWritable(SandboxExecutionPolicy policy, string path) =>
        _ = ResolveWritablePath(policy, path);
}
