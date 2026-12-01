namespace MyAgent.Sandbox;

/// <summary>
/// Environment hygiene shared by every shell execution path (confined and unconfined).
/// Host credentials and MYAGENT_* runtime facts are never forwarded implicitly.
/// </summary>
public static class ShellEnvironment
{
    public static bool IsSensitiveName(string name) =>
        name.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("MYAGENT_", StringComparison.OrdinalIgnoreCase);

    public static SortedDictionary<string, string> CreateEnvironment()
    {
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = (string)entry.Key;
            if (!IsSensitiveName(key)) entries[key] = entry.Value?.ToString() ?? "";
        }
        ApplyBuildHygiene(entries);
        return entries;
    }

    public static void ApplyBuildHygiene(IDictionary<string, string> entries)
    {
        // MSBuild: exit worker nodes when the build finishes instead of parking them.
        entries["MSBUILDDISABLENODEREUSE"] = "1";
        // dotnet CLI: do not spawn/attach the persistent MSBuild server.
        entries["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        // Roslyn: compile in-proc; no lingering VBCSCompiler server. (MSBuild reads
        // environment variables as properties, so this reaches the Csc task.)
        entries["UseSharedCompilation"] = "false";
        entries["DOTNET_NOLOGO"] = "1";
        entries["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    }
}
