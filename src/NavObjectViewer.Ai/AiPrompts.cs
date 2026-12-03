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
        => p.Kind == ProjectKind.Customize ? CustomizeContext(p) : MergeContext(p, run);

    private static string CustomizeContext(MergeProject p)
    {
        var sb = new StringBuilder("# Current customize project\n\n");
        sb.AppendLine($"Name: {p.Name}");
        if (!string.IsNullOrWhiteSpace(p.Goal))
            sb.AppendLine($"Goal: {p.Goal}");
        if (p.Source(SourceRole.B) is { } db)
            sb.AppendLine($"Database export: {db.Label} — {(db.Complete ? "complete export" : "partial export (objects not exported are unknown)")}");
        AppendRules(sb, p.Rules, "ID ranges for new objects and fields", null);
        int pending = p.Changes.Count(c => c.Status == Core.Customize.ChangeStatus.Pending);
        sb.AppendLine($"Changes so far: {p.Changes.Count} ({pending} pending review)"
                      + (p.Changes.Count > 0 ? ": " + string.Join(", ", p.Changes.Take(20).Select(c => $"{c.Key} {c.Name}")) : ""));
        sb.AppendLine();
        sb.AppendLine("Read objects from source 'work' (the database with all changes applied); 'b' is the export as it is. "
                      + "Edit only with edit_object, replace_part, insert_part and create_object.");
        return sb.ToString();
    }

    private static void AppendRules(StringBuilder sb, ProjectRules r, string rangesB, string? rangesA)
    {
        if (rangesA is not null && r.IdRangesA.Count > 0) sb.AppendLine($"{rangesA}: {string.Join(", ", r.IdRangesA)}");
        if (r.IdRangesB.Count > 0) sb.AppendLine($"{rangesB}: {string.Join(", ", r.IdRangesB)}");
        if (r.ModificationMarker.Length > 0) sb.AppendLine($"Modification marker: {r.ModificationMarker}");
        if (r.VersionTag.Length > 0) sb.AppendLine($"Version List tag: {r.VersionTag}");
        if (r.ProtectedObjects.Count > 0) sb.AppendLine($"Protected objects (never change): {string.Join(", ", r.ProtectedObjects)}");
    }

    private static string MergeContext(MergeProject p, MergeRun? run)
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
        AppendRules(sb, p.Rules, "ID ranges of B", "ID ranges of A");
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
