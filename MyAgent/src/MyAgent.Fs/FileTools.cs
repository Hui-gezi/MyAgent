using System.Text;
using System.Text.Json;
using MyAgent.Core;
using MyAgent.Sandbox;

namespace MyAgent.Fs;

internal static class FsSchema
{
    // write/edit share one mutation gate: parallel tool calls must not interleave a
    // read-modify-write or let two whole-file writes publish in an undefined order.
    internal static readonly SemaphoreSlim MutationGate = new(1, 1);

    public static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    public static string ResolvePath(ToolContext context, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(context.Cwd, path));

    public static string GetString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : throw new HarnessError("invalid_args", $"Missing required string argument '{name}'.");

    public static int GetInt(JsonElement args, string name, int fallback) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : fallback;

    public static bool GetBool(JsonElement args, string name, bool fallback) =>
        args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    /// <summary>
    /// Encoding for READ → MODIFY → WRITE cycles. `read` sniffs UTF-8/UTF-16/BOM/GB18030;
    /// `edit` must use the same encoding or a GBK file with Chinese text becomes mojibake
    /// the moment it is saved. BOM-bearing encodings keep their BOM on write.
    /// </summary>
    internal static Encoding DetectFileEncoding(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[4];
            var read = stream.Read(head, 0, head.Length);
            if (read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            if (read >= 4 && head[0] == 0xFF && head[1] == 0xFE && head[2] == 0x00 && head[3] == 0x00)
                return new UTF32Encoding(bigEndian: false, byteOrderMark: true);
            if (read >= 4 && head[0] == 0x00 && head[1] == 0x00 && head[2] == 0xFE && head[3] == 0xFF)
                return new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            if (read >= 2 && head[0] == 0xFF && head[1] == 0xFE)
                return Encoding.Unicode;
            if (read >= 2 && head[0] == 0xFE && head[1] == 0xFF)
                return Encoding.BigEndianUnicode;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ReadTool.DetectEncoding(path);
    }
}

public sealed class ReadTool : ITool
{
    private const int MaxLineLength = 2000;
    private const int MaxTotalBytes = 50 * 1024;

    public string Name => "read";
    public string Description =>
        "Read a file from the filesystem. Returns content with line numbers starting at 1. " +
        "Use offset and limit to read a specific line range of a large file. " +
        "file_path may be absolute or relative to the working directory.";
    public JsonElement InputSchema => FsSchema.Parse("""
        {
          "type": "object",
          "properties": {
            "file_path": { "type": "string", "description": "Path of the file to read" },
            "offset": { "type": "integer", "description": "1-based line number to start reading from", "default": 1 },
            "limit": { "type": "integer", "description": "Maximum number of lines to read", "default": 2000 }
          },
          "required": ["file_path"]
        }
        """);
    public string PromptSection => "Use read with offset/limit for large files instead of reading everything at once.";
    public int PromptOrder => 1100;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var path = FsSchema.ResolvePath(context, FsSchema.GetString(args, "file_path"));
        if (!File.Exists(path))
            return Task.FromResult(ToolResult.Error($"File not found: {path}", "file_not_found"));

        var offset = Math.Max(1, FsSchema.GetInt(args, "offset", 1));
        var limit = Math.Max(1, FsSchema.GetInt(args, "limit", 2000));
        var encoding = DetectEncoding(path);

        var output = new StringBuilder();
        var lineNumber = 0;
        var emitted = 0;
        var bytes = 0; // running UTF-8 size: never re-stringify the accumulated buffer per line
        var truncated = false;
        foreach (var line in File.ReadLines(path, encoding))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            if (lineNumber < offset) continue;
            if (emitted >= limit) break;
            var text = line.Length > MaxLineLength ? line[..MaxLineLength] + "… [line truncated]" : line;
            var rendered = $"{lineNumber,6}\t{text}\n";
            var size = Encoding.UTF8.GetByteCount(rendered);
            if (bytes + size > MaxTotalBytes)
            {
                truncated = true;
                break;
            }
            output.Append(rendered);
            bytes += size;
            emitted++;
        }

        if (emitted == 0 && lineNumber < offset)
            return Task.FromResult(ToolResult.Error($"Offset {offset} is beyond the end of the file ({lineNumber} lines).", "invalid_offset"));

