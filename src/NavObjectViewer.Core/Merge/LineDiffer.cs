namespace NavObjectViewer.Core.Merge;

/// <summary>A replaced range: base lines [AStart, AEnd) become side lines [BStart, BEnd).</summary>
public readonly record struct LineHunk(int AStart, int AEnd, int BStart, int BEnd);

/// <summary>
/// Myers O(ND) diff on line arrays (exact string equality). Works on the arrays directly,
/// so empty and trailing lines are never lost. Very different inputs (edit distance above
/// <see cref="MaxEditDistance"/>) degrade to one hunk replacing everything.
/// </summary>
public static class LineDiffer
{
    public const int MaxEditDistance = 4000;

    public static List<LineHunk> Diff(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        // Trim common prefix and suffix; most merges touch a few lines of a large body.
        int prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix])
            prefix++;
        int suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix])
            suffix++;

        int n = a.Count - prefix - suffix;
        int m = b.Count - prefix - suffix;
        if (n == 0 && m == 0)
            return [];
        if (n == 0 || m == 0)
            return [new LineHunk(prefix, prefix + n, prefix, prefix + m)];

        List<(int X, int Y)>? path = Myers(a, b, prefix, n, m);
        if (path is null)
            return [new LineHunk(prefix, prefix + n, prefix, prefix + m)];

        // Turn the path of (x, y) points into hunks of non-diagonal moves.
        var hunks = new List<LineHunk>();
        int i = 0;
        while (i < path.Count - 1)
        {
            (int x0, int y0) = path[i];
            (int x1, int y1) = path[i + 1];
            if (x1 - x0 == 1 && y1 - y0 == 1 && a[prefix + x0] == b[prefix + y0])
            {
                i++;
                continue;
            }

            int sx = x0, sy = y0;
            int j = i;
            while (j < path.Count - 1)
            {
                (int px, int py) = path[j];
                (int qx, int qy) = path[j + 1];
                bool diagonal = qx - px == 1 && qy - py == 1 && a[prefix + px] == b[prefix + py];
                if (diagonal)
                    break;
                j++;
            }
            (int ex, int ey) = path[j];
            hunks.Add(new LineHunk(prefix + sx, prefix + ex, prefix + sy, prefix + ey));
            i = j;
        }
        return hunks;
    }

    /// <summary>Shortest edit path from (0,0) to (n,m) as unit steps, or null when too expensive.</summary>
    private static List<(int, int)>? Myers(IReadOnlyList<string> a, IReadOnlyList<string> b, int off, int n, int m)
    {
        int max = Math.Min(n + m, MaxEditDistance);
        var v = new int[2 * max + 2];
        var trace = new List<int[]>();

        for (int d = 0; d <= max; d++)
        {
            trace.Add((int[])v.Clone());
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[max + k - 1] < v[max + k + 1]) ? v[max + k + 1] : v[max + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[off + x] == b[off + y])
                {
                    x++;
                    y++;
                }
                v[max + k] = x;
                if (x >= n && y >= m)
                    return Backtrack(trace, max, n, m);
            }
        }
        return null;
    }

    private static List<(int, int)> Backtrack(List<int[]> trace, int max, int n, int m)
    {
        var points = new List<(int, int)> { (n, m) };
        int x = n, y = m;
        for (int d = trace.Count - 1; d > 0; d--)
        {
            int[] v = trace[d];
            int k = x - y;
            int prevK = k == -d || (k != d && v[max + k - 1] < v[max + k + 1]) ? k + 1 : k - 1;
            int prevX = v[max + prevK];
            int prevY = prevX - prevK;
            while (x > prevX && y > prevY)
            {
                x--;
                y--;
                points.Add((x, y));
            }
            x = prevX;
            y = prevY;
            points.Add((x, y));
        }
        while (x > 0 && y > 0)
        {
            x--;
            y--;
            points.Add((x, y));
        }
        points.Reverse();
        return points;
    }
}
