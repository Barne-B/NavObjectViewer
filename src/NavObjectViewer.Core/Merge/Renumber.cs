using System.Text.RegularExpressions;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

/// <summary>
/// Renumbering for ID collisions: element numbers (fields, controls, actions) inside an
/// object, and object ids including the references other objects make to them. Reference
/// rewriting is pattern based and reports how many places it changed, so the user can
/// check them; it never touches names, which C/AL uses for most relations.
/// </summary>
public static partial class Renumber
{
    [GeneratedRegex(@"^(?<pre>\s*\{\s*)(?<num>\d+)(?<post>\s*;)")]
    private static partial Regex ElementHeader();

    [GeneratedRegex(@"^(?<pre>OBJECT\s+\[?\s*[A-Za-z]+\s+)(?<num>\d+)")]
    private static partial Regex ObjectHeader();

    /// <summary>Change the number in an element's first line ("{ 50010;  ;..."), keeping the column width.</summary>
    public static string RenumberElement(string elementText, int newNumber)
    {
        int nl = elementText.IndexOf('\n');
        string first = nl < 0 ? elementText : elementText[..nl];
        string rest = nl < 0 ? string.Empty : elementText[nl..];
        Match m = ElementHeader().Match(first);
        if (!m.Success)
            throw new InvalidOperationException("The element has no number to change.");

        string num = newNumber.ToString();
        string old = m.Groups["num"].Value;
        string post = m.Groups["post"].Value;
        // Keep the semicolon column: take spaces from the padding when the number grows.
        int pad = post.Length - post.TrimStart().Length;
        string newPost = new string(' ', Math.Max(0, pad - (num.Length - old.Length))) + post.TrimStart();
        return m.Groups["pre"].Value + num + newPost + first[m.Length..] + rest;
    }

    /// <summary>Change the id in an object's OBJECT header line.</summary>
    public static byte[] RenumberObjectHeader(byte[] objectBytes, int newId)
    {
        string text = Encodings.Nav.GetString(objectBytes);
        int nl = text.IndexOf('\n');
        string first = nl < 0 ? text : text[..nl];
        Match m = ObjectHeader().Match(first);
        if (!m.Success)
            throw new InvalidOperationException("No OBJECT header found.");
        string updated = m.Groups["pre"].Value + newId + first[m.Length..] + (nl < 0 ? string.Empty : text[nl..]);
        return Encodings.NavStrict.GetBytes(updated);
    }

    /// <summary>Rewrite references to <paramref name="type"/> <paramref name="oldId"/> in one object; returns the new bytes and the number of changes.</summary>
    public static (byte[] Bytes, int Changes) RewriteReferences(byte[] objectBytes, NavObjectType type, int oldId, int newId)
    {
        string text = Encodings.Nav.GetString(objectBytes);
        int changes = 0;
        foreach (Regex pattern in Patterns(type, oldId))
        {
            text = pattern.Replace(text, m =>
            {
                changes++;
                return m.Groups["pre"].Value + newId;
            });
        }
        return (changes == 0 ? objectBytes : Encodings.NavStrict.GetBytes(text), changes);
    }

    private static IEnumerable<Regex> Patterns(NavObjectType type, int id)
    {
        string[] keywords = type switch
        {
            NavObjectType.Table => ["Table", "Record"],
            NavObjectType.Page => ["Page"],
            NavObjectType.Report => ["Report"],
            NavObjectType.Codeunit => ["Codeunit"],
            NavObjectType.XMLport => ["XMLport"],
            NavObjectType.Query => ["Query"],
            NavObjectType.Form => ["Form"],
            NavObjectType.Dataport => ["Dataport"],
            _ => [],
        };
        foreach (string k in keywords)
        {
            // Table50010, Page 50010, Record 50010, [EventSubscriber(Codeunit,50010,...)]
            yield return new Regex($@"(?<pre>\b{k}(?:\s?|\s*,\s*)){id}\b", RegexOptions.IgnoreCase);
        }
        if (type is NavObjectType.Page or NavObjectType.Report or NavObjectType.Codeunit or NavObjectType.XMLport or NavObjectType.Query or NavObjectType.Form)
            yield return new Regex($@"(?<pre>\b{type}\.RUN(?:MODAL)?\(\s*){id}\b", RegexOptions.IgnoreCase);
        if (type == NavObjectType.Table)
            yield return new Regex($@"(?<pre>\bTableNo=){id}\b", RegexOptions.IgnoreCase);
    }

    /// <summary>The first number from <paramref name="start"/> upwards that is not in <paramref name="used"/> and lies in a range (if any).</summary>
    public static int? FreeNumber(int start, ISet<int> used, IReadOnlyList<(int From, int To)> ranges)
    {
        if (ranges.Count == 0)
        {
            for (int n = start; n < int.MaxValue; n++)
                if (!used.Contains(n))
                    return n;
            return null;
        }
        foreach ((int from, int to) in ranges.OrderBy(r => r.From))
            for (int n = Math.Max(from, start > to ? from : start); n <= to; n++)
                if (!used.Contains(n))
                    return n;
        return null;
    }
}
