using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Compare;

public enum CompareStatus
{
    /// <summary>Same bytes.</summary>
    Identical,

    /// <summary>Only Date/Time/Modified/Version List, blank lines or whitespace differ.</summary>
    MetadataOnly,

    /// <summary>Real content differs.</summary>
    Changed,

    OnlyLeft,
    OnlyRight,
}

/// <summary>One object matched by Type + Id across two sources.</summary>
public sealed record ObjectComparison(NavObjectType Type, int Id, NavObject? Left, NavObject? Right, CompareStatus Status)
{
    public string Name => Right?.Name ?? Left?.Name ?? string.Empty;

    /// <summary>Both sides exist but carry a different object name.</summary>
    public bool IsRenamed => Left is not null && Right is not null && Left.Name != Right.Name;

    /// <summary>More than one object with this Type + Id on the left or right; only the first is compared.</summary>
    public bool HasDuplicates { get; init; }

    public bool IsDifferent => Status is CompareStatus.Changed or CompareStatus.OnlyLeft or CompareStatus.OnlyRight;

    public override string ToString() => $"{Type} {Id} {Name}: {Status}";
}

/// <summary>Object-level compare of two indexed sources using the hashes from the index.</summary>
public static class ProjectComparer
{
    public static List<ObjectComparison> Compare(IEnumerable<NavObject> left, IEnumerable<NavObject> right)
    {
        Dictionary<(NavObjectType, int), List<NavObject>> l = Group(left);
        Dictionary<(NavObjectType, int), List<NavObject>> r = Group(right);

        var result = new List<ObjectComparison>(Math.Max(l.Count, r.Count));
        foreach ((NavObjectType type, int id) key in l.Keys.Union(r.Keys).OrderBy(k => k.Item1).ThenBy(k => k.Item2))
        {
            NavObject? a = l.TryGetValue(key, out var la) ? la[0] : null;
            NavObject? b = r.TryGetValue(key, out var rb) ? rb[0] : null;
            bool dup = (la?.Count ?? 0) > 1 || (rb?.Count ?? 0) > 1;
            result.Add(new ObjectComparison(key.type, key.id, a, b, StatusOf(a, b)) { HasDuplicates = dup });
        }
        return result;
    }

    public static CompareStatus StatusOf(NavObject? left, NavObject? right)
    {
        if (left is null)
            return CompareStatus.OnlyRight;
        if (right is null)
            return CompareStatus.OnlyLeft;
        if (left.ContentHash.Length > 0 && left.ContentHash == right.ContentHash)
            return CompareStatus.Identical;
        if (left.CompareHash.Length > 0 && left.CompareHash == right.CompareHash)
            return CompareStatus.MetadataOnly;
        return CompareStatus.Changed;
    }

    private static Dictionary<(NavObjectType, int), List<NavObject>> Group(IEnumerable<NavObject> objects)
    {
        var map = new Dictionary<(NavObjectType, int), List<NavObject>>();
        foreach (NavObject o in objects)
        {
            if (!map.TryGetValue((o.Type, o.Id), out var list))
                map[(o.Type, o.Id)] = list = [];
            list.Add(o);
        }
        return map;
    }
}
