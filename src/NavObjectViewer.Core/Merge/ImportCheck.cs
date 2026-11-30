using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

public enum CheckSeverity { Error, Warning, Info }

public sealed record CheckItem(CheckSeverity Severity, string Object, string Message);

public sealed record ImportCheckResult(IReadOnlyList<CheckItem> Items, string Instructions)
{
    public bool HasErrors => Items.Any(i => i.Severity == CheckSeverity.Error);
}

/// <summary>
/// Checks the merge result before it goes to a customer system, where it can only be imported
/// and compiled by hand over remote desktop: everything that would fail or surprise there is
/// reported here, plus import and compile steps with filters for exactly the changed objects.
/// </summary>
public static partial class ImportCheck
{
    [GeneratedRegex(@"\b(?<kind>Record|Table|Page|Report|Codeunit|XMLport|Query)\s?(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceRegex();

    public static ImportCheckResult Run(MergeRun run)
    {
        var items = new List<CheckItem>();
        List<ObjectMerge> changed = run.Objects.Where(MergeOutput.DiffersFromTarget).ToList();

        foreach (ObjectMerge om in run.Objects)
        {
            foreach (MergeConflict c in om.Conflicts.Where(c => !c.IsResolved))
                items.Add(new CheckItem(CheckSeverity.Error, Label(om), $"Open conflict {c.Kind} at {(c.Path.Length == 0 ? "object level" : c.Path)} — the target's version would be imported."));
            foreach (ExportNeed n in om.Needs)
                items.Add(new CheckItem(CheckSeverity.Error, Label(om), $"Needs an export from {n.Role}: {n.Reason}."));
            if (om.Outcome == MergeOutcome.Deleted && om.Target is not null)
                items.Add(new CheckItem(CheckSeverity.Warning, Label(om), "Deleted in the result. A text import cannot delete objects — delete it in the Object Designer."));
        }

        foreach (var dup in run.Objects.Where(o => o.Result is not null).GroupBy(o => (o.Type, o.Id)).Where(g => g.Count() > 1))
            items.Add(new CheckItem(CheckSeverity.Error, $"{dup.Key.Type} {dup.Key.Id}", "The result contains this object more than once."));

        var known = new HashSet<(NavObjectType, int)>(
            run.Objects.Where(o => o.Result is not null).Select(o => (o.Type, o.Id))
                .Concat(run.Target.Objects.Select(o => (o.Type, o.Id)))
                .Concat(run.Other.Objects.Select(o => (o.Type, o.Id)))
                .Concat(run.Base?.Objects.Select(o => (o.Type, o.Id)) ?? []));
        var unknownRefs = new SortedDictionary<string, SortedSet<string>>();

        foreach (ObjectMerge om in changed)
        {
            CalObject parsed = CalParser.Parse(om.Result!);
            if (parsed.Diagnostics.Count > 0)
                items.Add(new CheckItem(CheckSeverity.Error, Label(om), $"The result does not parse: {parsed.Diagnostics[0].Message} (line {parsed.Diagnostics[0].Line})."));

            foreach (CalNode n in parsed.Root.Descendants().Where(IsCode))
            {
                int balance = BlockBalance(parsed.GetText(n));
                if (balance != 0)
                    items.Add(new CheckItem(CheckSeverity.Warning, Label(om), $"{n.Path}: BEGIN/CASE and END do not balance ({(balance > 0 ? "missing END" : "extra END")})."));
            }

            string text = Encodings.Nav.GetString(om.Result!);
            foreach (Match m in ReferenceRegex().Matches(text))
            {
                NavObjectType type = m.Groups["kind"].Value.Equals("Record", StringComparison.OrdinalIgnoreCase)
                    ? NavObjectType.Table
                    : NavObjectTypes.Parse(m.Groups["kind"].Value);
                int id = int.Parse(m.Groups["id"].Value);
                if (id == 0 || known.Contains((type, id)))
                    continue;
                string key = $"{type} {id}";
                if (!unknownRefs.TryGetValue(key, out var users))
                    unknownRefs[key] = users = [];
                users.Add($"{om.Type} {om.Id}");
            }
        }

        foreach ((string target, SortedSet<string> users) in unknownRefs)
            items.Add(new CheckItem(CheckSeverity.Info, target,
                $"Referenced by {string.Join(", ", users.Take(5))}{(users.Count > 5 ? ", …" : "")} but in none of the exports — make sure it exists in the target database."));

        return new ImportCheckResult(
            items.OrderBy(i => i.Severity).ThenBy(i => i.Object).ToList(),
            Instructions(run, changed));
    }

    public static string Format(ImportCheckResult result)
    {
        var sb = new StringBuilder();
        int errors = result.Items.Count(i => i.Severity == CheckSeverity.Error);
        int warnings = result.Items.Count(i => i.Severity == CheckSeverity.Warning);
        sb.AppendLine(errors == 0 && warnings == 0 ? "Pre-import check passed." : $"Pre-import check: {errors} error(s), {warnings} warning(s).");
        foreach (CheckItem i in result.Items)
            sb.AppendLine($"  [{i.Severity}] {i.Object}: {i.Message}");
        sb.AppendLine();
        sb.Append(result.Instructions);
        return sb.ToString();
    }

    private static string Instructions(MergeRun run, List<ObjectMerge> changed)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Import into {run.TargetSide} ({changed.Count} changed object(s)):");
        sb.AppendLine("  1. Back up the objects first: Object Designer → filter below → File → Export (.fob).");
        sb.AppendLine("  2. File → Import → the exported .txt (\"changed only\"). Check the Import Worksheet; for objects that exist, choose Replace.");
        sb.AppendLine("  3. Compile with the same filters: select all → Tools → Compile (F11).");
        foreach (var g in changed.GroupBy(o => o.Type).OrderBy(g => g.Key))
            sb.AppendLine($"     {g.Key,-9} ID filter: {ExportRequests.Compress(g.Select(o => o.Id))}");
        var deleted = run.Objects.Where(o => o.Outcome == MergeOutcome.Deleted && o.Target is not null).ToList();
        if (deleted.Count > 0)
        {
            sb.AppendLine("  4. Delete in the Object Designer (a text import cannot delete):");
            foreach (var g in deleted.GroupBy(o => o.Type).OrderBy(g => g.Key))
                sb.AppendLine($"     {g.Key,-9} ID filter: {ExportRequests.Compress(g.Select(o => o.Id))}");
        }
        return sb.ToString();
    }

    private static bool IsCode(CalNode n)
        => n.Kind == CalNodeKind.Procedure
           || (n.Kind == CalNodeKind.Property && n.Children.Count == 0 && n.Name is { } name && name.StartsWith("On", StringComparison.Ordinal));

    /// <summary>
    /// BEGIN and CASE open a block, END closes one. Strings ('...'), quoted identifiers ("..."),
    /// line comments (//) and brace comments ({ }) are skipped.
    /// </summary>
    public static int BlockBalance(string code)
    {
        int balance = 0;
        int braceDepth = 0;
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (braceDepth > 0)
            {
                if (c == '{') braceDepth++;
                else if (c == '}') braceDepth--;
                continue;
            }
            switch (c)
            {
                case '{':
                    braceDepth++;
                    continue;
                case '\'':
                case '"':
                    // '' inside a string is an escaped quote, not the end.
                    int close = code.IndexOf(c, i + 1);
                    while (close >= 0 && close + 1 < code.Length && code[close + 1] == c)
                        close = code.IndexOf(c, close + 2);
                    i = close < 0 ? code.Length : close;
                    continue;
                case '/' when i + 1 < code.Length && code[i + 1] == '/':
                    int nl = code.IndexOf('\n', i);
                    i = nl < 0 ? code.Length : nl;
                    continue;
            }
            if (!char.IsLetter(c) || (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] == '_')))
                continue;
            int end = i;
            while (end < code.Length && (char.IsLetterOrDigit(code[end]) || code[end] == '_'))
                end++;
            string word = code[i..end];
            if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) || word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                balance++;
            else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                balance--;
            i = end - 1;
        }
        return balance;
    }

    private static string Label(ObjectMerge om) => $"{om.Type} {om.Id} {om.Name}";
}
