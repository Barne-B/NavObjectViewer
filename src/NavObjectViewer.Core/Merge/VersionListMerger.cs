using System.Text.RegularExpressions;

namespace NavObjectViewer.Core.Merge;

/// <summary>
/// Merges Version Lists token by token. A token is a product family prefix plus a version,
/// e.g. "NAVW19.00.00.45480" (family NAVW1), "CDO2.00" (CDO), "TSR1.1704" (TSR).
/// Per family: if only one side changed it, that side wins; if both changed, the higher
/// version wins. Families added by either side are kept, families removed by one side
/// are removed when the other side left them unchanged.
/// </summary>
public static partial class VersionListMerger
{
    // Family = letters, plus a trailing digit when it is part of a localization code such as W1.
    [GeneratedRegex(@"^(?<family>[A-Za-z]+?(?:W1)?)(?<version>\d.*)?$")]
    private static partial Regex TokenRegex();

    public static string Merge(string? baseList, string? target, string? other)
    {
        List<(string Family, string Token)> b = Tokens(baseList);
        List<(string Family, string Token)> t = Tokens(target);
        List<(string Family, string Token)> o = Tokens(other);
        var bMap = ToMap(b);
        var tMap = ToMap(t);
        var oMap = ToMap(o);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Decide(string family)
        {
            if (!seen.Add(family))
                return;
            bMap.TryGetValue(family, out string? bv);
            tMap.TryGetValue(family, out string? tv);
            oMap.TryGetValue(family, out string? ov);

            string? chosen;
            if (Same(tv, ov))
                chosen = tv;
            else if (Same(tv, bv))
                chosen = ov;      // only other changed (or removed/added)
            else if (Same(ov, bv))
                chosen = tv;      // only target changed
            else if (tv is null || ov is null)
                chosen = tv ?? ov; // one removed, the other changed: keep the change
            else
                chosen = CompareVersions(tv, ov) >= 0 ? tv : ov;

            if (chosen is not null)
                result.Add(chosen);
        }

        foreach ((string family, _) in t)
            Decide(family);
        foreach ((string family, _) in o)
            Decide(family);
        foreach ((string family, _) in b)
            Decide(family);

        return string.Join(',', result);
    }

    /// <summary>Add or replace the token of <paramref name="tag"/>'s family, e.g. tag "CDO5.00" replaces "CDO2.00".</summary>
    public static string ApplyTag(string? list, string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return list ?? string.Empty;
        string family = FamilyOf(tag.Trim());
        List<(string Family, string Token)> tokens = Tokens(list);
        int index = tokens.FindIndex(x => string.Equals(x.Family, family, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            tokens[index] = (family, tag.Trim());
        else
            tokens.Add((family, tag.Trim()));
        return string.Join(',', tokens.Select(x => x.Token));
    }

    public static string FamilyOf(string token)
    {
        Match m = TokenRegex().Match(token.Trim());
        return m.Success ? m.Groups["family"].Value.ToUpperInvariant() : token.Trim().ToUpperInvariant();
    }

    /// <summary>Compare dotted versions numerically segment by segment ("9.00.00.45480" &gt; "9.00.00.4").</summary>
    public static int CompareVersions(string tokenA, string tokenB)
    {
        string[] a = VersionPart(tokenA).Split('.');
        string[] b = VersionPart(tokenB).Split('.');
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            string sa = i < a.Length ? a[i] : "0";
            string sb = i < b.Length ? b[i] : "0";
            int cmp = long.TryParse(sa, out long na) && long.TryParse(sb, out long nb)
                ? na.CompareTo(nb)
                : string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
                return cmp;
        }
        return 0;
    }

    private static string VersionPart(string token)
    {
        Match m = TokenRegex().Match(token.Trim());
        return m.Success ? m.Groups["version"].Value : token;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static List<(string Family, string Token)> Tokens(string? list)
        => string.IsNullOrWhiteSpace(list)
            ? []
            : list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => (FamilyOf(t), t)).ToList();

    private static Dictionary<string, string> ToMap(List<(string Family, string Token)> tokens)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string family, string token) in tokens)
            map.TryAdd(family, token);
        return map;
    }
}