        var result = output.ToString();
        if (truncated) result += "\n[output truncated at 50KB; use offset/limit to read more]";
        else if (lineNumber >= offset + limit && emitted == limit)
            result += $"\n[read {emitted} lines; more content may follow at offset {offset + limit}]";
        return Task.FromResult(new ToolResult(result));
    }

    /// <summary>
    /// Picks the decoding for a text file. UTF-8 is assumed when the sample validates as UTF-8
    /// (with a BOM, StreamReader's own BOM detection takes over for UTF-16/32); otherwise the
    /// file is treated as legacy Chinese GBK/GB18030 — a plain UTF-8 reader turns those into
    /// mojibake, which is the common case for older local sources on Windows.
    /// </summary>
    internal static Encoding DetectEncoding(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[4096];
            var read = stream.Read(head, 0, head.Length);
            var sample = head.AsSpan(0, read);

            if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
                return new UTF8Encoding(false);
            if (sample.Length >= 2 && ((sample[0] == 0xFF && sample[1] == 0xFE) || (sample[0] == 0xFE && sample[1] == 0xFF)))
                return new UTF8Encoding(false); // UTF-16/32: StreamReader switches on the BOM itself

            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            // The sample can end mid-sequence: tolerate up to 3 trailing bytes.
            for (var trim = 0; trim <= 3 && trim < sample.Length; trim++)
            {
                try
                {
                    strict.GetString(sample[..(sample.Length - trim)]);
                    return new UTF8Encoding(false);
                }
                catch (DecoderFallbackException) { }
            }
            return LegacyChineseEncoding();
        }
        catch (IOException)
        {
            return new UTF8Encoding(false);
        }
        catch (UnauthorizedAccessException)
        {
            return new UTF8Encoding(false);
        }
    }

    private static Encoding LegacyChineseEncoding()
    {
        // GB18030 is a superset of GBK/GB2312 and decodes both.
        foreach (var codePage in new[] { 54936, 936 })
        {
            try
            {
                return Encoding.GetEncoding(codePage);
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
        return new UTF8Encoding(false);
    }

    static ReadTool()
    {
        // .NET Core needs the provider registered before any CJK code page can be resolved.
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch (Exception) { /* keep UTF-8 only */ }
    }
}

public sealed class WriteTool : ITool
{
    private readonly ToolSandbox? _sandbox;
    private readonly JsonElement _schema;

    /// <summary>Without a ToolSandbox the tool writes unconfined (danger-full-access composition).</summary>
    public WriteTool(ToolSandbox? sandbox = null)
    {
        _sandbox = sandbox;
        var baseSchema = FsSchema.Parse("""
        {
          "type": "object",
          "properties": {
            "file_path": { "type": "string", "description": "Path of the file to write" },
            "content": { "type": "string", "description": "Full content to write to the file" }
          },
          "required": ["file_path", "content"]
        }
        """);
        _schema = sandbox?.AddEscalationFields(baseSchema, "operation") ?? baseSchema;
    }

    public string Name => "write";
    public string Description =>
        "Write a file to the filesystem, creating parent directories as needed. " +
        "Overwrites the file if it already exists. Prefer edit for modifying existing files.";
    public JsonElement InputSchema => _schema;
    public string PromptSection => "Prefer edit over write when changing part of an existing file.";
    public int PromptOrder => 1110;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var requestedPath = FsSchema.ResolvePath(context, FsSchema.GetString(args, "file_path"));
        var content = FsSchema.GetString(args, "content");

        SandboxExecutionPolicy? policy = null;
        if (_sandbox is not null)
            policy = await _sandbox.ResolvePolicyAsync(Name, args, context, cancellationToken);

        await FsSchema.MutationGate.WaitAsync(cancellationToken);
        try
        {
            var path = policy is null
                ? requestedPath
                : FsFence.ResolveWritablePath(policy, requestedPath);
            var existed = File.Exists(path);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.WriteAllText(path, content, Encoding.UTF8);
            var lines = content.Length == 0 ? 0 : content.Split('\n').Length;
            return new ToolResult($"{(existed ? "Updated" : "Created")} {path} ({lines} lines, {Encoding.UTF8.GetByteCount(content)} bytes).");
        }
        catch (HarnessError ex) when (ex.Code == SandboxErrorCodes.FsDenied && _sandbox is not null && policy is not null)
        {
            return _sandbox.MapFsDenial(policy);
        }
        finally
        {
            FsSchema.MutationGate.Release();
        }
    }
}

