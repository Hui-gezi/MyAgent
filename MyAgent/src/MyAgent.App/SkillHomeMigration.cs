using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyAgent.App;

/// <summary>技能目录迁移：把旧技能目录里的技能文件夹合并进新目录。
/// 在应用启动、SkillCatalog 扫描之前执行。技能是静态文件（无进程持续写入），
/// 规则比数据目录简单：复制而非移动（旧文件保留）、同名文件新者胜、
/// 每个来源只合并一次（目标目录下 skill-migration.json 标记，防止用户删除的技能被"复活"）。
/// 与数据目录不同：无运行拦截；改路径仍重启生效（交互模型统一）。</summary>
public static class SkillHomeMigration
{
    public const string MarkerFileName = "skill-migration.json";

    public static void Run(string target, SettingsService settings)
    {
        try
        {
            var pending = settings.Current.SkillHomeMigrateFrom;
            if (string.IsNullOrEmpty(pending)) return;
            if (!Directory.Exists(pending) || SamePath(pending, target))
            {
                settings.Update(JsonSerializer.SerializeToElement(new { skillHomeMigrateFrom = "" }));
                return;
            }

            var markerPath = Path.Combine(target, MarkerFileName);
            var merged = new HashSet<string>(ReadMarker(markerPath), StringComparer.OrdinalIgnoreCase);
            var normalized = Normalize(pending);
            if (!merged.Contains(normalized))
            {
                MergeInto(pending, target);
                merged.Add(normalized);
                WriteMarker(markerPath, merged);
            }
            settings.Update(JsonSerializer.SerializeToElement(new { skillHomeMigrateFrom = "" }));
        }
        catch (Exception ex)
        {
            // 迁移失败不挡启动：旧技能仍在旧目录。错误记进目标目录便于排查。
            try
            {
                Directory.CreateDirectory(target);
                File.AppendAllText(Path.Combine(target, "skill-migration.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] migration failed: {ex}\n\n");
            }
            catch { /* logging must never throw */ }
        }
    }

    /// <summary>把 source 技能目录合并进 target（调用方保证 source != target）。同名文件新者胜。</summary>
    public static void MergeInto(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var srcFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, srcFile);
            if (relative == MarkerFileName) continue; // 迁移标记不跟过去
            var dstFile = Path.Combine(target, relative);
            if (File.Exists(dstFile) &&
                File.GetLastWriteTimeUtc(srcFile) <= File.GetLastWriteTimeUtc(dstFile))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(srcFile, dstFile, overwrite: true);
        }
        foreach (var srcDir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, srcDir)));
    }

    private static IEnumerable<string> ReadMarker(string markerPath)
    {
        if (!File.Exists(markerPath)) yield break;
        JsonArray? sources = null;
        try { sources = JsonNode.Parse(File.ReadAllText(markerPath))?["mergedFrom"] as JsonArray; }
        catch (JsonException) { /* 标记损坏当作空，重新合并一次是幂等的 */ }
        if (sources is null) yield break;
        foreach (var node in sources)
            if (node?.GetValue<string>() is { Length: > 0 } value)
                yield return value;
    }

    private static void WriteMarker(string markerPath, HashSet<string> merged)
    {
        var marker = new JsonObject
        {
            ["mergedFrom"] = new JsonArray(merged.Select(m => (JsonNode)m).ToArray()),
            ["migratedAt"] = DateTimeOffset.Now.ToString("O"),
        };
        File.WriteAllText(markerPath, marker.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd('\\', '/');
}
