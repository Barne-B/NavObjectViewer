using System.Text;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

/// <summary>The result of merging three sources; objects can be re-merged after conflict decisions.</summary>
public sealed class MergeRun
{
    internal MergeRun(ExportSource? @base, ExportSource target, ExportSource other, MergeProject project)
    {
        Base = @base;
        Target = target;
        Other = other;
        Project = project;
    }

    public ExportSource? Base { get; }
    public ExportSource Target { get; }
    public ExportSource Other { get; }
    public MergeProject Project { get; }

    /// <summary>"A" or "B": which project side is the target (the result is built on it).</summary>
    public string TargetSide => Project.Direction == MergeDirection.AIntoB ? "B" : "A";
    public string OtherSide => Project.Direction == MergeDirection.AIntoB ? "A" : "B";

    public List<ObjectMerge> Objects { get; } = [];
    public List<string> Warnings { get; } = [];

    public SourceRole TargetRole => Project.Direction == MergeDirection.AIntoB ? SourceRole.B : SourceRole.A;
    public SourceRole OtherRole => Project.Direction == MergeDirection.AIntoB ? SourceRole.A : SourceRole.B;

    /// <summary>Everything that still has to be exported, over all objects.</summary>
    public IEnumerable<ExportNeed> Needs => Objects.SelectMany(o => o.Needs);

    public IEnumerable<MergeConflict> Conflicts => Objects.SelectMany(o => o.Conflicts);
    public int OpenConflicts => Conflicts.Count(c => !c.IsResolved);

    public Dictionary<MergeOutcome, int> Summary()
        => Enum.GetValues<MergeOutcome>().ToDictionary(o => o, o => Objects.Count(x => x.Outcome == o));

    /// <summary>Share of objects changed on both sides that merged without conflict.</summary>
    public double AutoMergeRate
    {
        get
        {
            int both = Objects.Count(o => o.Outcome is MergeOutcome.Merged or MergeOutcome.Conflict);
            return both == 0 ? 1 : (double)Objects.Count(o => o.Outcome == MergeOutcome.Merged) / both;
        }
    }

    public ObjectMerge? Find(NavObjectType type, int id) => Objects.FirstOrDefault(o => o.Type == type && o.Id == id);
}

/// <summary>
/// Merges base / A / B object by object. The project direction decides the target (the
/// side the result is built on): A into B means B is the target and A's changes are
/// brought in. Objects only one side changed are copied byte for byte from that side.
/// </summary>
public static class ProjectMerger
{
    public static MergeRun Run(Workspace workspace, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        MergeProject project = workspace.Project ?? throw new InvalidOperationException("Open a merge project first.");
        workspace.TryGet(Workspace.AliasOf(SourceRole.Base), out ExportSource? @base);
        ExportSource a = workspace.Get(Workspace.AliasOf(SourceRole.A));
        ExportSource b = workspace.Get(Workspace.AliasOf(SourceRole.B));
        return Run(@base, a, b, project, progress, ct);
    }

    public static MergeRun Run(ExportSource? @base, ExportSource a, ExportSource b, MergeProject project,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        bool aIntoB = project.Direction == MergeDirection.AIntoB;
        var run = new MergeRun(@base, aIntoB ? b : a, aIntoB ? a : b, project);

        var keys = run.Target.Objects.Concat(run.Other.Objects).Concat(@base?.Objects ?? [])
            .Select(o => (o.Type, o.Id)).Distinct().OrderBy(k => k.Type).ThenBy(k => k.Id).ToList();

        Dictionary<string, MergeDecision> decisions = project.Decisions
            .GroupBy(d => d.ConflictHash).ToDictionary(g => g.Key, g => g.Last());

        for (int i = 0; i < keys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            (NavObjectType type, int id) = keys[i];
            var om = new ObjectMerge
            {
                Type = type,
                Id = id,
                Base = @base?.Find(type, id),
                Target = run.Target.Find(type, id),
                Other = run.Other.Find(type, id),
            };
            if (!MergeObject(run, om, hash => decisions.TryGetValue(hash, out MergeDecision? d) ? ToResolution(d) : null))
                continue; // not involved: only in partial exports nobody changed
            run.Objects.Add(om);
            if (i % 50 == 0)
                progress?.Report((double)i / keys.Count);
        }

        ApplyObjectRenumbers(run);
        foreach (ObjectMerge om in run.Objects)
            AttachProposals(run, om);
        AddWarnings(run);
        progress?.Report(1);
        return run;
    }

