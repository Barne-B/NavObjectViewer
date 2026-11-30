using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

/// <summary>
/// A suggested resolution for a conflict, made by an AI (in the app or through MCP). It is never
/// applied by itself: a person accepts it, which turns it into a normal resolution.
/// </summary>
public sealed record ConflictProposal(
    string ConflictHash,
    ConflictResolution Resolution,
    string Explanation,
    double Confidence,
    string By,
    DateTime At)
{
    /// <summary>Result of the last <see cref="ProposalCheck"/>; null when not checked yet.</summary>
    public ProposalCheckResult? Check { get; init; }
}

public sealed record ProposalCheckResult(IReadOnlyList<CheckItem> Items)
{
    public bool IsValid => Items.All(i => i.Severity != CheckSeverity.Error);
    public IEnumerable<CheckItem> Errors => Items.Where(i => i.Severity == CheckSeverity.Error);

    public string Format()
        => Items.Count == 0
            ? "All checks passed."
            : string.Join("\n", Items.Select(i => $"{(i.Severity == CheckSeverity.Error ? "✗" : i.Severity == CheckSeverity.Warning ? "!" : "·")} {i.Message}"));
}

/// <summary>
/// Deterministic checks a proposal must pass before anyone can accept it: the merged object
/// still parses, CP850 can store the text, BEGIN/END stay balanced, the text names no
/// identifier and no object that exists in none of the versions, and no side's change is
/// silently dropped.
/// </summary>
public static partial class ProposalCheck
{
    [GeneratedRegex(@"\b(?<kind>Record|Table|Page|Report|Codeunit|XMLport|Query)\s?(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ObjectReferenceRegex();

    public static ProposalCheckResult Run(MergeRun run, ObjectMerge om, MergeConflict conflict, ConflictResolution proposal)
    {
        var items = new List<CheckItem>();
        string label = $"{om.Type} {om.Id}";
        void Error(string m) => items.Add(new CheckItem(CheckSeverity.Error, label, m));
        void Warn(string m) => items.Add(new CheckItem(CheckSeverity.Warning, label, m));

        if (proposal.Kind == Resolution.Unresolved)
        {
            Error("The proposal does not resolve the conflict.");
            return new ProposalCheckResult(items);
        }

        if (!Allowed(conflict, proposal.Kind))
        {
            Error($"{proposal.Kind} is not possible for a {conflict.Kind} conflict.");
            return new ProposalCheckResult(items);
        }

        if (proposal.Kind == Resolution.Manual)
        {
            string text = proposal.Text ?? string.Empty;
            if (text.Trim().Length == 0)
                Error("The proposed text is empty; use Delete to remove the part.");
            try
            {
                Encodings.NavStrict.GetBytes(text);
            }
            catch (EncoderFallbackException ex)
            {
                Error($"CP850 cannot store a character of the proposed text ({ex.CharUnknown}); C/SIDE would import '?'.");
            }
            if (items.Count > 0)
                return new ProposalCheckResult(items);
        }

        if (proposal.Kind == Resolution.RenumberOther)
        {
            int? free = ProjectMerger.SuggestNumber(run, om, conflict);
            if (!int.TryParse(proposal.Text, out int n) || n <= 0)
                Error("Renumbering needs the new number.");
            else if (conflict.Kind == ConflictKind.ObjectIdCollision && run.Objects.Any(o => o.Type == om.Type && o.Id == n))
                Error($"{om.Type} {n} is already used{(free is null ? "" : $"; {free} is free")}.");
        }

        ObjectMerge preview;
        try
        {
            preview = ProjectMerger.Preview(run, om, conflict.Hash, proposal);
        }
        catch (Exception ex) when (ex is EncoderFallbackException or InvalidDataException or ArgumentException)
        {
            Error($"The proposal cannot be applied: {ex.Message}");
            return new ProposalCheckResult(items);
        }

        if (preview.Conflicts.FirstOrDefault(c => c.Hash == conflict.Hash) is not { IsResolved: true })
            Error("After applying the proposal the conflict is still open.");

        if (preview.Result is not null)
        {
            CalObject merged = CalParser.Parse(preview.Result);
            foreach (CalDiagnostic d in merged.Diagnostics.Take(3))
                Error($"The merged object does not parse: {d.Message} (line {d.Line}).");

            CalObject? target = om.Target is null ? null : CalParser.Parse(ObjectBytes(run.Target, om.Target));
            foreach (CalNode n in merged.Root.Descendants().Where(IsCode))
            {
                if (ImportCheck.BlockBalance(merged.GetText(n)) == 0)
                    continue;
                CalNode? before = target?.Find(n.Path.Split('/'));
                if (before is null || ImportCheck.BlockBalance(target!.GetText(before)) == 0)
                    Error($"{n.Path}: BEGIN/CASE and END do not balance after the proposal.");
            }

            // Declarations: a name or an @id declared twice in one scope does not compile.
            foreach (CalNode n in merged.Root.Descendants().Where(n => n.Kind is CalNodeKind.Procedure or CalNodeKind.Variables))
            {
                List<string> dups = Duplicates(merged.GetText(n));
                if (dups.Count == 0)
                    continue;
                CalNode? before = target?.Find(n.Path.Split('/'));
                if (before is not null && Duplicates(target!.GetText(before)).Count > 0)
                    continue; // already so in the target
                Error($"{n.Path}: declared twice: {string.Join(", ", dups)}.");
            }

            // Structure: every part of the result must exist in one of the versions. Two
            // procedure headers glued together, or a split property, show up as a new part.
            var knownParts = new HashSet<string>(StringComparer.Ordinal);
            foreach ((ExportSource? s, NavObject? o) in new[] { (run.Base, om.Base), ((ExportSource?)run.Target, om.Target), (run.Other, om.Other) })
                if (s is not null && o is not null)
                    knownParts.UnionWith(s.Parse(o).Root.Descendants().Where(Structural).Select(n => n.Path));
            List<string> newParts = merged.Root.Descendants().Where(Structural).Select(n => n.Path)
                .Where(p => !knownParts.Contains(p)).Take(5).ToList();
            if (newParts.Count > 0 && proposal.Kind != Resolution.RenumberOther)
                Error($"The result has parts that exist in no version: {string.Join(", ", newParts)}. The proposal breaks the object's structure.");
        }
        else if (proposal.Kind != Resolution.Delete)
            Error("The proposal removes the whole object.");

        if (proposal.Kind == Resolution.Manual)
            CheckManualText(run, om, conflict, proposal.Text ?? string.Empty, Error, Warn);

        if (run.Project.Rules.ProtectedObjects.Any(p => string.Equals(p.Trim(), om.Key, StringComparison.OrdinalIgnoreCase))
            && proposal.Kind != Resolution.TakeTarget)
            Warn($"{om.Key} is a protected object in this project.");

        return new ProposalCheckResult(items);
    }

    private static bool Allowed(MergeConflict c, Resolution kind) => kind switch
    {
        Resolution.TargetThenOther or Resolution.OtherThenTarget => c.TargetThenOtherText is not null,
        Resolution.RenumberOther => c.Kind is ConflictKind.BothInserted or ConflictKind.ObjectIdCollision,
        Resolution.TakeTarget => c.TargetText is not null || c.Kind == ConflictKind.ModifyDelete,
        Resolution.TakeOther => c.OtherText is not null || c.Kind == ConflictKind.ModifyDelete,
        _ => true,
    };

    private static void CheckManualText(MergeRun run, ObjectMerge om, MergeConflict conflict, string text,
        Action<string> error, Action<string> warn)
    {
        // Identifiers: everything the proposal names must exist in some version of the object
        // (or be C/AL itself). A merge only combines what the sides wrote.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((ExportSource? s, NavObject? o) in new[] { (run.Base, om.Base), ((ExportSource?)run.Target, om.Target), (run.Other, om.Other) })
            if (s is not null && o is not null)
                known.UnionWith(Identifiers(Encodings.Nav.GetString(ObjectBytes(s, o)), skipStrings: false));
        foreach (string? t in new[] { conflict.BaseText, conflict.TargetText, conflict.OtherText })
            if (t is not null)
                known.UnionWith(Identifiers(t, skipStrings: false));

        List<string> unknown = Identifiers(text, skipStrings: true)
            .Where(i => !known.Contains(i) && !CalLanguage.IsKnown(i))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
        if (unknown.Count > 0)
            error($"Names that appear in no version of {om.Key}: {string.Join(", ", unknown)}. A merge must not invent variables, fields or functions.");

        // Objects referenced by number must exist in one of the exports.
        var objects = new HashSet<(NavObjectType, int)>(
            run.Target.Objects.Concat(run.Other.Objects).Concat(run.Base?.Objects ?? []).Select(o => (o.Type, o.Id)));
        var missing = new SortedSet<string>();
        foreach (Match m in ObjectReferenceRegex().Matches(text))
        {
            NavObjectType type = m.Groups["kind"].Value.Equals("Record", StringComparison.OrdinalIgnoreCase)
                ? NavObjectType.Table : NavObjectTypes.Parse(m.Groups["kind"].Value);
            int id = int.Parse(m.Groups["id"].Value);
            if (id != 0 && !objects.Contains((type, id)) && !(conflict.TargetText + conflict.OtherText + conflict.BaseText).Contains(m.Value, StringComparison.OrdinalIgnoreCase))
                missing.Add($"{type} {id}");
        }
        if (missing.Count > 0)
            error($"References objects that are in no export: {string.Join(", ", missing)}.");

        // Completeness: lines one side added should normally survive.
        if (conflict.BaseText is not null && conflict.TargetText is not null && conflict.OtherText is not null)
        {
            var proposed = Lines(text).ToHashSet(StringComparer.Ordinal);
            var baseLines = Lines(conflict.BaseText).ToHashSet(StringComparer.Ordinal);
            int lostTarget = Lines(conflict.TargetText).Count(l => !baseLines.Contains(l) && !proposed.Contains(l));
            int lostOther = Lines(conflict.OtherText).Count(l => !baseLines.Contains(l) && !proposed.Contains(l));
            if (lostTarget > 0)
                warn($"{lostTarget} line(s) the target added are not in the proposal.");
            if (lostOther > 0)
                warn($"{lostOther} line(s) the other side added are not in the proposal.");
        }
    }

    private static IEnumerable<string> Lines(string text)
        => text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    private static byte[] ObjectBytes(ExportSource source, NavObject o) => source.Parse(o).Bytes;

    [GeneratedRegex(@"(?<name>""[^""\r\n]+""|[A-Za-z_]\w*)@(?<id>\d+)\s*:(?!:)")]
    private static partial Regex DeclarationRegex();

    /// <summary>Names or @ids declared more than once in a procedure (parameters, return value, locals) or the global VAR.</summary>
    public static List<string> Duplicates(string code)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var dups = new List<string>();
        foreach (Match m in DeclarationRegex().Matches(code))
        {
            string name = m.Groups["name"].Value, id = m.Groups["id"].Value;
            if (!names.Add(name))
                dups.Add(name);
            else if (!ids.Add(id))
                dups.Add($"@{id} ({name})");
        }
        return dups;
    }

    private static bool Structural(CalNode n) => n.Kind is not (CalNodeKind.Trivia or CalNodeKind.Raw);

    private static bool IsCode(CalNode n)
        => n.Kind == CalNodeKind.Procedure
           || (n.Kind == CalNodeKind.Property && n.Children.Count == 0 && n.Name is { } name && name.StartsWith("On", StringComparison.Ordinal));

    /// <summary>Identifiers in C/AL text: plain words and "quoted names"; strings and comments optionally skipped.</summary>
    public static IEnumerable<string> Identifiers(string code, bool skipStrings)
    {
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
            if (skipStrings)
            {
                if (c == '{')
                {
                    braceDepth++;
                    continue;
                }
                if (c == '/' && i + 1 < code.Length && code[i + 1] == '/')
                {
                    int nl = code.IndexOf('\n', i);
                    i = nl < 0 ? code.Length : nl;
                    continue;
                }
                if (c == '\'')
                {
                    int close = code.IndexOf('\'', i + 1);
                    while (close >= 0 && close + 1 < code.Length && code[close + 1] == '\'')
                        close = code.IndexOf('\'', close + 2);
                    i = close < 0 ? code.Length : close;
                    continue;
                }
            }
            if (c == '"')
            {
                int close = code.IndexOf('"', i + 1);
                if (close < 0)
                    yield break;
                string quoted = code[(i + 1)..close];
                if (quoted.Length > 0)
                    yield return quoted;
                i = close;
                continue;
            }
            if (!(char.IsLetter(c) || c == '_') || (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] == '_')))
                continue;
            int end = i;
            while (end < code.Length && (char.IsLetterOrDigit(code[end]) || code[end] == '_'))
                end++;
            yield return code[i..end];
            i = end - 1;
        }
    }
}