public sealed class EditTool : ITool
{
    private readonly ToolSandbox? _sandbox;
    private readonly JsonElement _schema;

    /// <summary>Without a ToolSandbox the tool edits unconfined (danger-full-access composition).</summary>
    public EditTool(ToolSandbox? sandbox = null)
    {
        _sandbox = sandbox;
        var baseSchema = FsSchema.Parse("""
        {
          "type": "object",
          "properties": {
            "file_path": { "type": "string", "description": "Path of the file to edit" },
            "old_string": { "type": "string", "description": "Exact text to replace" },
            "new_string": { "type": "string", "description": "Replacement text" },
            "replace_all": { "type": "boolean", "description": "Replace every occurrence instead of requiring a unique match", "default": false }
          },
          "required": ["file_path", "old_string", "new_string"]
        }
        """);
        _schema = sandbox?.AddEscalationFields(baseSchema, "operation") ?? baseSchema;
    }

    public string Name => "edit";
    public string Description =>
        "Replace old_string with new_string in a file. Without replace_all, old_string must match exactly once; " +
        "include enough surrounding context to make the match unique. Preserves the rest of the file unchanged.";
    public JsonElement InputSchema => _schema;
    public string PromptSection => "edit requires a unique old_string match unless replace_all is set; add surrounding context to disambiguate.";
    public int PromptOrder => 1120;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var requestedPath = FsSchema.ResolvePath(context, FsSchema.GetString(args, "file_path"));
        var oldString = FsSchema.GetString(args, "old_string");
        var newString = FsSchema.GetString(args, "new_string");
        var replaceAll = FsSchema.GetBool(args, "replace_all", false);

        if (oldString.Length == 0)
            return ToolResult.Error("old_string must not be empty.", "invalid_args");
        if (oldString == newString)
            return ToolResult.Error("old_string and new_string are identical; nothing to change.", "invalid_args");

        SandboxExecutionPolicy? policy = null;
        if (_sandbox is not null)
            policy = await _sandbox.ResolvePolicyAsync(Name, args, context, cancellationToken);

        await FsSchema.MutationGate.WaitAsync(cancellationToken);
        try
        {
            var path = policy is null
                ? requestedPath
                : FsFence.ResolveWritablePath(policy, requestedPath);
            if (!File.Exists(path))
                return ToolResult.Error($"File not found: {path}", "file_not_found");

            var encoding = FsSchema.DetectFileEncoding(path);
            var content = await File.ReadAllTextAsync(path, encoding, cancellationToken);
            var occurrences = CountOccurrences(content, oldString);
            if (occurrences == 0)
                return ToolResult.Error("old_string was not found in the file. Read the file and copy the exact text.", "no_match");
            if (occurrences > 1 && !replaceAll)
                return ToolResult.Error($"old_string matches {occurrences} locations; add context to make it unique or set replace_all.", "ambiguous_match");

            var updated = replaceAll
                ? content.Replace(oldString, newString, StringComparison.Ordinal)
                : ReplaceFirst(content, oldString, newString);
            cancellationToken.ThrowIfCancellationRequested();
            AtomicFile.WriteAllText(path, updated, encoding);
            return new ToolResult($"Edited {path}: replaced {(replaceAll ? occurrences : 1)} occurrence(s).");
        }
        catch (HarnessError ex) when (ex.Code == SandboxErrorCodes.FsDenied && _sandbox is not null && policy is not null)
        {
            return _sandbox.MapFsDenial(policy);
        }
        finally
        {
            FsSchema.MutationGate.Release();
        }
    }

    private static int CountOccurrences(string content, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string content, string oldValue, string newValue)
    {
        var index = content.IndexOf(oldValue, StringComparison.Ordinal);
        return string.Concat(content.AsSpan(0, index), newValue, content.AsSpan(index + oldValue.Length));
    }
}
