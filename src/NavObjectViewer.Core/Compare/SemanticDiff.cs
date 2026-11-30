using NavObjectViewer.Core.Model;

namespace NavObjectViewer.Core.Compare;

public enum DiffKind { Unchanged, Added, Removed, Changed }

/// <summary>One node of a semantic diff: a section, property, element or CODE member present on either side.</summary>
public sealed class NodeDiff
{
    private readonly List<NodeDiff> _children = [];

    internal NodeDiff(DiffKind kind, CalNode? left, CalNode? right)
    {
        Kind = kind;
        Left = left;
        Right = right;
    }

    public DiffKind Kind { get; internal set; }
    public CalNode? Left { get; }
    public CalNode? Right { get; }
    public CalNode Node => Right ?? Left!;
    public CalNodeKind NodeKind => Node.Kind;
    public string Key => Node.Key;
    public string Path => Node.Path;
    public NodeDiff? Parent { get; private set; }
    public IReadOnlyList<NodeDiff> Children => _children;

    internal void Add(NodeDiff child)
    {
        child.Parent = this;
        _children.Add(child);
    }

    public IEnumerable<NodeDiff> Descendants()
    {
        foreach (NodeDiff c in _children)
        {
            yield return c;
            foreach (NodeDiff d in c.Descendants())
                yield return d;
        }
    }

    public override string ToString() => $"{Kind} {Path}";
}

public sealed record DiffOptions
{
    /// <summary>Treat Date, Time and Modified in OBJECT-PROPERTIES as unchanged.</summary>
    public bool IgnoreTimestamps { get; init; } = true;

    /// <summary>Treat the Version List as unchanged (it is merged by its own rules).</summary>
    public bool IgnoreVersionList { get; init; }

    public static DiffOptions Default { get; } = new();
}

public sealed class ObjectDiff
{
    internal ObjectDiff(CalObject left, CalObject right, NodeDiff root)
    {
        Left = left;
        Right = right;
        Root = root;
    }

    public CalObject Left { get; }
    public CalObject Right { get; }
    public NodeDiff Root { get; }
    public bool HasChanges => Root.Kind != DiffKind.Unchanged;

    /// <summary>The smallest changed units: added/removed nodes and changed leaves (not their changed parents).</summary>
    public IEnumerable<NodeDiff> Changes =>
        Root.Descendants().Where(d => d.Kind is DiffKind.Added or DiffKind.Removed
                                      || (d.Kind == DiffKind.Changed && d.Children.All(c => c.Kind == DiffKind.Unchanged)));

    public string LeftText(NodeDiff d) => d.Left is null ? string.Empty : Left.GetText(d.Left);
    public string RightText(NodeDiff d) => d.Right is null ? string.Empty : Right.GetText(d.Right);
}

/// <summary>
/// Compares two versions of one object node by node: children are matched by key
/// (field number, control id, procedure Name@Id, ...), so moving or renumbering lines
/// inside the export does not produce noise. Leaves compare by normalized text
/// (line endings, trailing whitespace and blank lines ignored).
/// </summary>
public static class SemanticDiff
{
    private static readonly HashSet<string> StampProperties = new(StringComparer.Ordinal)
    {
        "Date", "Time", "Modified",
    };

    public static ObjectDiff Compare(CalObject left, CalObject right, DiffOptions? options = null)
    {
        options ??= DiffOptions.Default;
        var root = new NodeDiff(DiffKind.Unchanged, left.Root, right.Root);
        DiffChildren(left, right, left.Root, right.Root, root, options);
        root.Kind = root.Children.Any(c => c.Kind != DiffKind.Unchanged) ? DiffKind.Changed : DiffKind.Unchanged;
        return new ObjectDiff(left, right, root);
    }

    private static void DiffChildren(CalObject lo, CalObject ro, CalNode l, CalNode r, NodeDiff parent, DiffOptions options)
    {
        List<CalNode> lc = Meaningful(l);
        List<CalNode> rc = Meaningful(r);
        var leftByKey = lc.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var rightKeys = rc.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);

        // Right order drives the output; removed left nodes are placed after their left predecessor.
        int li = 0;
        foreach (CalNode rn in rc)
        {
            if (leftByKey.TryGetValue(rn.Key, out CalNode? ln))
            {
                for (; li < lc.Count && lc[li] != ln; li++)
                    if (!rightKeys.Contains(lc[li].Key))
                        parent.Add(new NodeDiff(DiffKind.Removed, lc[li], null));
                li = Math.Max(li, lc.IndexOf(ln) + 1);
                parent.Add(DiffPair(lo, ro, ln, rn, options));
            }
            else
            {
                parent.Add(new NodeDiff(DiffKind.Added, null, rn));
            }
        }

        for (; li < lc.Count; li++)
            if (!rightKeys.Contains(lc[li].Key))
                parent.Add(new NodeDiff(DiffKind.Removed, lc[li], null));
    }

    private static NodeDiff DiffPair(CalObject lo, CalObject ro, CalNode l, CalNode r, DiffOptions options)
    {
        var d = new NodeDiff(DiffKind.Unchanged, l, r);

        if (l.Kind == CalNodeKind.Property && l.Parent?.Key == "OBJECT-PROPERTIES"
            && ((options.IgnoreTimestamps && StampProperties.Contains(l.Key))
                || (options.IgnoreVersionList && l.Key == "Version List")))
            return d;

        bool lComposite = Meaningful(l).Count > 0;
        bool rComposite = Meaningful(r).Count > 0;
        if (lComposite && rComposite)
        {
            DiffChildren(lo, ro, l, r, d, options);
            if (d.Children.Any(c => c.Kind != DiffKind.Unchanged))
                d.Kind = DiffKind.Changed;
            else if (!Meaningful(l).Select(c => c.Key).SequenceEqual(Meaningful(r).Select(c => c.Key)))
                d.Kind = DiffKind.Changed; // same children, different order (e.g. moved controls)
            return d;
        }

        if (Normalize(lo.GetText(l)) != Normalize(ro.GetText(r)))
            d.Kind = DiffKind.Changed;
        return d;
    }

    private static List<CalNode> Meaningful(CalNode node)
        => node.Children.Where(c => c.Kind != CalNodeKind.Trivia).ToList();

    /// <summary>Text with line endings, trailing whitespace and blank lines normalized away.</summary>
    public static string Normalize(string text)
    {
        var lines = text.Split('\n')
            .Select(l => l.TrimEnd('\r', ' ', '\t'))
            .Where(l => l.Length > 0);
        return string.Join('\n', lines);
    }
}
