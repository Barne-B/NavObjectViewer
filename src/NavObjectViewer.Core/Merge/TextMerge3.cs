namespace NavObjectViewer.Core.Merge;

/// <summary>Result of a line-based three-way merge.</summary>
public sealed record TextMergeResult(
    IReadOnlyList<string> Lines,
    int ConflictCount,
    IReadOnlyList<string> LinesTargetFirst,
    IReadOnlyList<string> LinesOtherFirst)
{
    public bool HasConflicts => ConflictCount > 0;
}

/// <summary>
/// diff3-style merge of line lists: changes of both sides relative to the base are applied
/// when their base ranges do not overlap or touch. Overlapping changes that differ are
/// conflicts; <see cref="TextMergeResult.Lines"/> keeps the target's version there, the
/// two "both" variants contain target+other and other+target.
/// </summary>
public static class TextMerge3
{
    private sealed record Hunk(int Start, int End, string[] Lines, bool IsTarget);

    public static TextMergeResult Merge(IReadOnlyList<string> baseLines, IReadOnlyList<string> target, IReadOnlyList<string> other)
    {
        List<Hunk> t = Hunks(baseLines, target, isTarget: true);
        List<Hunk> o = Hunks(baseLines, other, isTarget: false);

        var result = new List<string>();
        var targetFirst = new List<string>();
        var otherFirst = new List<string>();
        int conflicts = 0;
        int pos = 0;

        // Walk both hunk lists in base order, grouping hunks whose ranges overlap or touch.
        var all = t.Concat(o).OrderBy(h => h.Start).ThenBy(h => h.End).ToList();
        int i = 0;
        while (i < all.Count)
        {
            int groupStart = all[i].Start;
            int groupEnd = all[i].End;
            var group = new List<Hunk> { all[i] };
            i++;
            while (i < all.Count && all[i].Start <= groupEnd)
            {
                group.Add(all[i]);
                groupEnd = Math.Max(groupEnd, all[i].End);
                i++;
            }

            AppendBase(baseLines, pos, groupStart, result, targetFirst, otherFirst);
            pos = groupEnd;

            List<Hunk> tg = group.Where(h => h.IsTarget).ToList();
            List<Hunk> og = group.Where(h => !h.IsTarget).ToList();
            if (og.Count == 0 || tg.Count == 0)
            {
                string[] side = Rebuild(baseLines, groupStart, groupEnd, group);
                AddAll(side, result, targetFirst, otherFirst);
                continue;
            }

            string[] tSide = Rebuild(baseLines, groupStart, groupEnd, tg);
            string[] oSide = Rebuild(baseLines, groupStart, groupEnd, og);
            if (tSide.SequenceEqual(oSide))
            {
                AddAll(tSide, result, targetFirst, otherFirst);
                continue;
            }

            conflicts++;
            result.AddRange(tSide);
            targetFirst.AddRange(tSide);
            targetFirst.AddRange(oSide);
            otherFirst.AddRange(oSide);
            otherFirst.AddRange(tSide);
        }

        AppendBase(baseLines, pos, baseLines.Count, result, targetFirst, otherFirst);
        return new TextMergeResult(result, conflicts, targetFirst, otherFirst);
    }

    /// <summary>Convenience overload on whole texts; line endings follow the target ("\r\n" when it has any).</summary>
    public static (string Text, int Conflicts, string TargetFirst, string OtherFirst) Merge(string baseText, string target, string other)
    {
        string eol = target.Contains("\r\n") || (target.Length == 0 && baseText.Contains("\r\n")) ? "\r\n" : "\n";
        bool trailing = target.EndsWith('\n') || (target.Length == 0 && other.EndsWith('\n'));
        TextMergeResult r = Merge(Split(baseText), Split(target), Split(other));
        return (Join(r.Lines, eol, trailing), r.ConflictCount, Join(r.LinesTargetFirst, eol, trailing), Join(r.LinesOtherFirst, eol, trailing));
    }

    public static string[] Split(string text)
    {
        if (text.Length == 0)
            return [];
        string t = text.EndsWith('\n') ? text[..^1] : text;
        return t.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
    }

    private static string Join(IReadOnlyList<string> lines, string eol, bool trailing)
        => lines.Count == 0 ? string.Empty : string.Join(eol, lines) + (trailing ? eol : string.Empty);

    private static List<Hunk> Hunks(IReadOnlyList<string> baseLines, IReadOnlyList<string> side, bool isTarget)
        => LineDiffer.Diff(baseLines, side)
            .Select(h => new Hunk(h.AStart, h.AEnd, side.Skip(h.BStart).Take(h.BEnd - h.BStart).ToArray(), isTarget))
            .ToList();

    /// <summary>Base[start..end) with the given non-overlapping hunks of one side applied.</summary>
    private static string[] Rebuild(IReadOnlyList<string> baseLines, int start, int end, List<Hunk> hunks)
    {
        var lines = new List<string>();
        int pos = start;
        foreach (Hunk h in hunks.OrderBy(h => h.Start).ThenBy(h => h.End))
        {
            for (; pos < h.Start; pos++)
                lines.Add(baseLines[pos]);
            lines.AddRange(h.Lines);
            pos = Math.Max(pos, h.End);
        }
        for (; pos < end; pos++)
            lines.Add(baseLines[pos]);
        return lines.ToArray();
    }

    private static void AppendBase(IReadOnlyList<string> baseLines, int from, int to, params List<string>[] targets)
    {
        for (int k = from; k < to; k++)
            foreach (List<string> t in targets)
                t.Add(baseLines[k]);
    }

    private static void AddAll(string[] lines, params List<string>[] targets)
    {
        foreach (List<string> t in targets)
            t.AddRange(lines);
    }
}