    /// <summary>Merge one object again, applying the resolutions currently set on its conflicts.</summary>
    public static void Remerge(MergeRun run, ObjectMerge om)
    {
        Dictionary<string, ConflictResolution> current = om.Conflicts
            .Where(c => c.Resolution is not null)
            .ToDictionary(c => c.Hash, c => c.Resolution!);
        om.Conflicts.Clear();
        om.MergedParts.Clear();
        om.Notes.Clear();
        om.Needs.Clear();
        MergeObject(run, om, h => current.GetValueOrDefault(h));
        ApplyObjectRenumbers(run);
        AttachProposals(run, om);
    }

    /// <summary>Attach stored proposals of the project to the open conflicts of <paramref name="om"/> (checked again).</summary>
    private static void AttachProposals(MergeRun run, ObjectMerge om)
    {
        if (run.Project.Proposals.Count == 0 || om.Conflicts.Count == 0)
            return;
        foreach (MergeConflict c in om.Conflicts.Where(c => !c.IsResolved))
        {
            ProposalRecord? r = run.Project.Proposals.LastOrDefault(p => p.ConflictHash == c.Hash);
            if (r is null || !Enum.TryParse(r.Resolution, out Resolution kind))
                continue;
            var resolution = new ConflictResolution(kind, r.Text.Length > 0 ? r.Text : null);
            c.Proposal = new ConflictProposal(c.Hash, resolution, r.Explanation, r.Confidence, r.By, r.At)
            {
                Check = ProposalCheck.Run(run, om, c, resolution),
            };
        }
    }

    /// <summary>
    /// Check a proposal, attach it to the conflict and store it in the project (replacing an
    /// earlier proposal for the same conflict). Save the project afterwards to keep it.
    /// </summary>
    public static ConflictProposal Propose(MergeRun run, ObjectMerge om, MergeConflict conflict, ConflictProposal proposal)
    {
        ProposalCheckResult check = ProposalCheck.Run(run, om, conflict, proposal.Resolution);
        ConflictProposal checkedProposal = proposal with { Check = check };
        conflict.Proposal = checkedProposal;
        run.Project.Proposals.RemoveAll(p => p.ConflictHash == conflict.Hash);
        if (check.IsValid)
            run.Project.Proposals.Add(new ProposalRecord
            {
                Object = conflict.ObjectKey,
                NodePath = conflict.Path,
                ConflictHash = conflict.Hash,
                Resolution = proposal.Resolution.Kind.ToString(),
                Text = proposal.Resolution.Text ?? string.Empty,
                Explanation = proposal.Explanation,
                Confidence = proposal.Confidence,
                By = proposal.By,
                At = proposal.At,
            });
        return checkedProposal;
    }

    /// <summary>Drop the proposal of a conflict (rejected, or accepted and turned into a decision).</summary>
    public static void DropProposal(MergeRun run, MergeConflict conflict)
    {
        conflict.Proposal = null;
        run.Project.Proposals.RemoveAll(p => p.ConflictHash == conflict.Hash);
    }

    /// <summary>
    /// Merge <paramref name="om"/> into a copy as if <paramref name="proposal"/> had been chosen for
    /// one conflict; the run and the object stay untouched.
    /// </summary>
    public static ObjectMerge Preview(MergeRun run, ObjectMerge om, string conflictHash, ConflictResolution proposal)
    {
        Dictionary<string, ConflictResolution> resolutions = om.Conflicts
            .Where(c => c.Resolution is not null)
            .ToDictionary(c => c.Hash, c => c.Resolution!);
        resolutions[conflictHash] = proposal;
        var copy = new ObjectMerge { Type = om.Type, Id = om.Id, Base = om.Base, Target = om.Target, Other = om.Other };
        MergeObject(run, copy, h => resolutions.GetValueOrDefault(h));
        return copy;
    }

