using System.Text;
using MyAgent.Core;

namespace MyAgent.Context;

public sealed class SystemPromptAssembler : ISystemPromptAssembler
{
    public const string Identity = "You are an AI agent powered by MyAgent.";

    private static readonly string[] DefaultInstructionFiles =
        ["AGENTS.md", "CLAUDE.md", "AGENTS.local.md"];

    /// <summary>
    /// Resolves the static instruction files for a session, in load order (broadest first).
    /// Hosts inject this so the user-level file, the project files and the enable switches stay
    /// out of the Context layer. When null, the three project-root files are used additively.
    /// Static instructions are human-written and live in the stable system-prompt prefix;
    /// machine-maintained memory is a separate track and is injected per request instead.
    /// </summary>
    public Func<Session, IReadOnlyList<(string Name, string Path)>>? InstructionPaths { get; set; }

    /// <summary>
    /// Optional dynamic sections (e.g. plan-mode policy) appended before instruction files.
    /// The host wires this so context stays decoupled from specific feature projects.
    /// </summary>
    public Func<Session, IEnumerable<string>>? DynamicSections { get; set; }

    public string Assemble(Session session, IReadOnlyList<ITool> tools)
    {
        var prompt = new StringBuilder();
        prompt.AppendLine(Identity);
        prompt.AppendLine();
        prompt.AppendLine("You complete software engineering tasks by reading and modifying files, running commands, and verifying results. Work autonomously until the task is done; ask the user only when genuinely blocked.");

        var sections = tools
            .Where(t => t.PromptSection is not null && t.IsVisible)
            .OrderBy(t => t.PromptOrder)
            .Select(t => t.PromptSection!)
            .ToList();
        if (sections.Count > 0)
        {
            prompt.AppendLine();
            foreach (var section in sections)
                prompt.AppendLine(section);
        }

        if (DynamicSections is not null)
        {
            var dynamic = DynamicSections(session).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (dynamic.Count > 0)
            {
                prompt.AppendLine();
                foreach (var section in dynamic)
                    prompt.AppendLine(section);
            }
        }

        // ADDITIVE, not first-match-wins: a user-level file and several project files can all
        // contribute. Full content, no truncation (Claude Code parity) — these live in the
        // stable system-prompt prefix, so prompt caching keeps the repeat cost near zero.
        var files = InstructionPaths?.Invoke(session)
            ?? DefaultInstructionFiles.Select(name => (name, Path.Combine(session.Cwd, name))).ToArray();
        foreach (var (name, path) in files)
        {
            if (!File.Exists(path)) continue;
            string content;
            try
            {
                content = File.ReadAllText(path, Encoding.UTF8).TrimEnd();
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if (content.Length == 0) continue;
            prompt.AppendLine();
            prompt.AppendLine($"<agent-instructions source=\"{name}\">");
            prompt.AppendLine(content);
            prompt.AppendLine("</agent-instructions>");
        }

        return prompt.ToString().TrimEnd();
    }
}
