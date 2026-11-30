using System.Reflection;
using System.Text;
using Microsoft.Extensions.AI;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Ai;

/// <summary>System prompt: the C/AL knowledge pack (stable, cached) followed by the project context.</summary>
public static class AiPrompts
{
    private static readonly Lazy<string> KnowledgeText = new(() =>
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("NavObjectViewer.Ai.Knowledge.cal.md")
                         ?? throw new InvalidOperationException("The C/AL knowledge pack is missing from the assembly.");
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    });

    public static string Knowledge => KnowledgeText.Value;

    public static ChatMessage System(MergeProject? project, MergeRun? run)
    {
        // The knowledge pack never changes, so it carries the cache breakpoint; the project part varies.
        var contents = new List<AIContent> { new TextContent(Knowledge).WithCacheControl((Anthropic.Models.Messages.Ttl?)null) };
        if (project is not null)
            contents.Add(new TextContent(ProjectContext(project, run)));
        return new ChatMessage(ChatRole.System, contents);
    }

    public static string ProjectContext(MergeProject p, MergeRun? run)
    {
        var sb = new StringBuilder("# Current merge project\n\n");
        sb.AppendLine($"Name: {p.Name}");
        if (!string.IsNullOrWhiteSpace(p.Goal))
            sb.AppendLine($"Goal: {p.Goal}");
        bool aIntoB = p.Direction == MergeDirection.AIntoB;
        string Label(SourceRole r) => p.Source(r) is { } s && s.Label.Length > 0 ? $"{r} ({s.Label})" : r.ToString();
        sb.AppendLine($"Direction: bring {Label(aIntoB ? SourceRole.A : SourceRole.B)} into {Label(aIntoB ? SourceRole.B : SourceRole.A)}. "
                      + $"Target = {(aIntoB ? "B" : "A")}, other = {(aIntoB ? "A" : "B")}.");
        foreach (ProjectSource s in p.Sources)
            sb.AppendLine($"- {s.Role}: {s.Label} — {(s.Complete ? "complete export" : "partial export (missing objects were not exported)")}");
        ProjectRules r = p.Rules;
        if (r.IdRangesA.Count > 0) sb.AppendLine($"ID ranges of A: {string.Join(", ", r.IdRangesA)}");
        if (r.IdRangesB.Count > 0) sb.AppendLine($"ID ranges of B: {string.Join(", ", r.IdRangesB)}");
        if (r.ModificationMarker.Length > 0) sb.AppendLine($"Modification marker: {r.ModificationMarker}");
        if (r.VersionTag.Length > 0) sb.AppendLine($"Version List tag: {r.VersionTag}");
        if (r.ProtectedObjects.Count > 0) sb.AppendLine($"Protected objects (never change): {string.Join(", ", r.ProtectedObjects)}");
        if (run is not null)
        {
            sb.AppendLine();
            sb.Append("Last merge: ").AppendLine(MergeOutput.Summary(run).Trim());
        }
        sb.AppendLine();
        sb.AppendLine("The open sources are available to your tools under the aliases base, a and b.");
        return sb.ToString();
    }
}