    /// <summary>
    /// For object ID collisions resolved with "renumber other": add the other side's object
    /// under its new id and point references in objects taken from the other side to it.
    /// </summary>
    private static void ApplyObjectRenumbers(MergeRun run)
    {
        run.Objects.RemoveAll(o => o.RenumberedFrom is not null);
        foreach (ObjectMerge om in run.Objects.ToList())
        {
            MergeConflict? c = om.Conflicts.FirstOrDefault(x => x.Kind == ConflictKind.ObjectIdCollision
                                                                && x.Resolution?.Kind == Resolution.RenumberOther);
            if (c is null || om.Other is null || !int.TryParse(c.Resolution!.Text, out int newId))
                continue;

            byte[] moved = Renumber.RenumberObjectHeader(Raw(run.Other, om.Other), newId);
            var added = new ObjectMerge
            {
                Type = om.Type,
                Id = newId,
                Other = om.Other,
                RenumberedFrom = om.Key,
            };
            Set(added, MergeOutcome.Inserted, moved);
            added.Notes.Add($"Renumbered from {om.Key} ({run.OtherSide}) because of an ID collision.");

            int total = 0;
            foreach (ObjectMerge x in run.Objects.Where(x => x.Result is not null && x.Outcome is MergeOutcome.Inserted or MergeOutcome.FromOther))
            {
                (byte[] bytes, int changes) = Renumber.RewriteReferences(x.Result!, om.Type, om.Id, newId);
                if (changes == 0)
                    continue;
                x.Result = bytes;
                x.Notes.Add($"{changes} reference(s) to {om.Key} changed to {om.Type} {newId} — check them.");
                total += changes;
            }
            added.Notes.Add($"{total} reference(s) in objects from {run.OtherSide} were updated.");
            FinishVersionList(run, added);

            int index = run.Objects.FindIndex(o => (o.Type, o.Id).CompareTo((added.Type, added.Id)) > 0);
            run.Objects.Insert(index < 0 ? run.Objects.Count : index, added);
        }
    }

    /// <summary>Suggest a free number for a renumber resolution of <paramref name="conflict"/>.</summary>
    public static int? SuggestNumber(MergeRun run, ObjectMerge om, MergeConflict conflict)
    {
        bool aIntoB = run.Project.Direction == MergeDirection.AIntoB;
        List<(int, int)> ranges = Ranges(aIntoB ? run.Project.Rules.IdRangesA : run.Project.Rules.IdRangesB);

        if (conflict.Kind == ConflictKind.ObjectIdCollision)
        {
            var used = run.Target.Objects.Concat(run.Other.Objects).Concat(run.Base?.Objects ?? [])
                .Where(o => o.Type == om.Type).Select(o => o.Id)
                .Concat(run.Objects.Where(o => o.Type == om.Type).Select(o => o.Id)).ToHashSet();
            return Renumber.FreeNumber(om.Id + 1, used, ranges);
        }

        if (conflict.Kind != ConflictKind.BothInserted || om.Result is null)
            return null;

        // Element collision: free number among the siblings in the merged object.
        CalObject merged = CalParser.Parse(om.Result);
        string[] path = conflict.Path.Split('/');
        CalNode? parent = merged.Root;
        foreach (string key in path[..^1])
            parent = parent?.Child(key);
        if (parent is null || !int.TryParse(path[^1], out int current))
            return null;
        var usedNumbers = parent.Children.Where(c => c.Number is not null).Select(c => c.Number!.Value).ToHashSet();
        return Renumber.FreeNumber(current + 1, usedNumbers, ranges);
    }

    /// <summary>Store all resolved conflicts as project decisions (call before saving the project).</summary>
    public static void SaveDecisions(MergeRun run, string by)
    {
        var known = run.Project.Decisions.ToDictionary(d => d.ConflictHash);
        foreach (MergeConflict c in run.Conflicts.Where(c => c.IsResolved))
        {
            known[c.Hash] = new MergeDecision
            {
                Object = c.ObjectKey,
                NodePath = c.Path,
                ConflictHash = c.Hash,
                Resolution = c.Resolution!.Kind.ToString(),
                ResolvedText = c.Resolution.Kind == Resolution.Manual ? c.Resolution.Text ?? string.Empty : string.Empty,
                By = by,
                At = DateTime.Now,
            };
        }
        run.Project.Decisions = known.Values.OrderBy(d => d.Object).ThenBy(d => d.NodePath).ToList();
    }

