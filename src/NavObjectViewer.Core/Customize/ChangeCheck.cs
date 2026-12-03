using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Customize;

/// <summary>What a change check needs to know about the rest of the database.</summary>
public interface IChangeContext
{
    /// <summary>Names an object defines; null when the object is in no export and no change.</summary>
    ObjectSymbols? Symbols(NavObjectType type, int id);

    /// <summary>True when the object is in an export or the change set.</summary>
    bool Exists(NavObjectType type, int id);

    /// <summary>True when the object is in one of the exports (changes not counted).</summary>
    bool InExports(NavObjectType type, int id);

    /// <summary>Content hash of the database object now (null when not in the database export).</summary>
    string? DatabaseHash(NavObjectType type, int id);

    ProjectRules Rules { get; }
}

/// <summary>
/// Deterministic checks on a changed or new object before anyone can accept it: CP850, it parses,
/// the header is unchanged, BEGIN/END balance, no duplicate declarations, field numbers or names,
/// C/SIDE name lengths, and on the changed lines every name must exist (<see cref="SymbolCheck"/>).
/// </summary>
public static partial class ChangeCheck
{
    [GeneratedRegex(@"\b(?<kind>Record|Table|Page|Report|Codeunit|XMLport|Query)\s?(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ObjectReferenceRegex();

    [GeneratedRegex(@"^(\d+)~\d+$")]
    private static partial Regex RepeatedNumberRegex();

    public const int MaxNameLength = 30;

    public static ProposalCheckResult Run(ObjectChange change, string? originalText, IChangeContext context)
    {
        var items = new List<CheckItem>();
        string label = change.Key;
        void Add(CheckSeverity s, string m) => items.Add(new CheckItem(s, label, m));

        try
        {
            Encodings.NavStrict.GetBytes(change.Text);
        }
        catch (EncoderFallbackException ex)
        {
            Add(CheckSeverity.Error, $"CP850 cannot store '{ex.CharUnknown}' — C/SIDE would import '?'. Use characters of code page 850.");
        }

        CalObject cal = CalParser.Parse(Encodings.Nav.GetBytes(change.Text));
        foreach (CalDiagnostic d in cal.Diagnostics.Take(3))
            Add(CheckSeverity.Error, $"Does not parse: {d.Message} (line {d.Line + 1}).");
        if (cal.Type != change.Type || cal.Id != change.Id)
        {
            Add(CheckSeverity.Error, $"The text starts with \"OBJECT {cal.Type} {cal.Id}\" but belongs to {change.Key}. Do not change the object header.");
            return new ProposalCheckResult(items);
        }
        if (cal.Name.Length > MaxNameLength)
            Add(CheckSeverity.Error, $"Object name \"{cal.Name}\" is longer than {MaxNameLength} characters.");

        CalObject? original = originalText is null ? null : CalParser.Parse(Encodings.Nav.GetBytes(originalText));
        HashSet<int> changed = ChangedLines(original, cal);
        if (original is not null && changed.Count == 0)
            Add(CheckSeverity.Info, "No difference to the database export.");

        CheckStructure(cal, original, changed, Add);

        if (cal.Diagnostics.Count == 0)
            SymbolCheck.Run(cal, changed, context.Symbols, (s, m) => Add(s, m));

        // Objects referenced on changed lines must exist somewhere.
        var missing = new SortedSet<string>();
        foreach (int i in changed)
            foreach (Match m in ObjectReferenceRegex().Matches(cal.Lines[i].Text))
            {
                NavObjectType type = m.Groups["kind"].Value.Equals("Record", StringComparison.OrdinalIgnoreCase)
                    ? NavObjectType.Table : NavObjectTypes.Parse(m.Groups["kind"].Value);
                int id = int.Parse(m.Groups["id"].Value);
                if (id != 0 && id < SymbolCheck.SystemIdStart && !(type == cal.Type && id == cal.Id) && !context.Exists(type, id))
                    missing.Add($"{type} {id}");
            }
        if (missing.Count > 0)
            Add(CheckSeverity.Warning, $"References objects that are in no export: {string.Join(", ", missing)}. Make sure they exist in the database, or ask the user for an export.");

        ProjectRules rules = context.Rules;
        if (rules.ProtectedObjects.Any(p => string.Equals(p.Trim(), change.Key, StringComparison.OrdinalIgnoreCase)))
            Add(CheckSeverity.Error, $"{change.Key} is protected in this project and must not be changed.");

        if (change.IsNew)
        {
            if (context.InExports(change.Type, change.Id) && context.DatabaseHash(change.Type, change.Id) is null)
                Add(CheckSeverity.Warning, $"{change.Key} exists in another export of the project; make sure the number is free in the customer database.");
            if (rules.IdRangesB.Count > 0 && !IdRanges.Contains(rules.IdRangesB, change.Id))
                Add(CheckSeverity.Warning, $"{change.Id} is outside the project's ID range ({string.Join(", ", rules.IdRangesB)}).");
        }
        else if (context.DatabaseHash(change.Type, change.Id) is { } hash && change.BaseHash.Length > 0 && hash != change.BaseHash)
            Add(CheckSeverity.Warning, "The database export of this object changed after the change was started; review the diff.");

        if (!change.IsNew && rules.ModificationMarker.Trim().Length > 0)
            CheckMarker(cal, changed, rules.ModificationMarker.Trim(), Add);

        return new ProposalCheckResult(items.OrderBy(i => i.Severity).ToList());
    }

    /// <summary>Lines (0-based) of <paramref name="cal"/> that differ from the original; all lines of a new object.</summary>
    public static HashSet<int> ChangedLines(CalObject? original, CalObject cal)
    {
        if (original is null)
            return Enumerable.Range(0, cal.Lines.Count).ToHashSet();
        var result = new HashSet<int>();
        foreach (LineHunk h in LineDiffer.Diff(original.Lines.Select(l => l.Text).ToList(), cal.Lines.Select(l => l.Text).ToList()))
            for (int j = h.BStart; j < h.BEnd; j++)
                result.Add(j);
        return result;
    }

    private static void CheckStructure(CalObject cal, CalObject? original, HashSet<int> changed, Action<CheckSeverity, string> add)
    {
        bool Touched(CalNode n) => Enumerable.Range(n.StartLine, n.EndLine - n.StartLine).Any(changed.Contains);
        CalNode? Before(CalNode n) => original is null ? null : TextEdits.FindNode(original, Keys(n));

        foreach (CalNode n in cal.Root.Descendants().Where(n => n.Kind is CalNodeKind.Procedure
                     || (n.Kind == CalNodeKind.Property && n.Children.Count == 0 && n.Name is { } name && name.StartsWith("On", StringComparison.Ordinal))))
        {
            if (!Touched(n) || ImportCheck.BlockBalance(cal.GetText(n)) == 0)
                continue;
            if (Before(n) is { } b && ImportCheck.BlockBalance(original!.GetText(b)) != 0)
                continue;
            add(CheckSeverity.Error, $"{n.Path}: BEGIN/CASE and END do not balance.");
        }

        var unbalancedBefore = original is null
            ? new HashSet<string>()
            : SymbolCheck.Bodies(original).Where(b => !b.Balanced).Select(b => b.Unit.Path).ToHashSet();
        foreach (SymbolCheck.CodeBody body in SymbolCheck.Bodies(cal).Where(b => !b.Balanced && b.Unit.Kind == CalNodeKind.Element))
            if (Touched(body.Unit) && !unbalancedBefore.Contains(body.Unit.Path))
                add(CheckSeverity.Error, $"{body.Unit.Path}: a trigger's BEGIN/CASE and END do not balance.");

        foreach (CalNode n in cal.Root.Descendants().Where(n => n.Kind is CalNodeKind.Procedure or CalNodeKind.Variables))
        {
            if (!Touched(n))
                continue;
            List<string> dups = ProposalCheck.Duplicates(cal.GetText(n));
            if (dups.Count == 0 || (Before(n) is { } b && ProposalCheck.Duplicates(original!.GetText(b)).Count > 0))
                continue;
            add(CheckSeverity.Error, $"{n.Path}: declared twice: {string.Join(", ", dups)}.");
        }

        foreach (CalNode n in cal.Root.Descendants().Where(n => n.Kind == CalNodeKind.Element && RepeatedNumberRegex().IsMatch(n.Key)))
            if (Before(n) is null)
                add(CheckSeverity.Error, $"{n.Parent?.Path}: number {RepeatedNumberRegex().Match(n.Key).Groups[1].Value} is used twice.");

        if (cal.Section("FIELDS") is { } fields)
        {
            var before = original?.Section("FIELDS")?.Children.Where(c => c.Kind == CalNodeKind.Element && c.Name is not null)
                .GroupBy(c => c.Name!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            foreach (var g in fields.Children.Where(c => c.Kind == CalNodeKind.Element && c.Name is { Length: > 0 })
                         .GroupBy(c => c.Name!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                if (!before.Contains(g.Key))
                    add(CheckSeverity.Error, $"Field name \"{g.Key}\" is used by fields {string.Join(" and ", g.Select(f => f.Key))}.");
            foreach (CalNode f in fields.Children.Where(c => c.Kind == CalNodeKind.Element && c.Name is { Length: > MaxNameLength } && Touched(c)))
                add(CheckSeverity.Error, $"Field {f.Key} name \"{f.Name}\" is longer than {MaxNameLength} characters.");
        }
    }

    /// <summary>Changed code should carry the project's modification marker (a warning, not an error).</summary>
    private static void CheckMarker(CalObject cal, HashSet<int> changed, string marker, Action<CheckSeverity, string> add)
    {
        var code = SymbolCheck.Bodies(cal).SelectMany(b => b.Lines.Select(l => l.Line)).ToHashSet();
        var lines = changed.Where(i => code.Contains(i) && !cal.Lines[i].IsBlank).Order().ToList();
        var blocks = new List<(int From, int To)>();
        foreach (int i in lines)
        {
            if (blocks.Count > 0 && i <= blocks[^1].To + 1)
                blocks[^1] = (blocks[^1].From, i);
            else
                blocks.Add((i, i));
        }

        int unmarked = 0;
        var first = new List<string>();
        foreach ((int from, int to) in blocks)
        {
            bool marked = false;
            for (int i = Math.Max(0, from - 3); i <= Math.Min(cal.Lines.Count - 1, to + 3) && !marked; i++)
                marked = cal.Lines[i].Text.Contains(marker, StringComparison.OrdinalIgnoreCase);
            if (marked)
                continue;
            unmarked++;
            if (first.Count < 3)
                first.Add(from == to ? $"{from + 1}" : $"{from + 1}-{to + 1}");
        }
        if (unmarked > 0)
            add(CheckSeverity.Warning, $"Changed code without the marker {marker} at line(s) {string.Join(", ", first)}{(unmarked > 3 ? ", …" : "")}.");
    }

    private static List<string> Keys(CalNode n)
    {
        var keys = new List<string>();
        for (CalNode? x = n; x is not null && x.Kind != CalNodeKind.Object; x = x.Parent)
            if (x.Kind != CalNodeKind.Trivia)
                keys.Insert(0, x.Key);
        return keys;
    }

    /// <summary>A short report of a check result for the AI or the log.</summary>
    public static string Describe(ObjectChange change)
    {
        var sb = new StringBuilder($"{change.Key} {change.Name}{(change.IsNew ? " (new)" : "")} — {change.Status}");
        if (change.Check is { } c)
            sb.Append(c.IsValid ? ", checks passed" : $", {c.Errors.Count()} check error(s)");
        return sb.ToString();
    }
}

/// <summary>Object ID ranges like "50000..99999", "50000-50099" or "50010".</summary>
public static class IdRanges
{
    public static IEnumerable<(int From, int To)> Parse(IEnumerable<string> ranges)
    {
        foreach (string r in ranges)
        {
            string[] parts = r.Split(["..", "-"], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && int.TryParse(parts[0], out int single))
                yield return (single, single);
            else if (parts.Length == 2 && int.TryParse(parts[0], out int a) && int.TryParse(parts[1], out int b))
                yield return (Math.Min(a, b), Math.Max(a, b));
        }
    }

    public static bool Contains(IEnumerable<string> ranges, int id) => Parse(ranges).Any(r => id >= r.From && id <= r.To);
}
