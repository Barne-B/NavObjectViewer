using System.Text;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Core.Merge;

/// <summary>What one source still has to deliver: an ID filter per object type plus the reasons.</summary>
public sealed record ExportRequest(SourceRole Role, string SourceLabel, IReadOnlyDictionary<NavObjectType, string> Filters, IReadOnlyList<ExportNeed> Needs);

/// <summary>
/// Turns the merge's export needs into instructions a user can follow on a customer system
/// reached only by remote desktop: Object Designer filters to paste, an optional finsql
/// command line, and the reason for every object.
/// </summary>
public static class ExportRequests
{
    public static List<ExportRequest> Build(MergeRun run)
        => run.Needs
            .GroupBy(n => n.Role)
            .OrderBy(g => g.Key)
            .Select(g => new ExportRequest(
                g.Key,
                LabelOf(run.Project, g.Key),
                g.GroupBy(n => n.Type).OrderBy(t => t.Key).ToDictionary(t => t.Key, t => Compress(t.Select(n => n.Id))),
                g.OrderBy(n => n.Type).ThenBy(n => n.Id).ToList()))
            .ToList();

    /// <summary>"1|3..5|7" — the C/SIDE filter syntax for a set of ids.</summary>
    public static string Compress(IEnumerable<int> ids)
    {
        int[] sorted = ids.Distinct().Order().ToArray();
        var parts = new List<string>();
        for (int i = 0; i < sorted.Length;)
        {
            int start = sorted[i];
            int end = start;
            while (i + 1 < sorted.Length && sorted[i + 1] == end + 1)
                end = sorted[++i];
            parts.Add(end - start >= 2 ? $"{start}..{end}" : end == start ? $"{start}" : $"{start}|{end}");
            i++;
        }
        return string.Join('|', parts);
    }

    public static string Format(MergeRun run, IReadOnlyList<ExportRequest> requests)
    {
        if (requests.Count == 0)
            return "Nothing to export — every object could be decided with the files at hand.";

        var sb = new StringBuilder();
        int total = requests.Sum(r => r.Needs.Count);
        sb.AppendLine($"{total} object(s) must be exported before the merge can decide them.");
        foreach (ExportRequest r in requests)
        {
            sb.AppendLine();
            sb.AppendLine($"From {r.SourceLabel}:");
            sb.AppendLine("  Object Designer → All → set Type and ID filter → select all (Ctrl+A) → File → Export → Text (.txt)");
            foreach ((NavObjectType type, string filter) in r.Filters)
                sb.AppendLine($"  {type,-9} ID filter: {filter}");
            sb.AppendLine("  With finsql (if you can run it on that system):");
            foreach ((NavObjectType type, string filter) in r.Filters)
                sb.AppendLine($"    finsql.exe command=exportobjects, file=\"{r.Role}-{type}.txt\", servername=\"<server>\", database=\"<database>\", filter=\"Type={type};ID={filter}\"");
            sb.AppendLine("  Why:");
            foreach (ExportNeed n in r.Needs)
                sb.AppendLine($"    {n.Type} {n.Id} {n.Name}: {n.Reason}");
            sb.AppendLine($"  Then add the file(s) to source {r.Role} (Add export) and the merge runs again.");
        }
        return sb.ToString();
    }

    private static string LabelOf(MergeProject project, SourceRole role)
    {
        ProjectSource? s = project.Source(role);
        return s is null || s.Label.Length == 0 ? $"{role}" : $"{role} · {s.Label}";
    }
}