    private static ConflictResolution? ToResolution(MergeDecision d)
        => Enum.TryParse(d.Resolution, out Resolution kind) && kind != Resolution.Unresolved
            ? new ConflictResolution(kind, kind == Resolution.Manual ? d.ResolvedText : null)
            : null;

    /// <returns>False when the object is not involved (only in partial exports, changed by nobody).</returns>
    private static bool MergeObject(MergeRun run, ObjectMerge om, Func<string, ConflictResolution?> resolve)
    {
        NavObject? b = om.Base, t = om.Target, o = om.Other;
        bool baseComplete = run.Base?.Complete ?? false;
        bool targetComplete = run.Target.Complete;
        bool otherComplete = run.Other.Complete;
        string targetName = run.TargetSide, otherName = run.OtherSide;

        // In a partial export a missing object was simply not exported: for the side that did
        // not deliver it, it counts as unchanged (equal to the base).
        if (o is null && b is not null && t is not null && !otherComplete)
            o = b;

        if (t is null && o is null)
        {
            if (!targetComplete && !otherComplete)
                return false;
            if (targetComplete)
                Set(om, MergeOutcome.Deleted, null);
            else
                Need(om, run.TargetRole, $"deleted in {otherName}; the export of {targetName} does not show whether {targetName} changed it");
            return true;
        }

        if (b is null)
        {
            if (o is null)
                Set(om, MergeOutcome.FromTarget, Raw(run.Target, t!));
            else if (t is null)
            {
                // A modified standard object from the other side is not new: the merge needs
                // the base and the target's version of it.
                bool standard = StandardToken(o.VersionList) is not null;
                if (standard && (!baseComplete || !targetComplete))
                {
                    if (!baseComplete)
                        Need(om, SourceRole.Base, $"standard object changed by {otherName}, missing in the base export");
                    if (!targetComplete)
                        Need(om, run.TargetRole, $"standard object changed by {otherName}, missing in the export of {targetName}");
                }
                else
                    Set(om, MergeOutcome.Inserted, Raw(run.Other, o));
            }
            else if (Equal(t, o))
                Set(om, MergeOutcome.Identical, Raw(run.Target, t));
            else if (!baseComplete && StandardToken(t.VersionList) is not null && StandardToken(o.VersionList) is not null)
                Need(om, SourceRole.Base, "both sides changed this standard object; the base export does not contain it");
            else
                ObjectConflict(run, om, ConflictKind.ObjectIdCollision, resolve, defaultResult: Raw(run.Target, t));
        }
        else if (t is null)
        {
            if (!targetComplete)
            {
                if (Equal(b, o!))
                    return false; // nobody changed it
                Need(om, run.TargetRole, $"changed by {otherName}, not in the export of {targetName}");
            }
            else if (Equal(b, o!))
                Set(om, MergeOutcome.Deleted, null);
            else
                ObjectConflict(run, om, ConflictKind.ModifyDelete, resolve, defaultResult: null);
        }
        else if (o is null)
        {
            if (Equal(b, t))
                Set(om, MergeOutcome.Deleted, null);
            else
                ObjectConflict(run, om, ConflictKind.ModifyDelete, resolve, defaultResult: Raw(run.Target, t));
        }
        else if (Equal(t, o))
            Set(om, MergeOutcome.Identical, Raw(run.Target, t));
        else if (Equal(b, t))
            Set(om, MergeOutcome.FromOther, Raw(run.Other, o));
        else if (Equal(b, o))
            Set(om, MergeOutcome.FromTarget, Raw(run.Target, t));
        else
        {
            CalObject bc = run.Base!.Parse(b);
            CalObject tc = run.Target.Parse(t);
            CalObject oc = run.Other.Parse(o);
            try
            {
                ObjectMergeResult r = ObjectMerger.Merge(bc, tc, oc, om.Key, resolve);
                om.Conflicts.AddRange(r.Conflicts);
                om.MergedParts.AddRange(r.MergedParts);
                if (r.Conflicts.Count == 0 && r.MergedParts.Count == 0)
                {
                    om.Notes.Add($"{run.OtherSide}'s changes are already contained in {run.TargetSide}.");
                    Set(om, MergeOutcome.FromTarget, r.Bytes);
                }
                else
                    Set(om, r.Conflicts.Any(c => !c.IsResolved) ? MergeOutcome.Conflict : MergeOutcome.Merged, r.Bytes);
            }
            catch (System.Text.EncoderFallbackException ex)
            {
                om.Notes.Add($"Manual text contains a character CP850 cannot store: {ex.Message}");
                Set(om, MergeOutcome.Conflict, Raw(run.Target, t));
            }
        }

        FinishVersionList(run, om);
        return true;
    }

