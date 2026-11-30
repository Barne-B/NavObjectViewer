using System.Text;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace NavObjectViewer.Core.Compare;

public enum LineChange { Unchanged, Inserted, Deleted, Modified, Imaginary }

/// <summary>One row of a side-by-side diff; a missing line on one side is <see cref="LineChange.Imaginary"/>.</summary>
public sealed record DiffLine(int? Number, string Text, LineChange Change);

public sealed record SideBySide(IReadOnlyList<DiffLine> Left, IReadOnlyList<DiffLine> Right)
{
    public bool HasChanges => Left.Any(l => l.Change != LineChange.Unchanged) || Right.Any(l => l.Change != LineChange.Unchanged);
}

/// <summary>Line-level diffs for display and for compact text output (MCP).</summary>
public static class LineDiff
{
    private static readonly Differ Differ = new();

    public static SideBySide SideBySide(string left, string right, bool ignoreWhitespace = false)
    {
        var builder = new SideBySideDiffBuilder(Differ);
        SideBySideDiffModel model = builder.BuildDiffModel(left, right, ignoreWhitespace);
        return new SideBySide(Map(model.OldText), Map(model.NewText));
    }

    /// <summary>Unified diff ("-"/"+"/" " prefixes) with <paramref name="context"/> unchanged lines around each hunk.</summary>
    public static string Unified(string left, string right, int context = 2, bool ignoreWhitespace = true)
    {
        SideBySide sbs = SideBySide(left, right, ignoreWhitespace);
        var rows = new List<(char Mark, string Text)>();
        for (int i = 0; i < sbs.Left.Count; i++)
        {
            DiffLine l = sbs.Left[i];
            DiffLine r = sbs.Right[i];
            if (l.Change == LineChange.Unchanged && r.Change == LineChange.Unchanged)
            {
                rows.Add((' ', l.Text));
                continue;
            }
            if (l.Change != LineChange.Imaginary)
                rows.Add(('-', l.Text));
            if (r.Change != LineChange.Imaginary)
                rows.Add(('+', r.Text));
        }

        var keep = new bool[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Mark == ' ')
                continue;
            for (int k = Math.Max(0, i - context); k <= Math.Min(rows.Count - 1, i + context); k++)
                keep[k] = true;
        }

        var sb = new StringBuilder();
        bool gap = false;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!keep[i])
            {
                gap = true;
                continue;
            }
            if (gap && sb.Length > 0)
                sb.Append("  …\n");
            gap = false;
            sb.Append(rows[i].Mark).Append(' ').Append(rows[i].Text).Append('\n');
        }
        return sb.ToString();
    }

    private static List<DiffLine> Map(DiffPaneModel pane)
        => pane.Lines.Select(l => new DiffLine(l.Position, l.Text ?? string.Empty, l.Type switch
        {
            ChangeType.Inserted => LineChange.Inserted,
            ChangeType.Deleted => LineChange.Deleted,
            ChangeType.Modified => LineChange.Modified,
            ChangeType.Imaginary => LineChange.Imaginary,
            _ => LineChange.Unchanged,
        })).ToList();
}