    private static void Need(ObjectMerge om, SourceRole role, string reason)
    {
        om.Needs.Add(new ExportNeed(role, om.Type, om.Id, om.Name, reason));
        Set(om, MergeOutcome.NeedsExport, null);
    }

    private static void ObjectConflict(MergeRun run, ObjectMerge om, ConflictKind kind, Func<string, ConflictResolution?> resolve, byte[]? defaultResult)
    {
        string? Text(ExportSource? s, NavObject? n) => s is null || n is null ? null : ObjectReader.ReadText(n);
        var conflict = new MergeConflict
        {
            ObjectKey = om.Key,
            Path = string.Empty,
            Kind = kind,
            BaseText = Text(run.Base, om.Base),
            TargetText = Text(run.Target, om.Target),
            OtherText = Text(run.Other, om.Other),
        };
        conflict.Resolution = resolve(conflict.Hash);
        om.Conflicts.Add(conflict);

        byte[]? result = conflict.Resolution?.Kind switch
        {
            Resolution.TakeTarget => om.Target is null ? null : Raw(run.Target, om.Target),
            Resolution.TakeOther => om.Other is null ? null : Raw(run.Other, om.Other),
            Resolution.Delete => null,
            Resolution.Manual => Encodings.NavStrict.GetBytes(conflict.Resolution.Text ?? string.Empty),
            Resolution.RenumberOther => om.Target is null ? null : Raw(run.Target, om.Target),
            _ => defaultResult,
        };
        Set(om, conflict.IsResolved ? (result is null ? MergeOutcome.Deleted : MergeOutcome.Merged) : MergeOutcome.Conflict, result);
    }

    /// <summary>Merge the three Version Lists into the result and add the project's version tag where the other side's changes went in.</summary>
    private static void FinishVersionList(MergeRun run, ObjectMerge om)
    {
        if (om.Result is null)
            return;

        string current = ReadVersionList(om.Result) ?? string.Empty;
        string wanted = current;
        if (om.Target is not null && om.Other is not null)
            wanted = VersionListMerger.Merge(om.Base?.VersionList, om.Target.VersionList, om.Other.VersionList);

        bool otherWentIn = om.Outcome is MergeOutcome.FromOther or MergeOutcome.Merged or MergeOutcome.Inserted
                           || (om.Outcome == MergeOutcome.Conflict && om.MergedParts.Count > 0);
        if (otherWentIn && run.Project.Rules.VersionTag.Length > 0)
            wanted = VersionListMerger.ApplyTag(wanted, run.Project.Rules.VersionTag);

        if (wanted == current)
            return;
        byte[]? rewritten = RewriteVersionList(om.Result, wanted);
        if (rewritten is null)
            return;
        om.Result = rewritten;
        om.Notes.Add($"Version List: {current} → {wanted}");
    }

    public static string? ReadVersionList(byte[] objectBytes)
    {
        CalObject obj = CalParser.Parse(objectBytes);
        CalNode? node = obj.Find("OBJECT-PROPERTIES", "Version List");
        if (node is null)
            return null;
        string text = obj.GetText(node).Trim();
        int eq = text.IndexOf('=');
        return text[(eq + 1)..].TrimEnd(';').Trim();
    }

    /// <summary>Replace (or add) the Version List property; null when the object has no OBJECT-PROPERTIES.</summary>
    public static byte[]? RewriteVersionList(byte[] objectBytes, string versionList)
    {
        CalObject obj = CalParser.Parse(objectBytes);
        CalNode? props = obj.Section("OBJECT-PROPERTIES");
        if (props is null)
            return null;

        string eol = obj.Lines.Count > 0 && objectBytes.Length > obj.Lines[0].ContentEnd
                     && objectBytes[obj.Lines[0].ContentEnd] == (byte)'\r' ? "\r\n" : "\n";
        byte[] line = Encodings.NavStrict.GetBytes($"    Version List={versionList};{eol}");

        CalNode? node = props.Child("Version List");
        int start, end;
        if (node is not null)
        {
            start = node.Start;
            end = node.End;
        }
        else
        {
            CalNode close = props.Children[^1]; // "  }"
            start = end = close.Start;
        }

        var result = new byte[objectBytes.Length - (end - start) + line.Length];
        objectBytes.AsSpan(0, start).CopyTo(result);
        line.CopyTo(result.AsSpan(start));
        objectBytes.AsSpan(end).CopyTo(result.AsSpan(start + line.Length));
        return result;
    }

    private static void AddWarnings(MergeRun run)
    {
        if (run.Base is null)
            run.Warnings.Add("No base source: without the common ancestor every object both sides contain differently is a conflict. Add the standard objects both sides started from as 'Base'.");

        // A and B on different CUs: their standard-version tokens disagree for many objects.
        var mismatches = new List<string>();
        foreach (ObjectMerge om in run.Objects.Where(o => o.Target is not null && o.Other is not null))
        {
            string? ts = StandardToken(om.Target!.VersionList);
            string? os = StandardToken(om.Other!.VersionList);
            if (ts is not null && os is not null && !string.Equals(ts, os, StringComparison.OrdinalIgnoreCase))
                mismatches.Add($"{om.Key} {om.Name}: {ts} ({run.TargetSide}) vs {os} ({run.OtherSide})");
        }
        if (mismatches.Count > 0)
        {
            run.Warnings.Add($"{mismatches.Count} object(s) carry different standard versions in A and B — the sides may be on different CUs. " +
                             $"The base must match the version both sides started from; consider a two-step merge. Examples: {string.Join("; ", mismatches.Take(5))}");
        }

        // New objects from the other side inside the target's ID ranges.
        bool aIntoB = run.Project.Direction == MergeDirection.AIntoB;
        List<(int From, int To)> targetRanges = Ranges(aIntoB ? run.Project.Rules.IdRangesB : run.Project.Rules.IdRangesA);
        if (targetRanges.Count > 0)
        {
            var hits = run.Objects.Where(o => o.Outcome == MergeOutcome.Inserted && targetRanges.Any(r => o.Id >= r.From && o.Id <= r.To))
                .Select(o => $"{o.Key} {o.Name}").ToList();
            if (hits.Count > 0)
                run.Warnings.Add($"{hits.Count} new object(s) from {run.OtherSide} use IDs in {run.TargetSide}'s range: {string.Join("; ", hits.Take(10))}");
        }

        int collisions = run.Conflicts.Count(c => c.Kind is ConflictKind.ObjectIdCollision or ConflictKind.BothInserted);
        if (collisions > 0)
            run.Warnings.Add($"{collisions} ID collision(s): both sides added the same object, field, control or action number with different content.");
    }

    /// <summary>The standard NAV/BC token of a Version List, e.g. "NAVW19.00.00.45480" or "NAVDE9.00".</summary>
    public static string? StandardToken(string versionList)
        => versionList.Split(',', StringSplitOptions.TrimEntries)
            .FirstOrDefault(t => t.StartsWith("NAVW1", StringComparison.OrdinalIgnoreCase)
                                 || (t.StartsWith("NAV", StringComparison.OrdinalIgnoreCase) && t.Length > 5 && char.IsLetter(t[3]) && char.IsLetter(t[4])));

    public static List<(int From, int To)> Ranges(IEnumerable<string> specs)
    {
        var list = new List<(int, int)>();
        foreach (string spec in specs)
        {
            string[] parts = spec.Split("..", StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int f) && int.TryParse(parts[1], out int t))
                list.Add((Math.Min(f, t), Math.Max(f, t)));
            else if (parts.Length == 1 && int.TryParse(parts[0], out int single))
                list.Add((single, single));
        }
        return list;
    }

    private static bool Equal(NavObject x, NavObject y) => x.CompareHash.Length > 0 && x.CompareHash == y.CompareHash;

    private static byte[] Raw(ExportSource source, NavObject o) => ObjectReader.ReadExportBytes(o);

    private static void Set(ObjectMerge om, MergeOutcome outcome, byte[]? result)
    {
        om.Outcome = outcome;
        om.Result = result;
    }
}
