using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

/// <summary>Output of a node-level merge of one object.</summary>
public sealed record ObjectMergeResult(byte[] Bytes, List<MergeConflict> Conflicts, List<string> MergedParts);

/// <summary>
/// Three-way merge of one object, node by node. The result follows the target's layout;
/// parts nobody touched, or only one side touched, are copied as raw bytes from that side.
/// Parts the other side added are placed after their nearest preceding sibling that also
/// exists in the target. Code bodies changed on both sides are merged line by line
/// (<see cref="TextMerge3"/>). Every conflict keeps the target's version until resolved.
/// </summary>
public sealed class ObjectMerger
{
    private static readonly HashSet<string> TargetWinsProperties = new(StringComparer.Ordinal)
    {
        // Timestamps and the Version List are settled by the project merger afterwards.
        "Date", "Time", "Modified", "Version List",
    };

    private readonly CalObject? _base;
    private readonly CalObject _target;
    private readonly CalObject _other;
    private readonly string _objectKey;
    private readonly Func<string, ConflictResolution?> _resolve;
    private readonly MemoryStream _out = new();
    private readonly List<MergeConflict> _conflicts = [];
    private readonly List<string> _merged = [];

    private ObjectMerger(CalObject? @base, CalObject target, CalObject other, string objectKey, Func<string, ConflictResolution?> resolve)
    {
        _base = @base;
        _target = target;
        _other = other;
        _objectKey = objectKey;
        _resolve = resolve;
    }

    public static ObjectMergeResult Merge(CalObject? @base, CalObject target, CalObject other, string objectKey,
        Func<string, ConflictResolution?>? resolve = null)
    {
        var m = new ObjectMerger(@base, target, other, objectKey, resolve ?? (_ => null));
        m.MergeComposite(@base?.Root, target.Root, other.Root);
        return new ObjectMergeResult(m._out.ToArray(), m._conflicts, m._merged);
    }

    // ---- composite nodes ------------------------------------------------------

    private void MergeComposite(CalNode? bn, CalNode tn, CalNode on)
    {
        List<CalNode> tKids = Meaningful(tn);
        List<CalNode> oKids = Meaningful(on);
        Dictionary<string, CalNode> bByKey = bn is null ? [] : Meaningful(bn).ToDictionary(c => c.Key, StringComparer.Ordinal);
        Dictionary<string, CalNode> oByKey = oKids.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var tKeys = tKids.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);

        // Nodes only the other side has: insertions, or changes to something the target deleted.
        var head = new List<Action>();
        var afterAnchor = new Dictionary<string, List<Action>>(StringComparer.Ordinal);
        string? anchor = null;
        foreach (CalNode oc in oKids)
        {
            if (tKeys.Contains(oc.Key))
            {
                anchor = oc.Key;
                continue;
            }

            Action? emit = OtherOnly(bByKey.GetValueOrDefault(oc.Key), oc);
            if (emit is null)
                continue;
            if (anchor is null)
                head.Add(emit);
            else
            {
                if (!afterAnchor.TryGetValue(anchor, out var list))
                    afterAnchor[anchor] = list = [];
                list.Add(emit);
            }
        }

        // Only the other side reordered (e.g. moved controls or actions): follow its order.
        List<CalNode> bKids = bn is null ? [] : Meaningful(bn);
        var common = bKids.Select(c => c.Key).Where(k => tKeys.Contains(k) && oByKey.ContainsKey(k)).ToHashSet(StringComparer.Ordinal);
        List<string> relB = bKids.Select(c => c.Key).Where(common.Contains).ToList();
        List<string> relT = tKids.Select(c => c.Key).Where(common.Contains).ToList();
        List<string> relO = oKids.Select(c => c.Key).Where(common.Contains).ToList();
        bool targetReordered = !relT.SequenceEqual(relB);
        bool otherReordered = !relO.SequenceEqual(relB);
        if (targetReordered && otherReordered && !relT.SequenceEqual(relO))
            _merged.Add($"{tn.Path} (order changed on both sides — target order kept)");
        else if (otherReordered && !targetReordered && !HasInteriorTrivia(tn))
        {
            _merged.Add($"{tn.Path} (order)");
            MergeInOtherOrder(bByKey, tn, tKids, oKids, oByKey, tKeys);
            return;
        }

        int insertAt = tn.Children.ToList().FindIndex(c => c.Kind != CalNodeKind.Trivia);
        if (insertAt < 0)
            insertAt = tn.Children.Count > 0 && tn.Children[^1].Kind == CalNodeKind.Trivia ? tn.Children.Count - 1 : tn.Children.Count;

        for (int i = 0; i < tn.Children.Count; i++)
        {
            if (i == insertAt)
                head.ForEach(a => a());

            CalNode tc = tn.Children[i];
            if (tc.Kind == CalNodeKind.Trivia)
            {
                EmitTrivia(bn, tn, on, tc);
                continue;
            }

            MergeChild(bByKey.GetValueOrDefault(tc.Key), tc, oByKey.GetValueOrDefault(tc.Key));
            if (afterAnchor.TryGetValue(tc.Key, out var inserts))
                inserts.ForEach(a => a());
        }

        if (insertAt >= tn.Children.Count)
            head.ForEach(a => a());
    }

    /// <summary>
    /// Emit the children in the other side's order; children only the target has stay behind
    /// their target predecessor. The target's leading and trailing trivia frame the result.
    /// </summary>
    private void MergeInOtherOrder(Dictionary<string, CalNode> bByKey, CalNode tn, List<CalNode> tKids, List<CalNode> oKids,
        Dictionary<string, CalNode> oByKey, HashSet<string> tKeys)
    {
        var tByKey = tKids.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var targetHead = new List<CalNode>();
        var targetAfter = new Dictionary<string, List<CalNode>>(StringComparer.Ordinal);
        string? anchor = null;
        foreach (CalNode tc in tKids)
        {
            if (oByKey.ContainsKey(tc.Key))
            {
                anchor = tc.Key;
                continue;
            }
            if (anchor is null)
                targetHead.Add(tc);
            else
            {
                if (!targetAfter.TryGetValue(anchor, out var list))
                    targetAfter[anchor] = list = [];
                list.Add(tc);
            }
        }

        int first = tn.Children.ToList().FindIndex(c => c.Kind != CalNodeKind.Trivia);
        int last = tn.Children.ToList().FindLastIndex(c => c.Kind != CalNodeKind.Trivia);
        for (int i = 0; i < first; i++)
            Emit(_target, tn.Children[i]);

        foreach (CalNode tc in targetHead)
            MergeChild(bByKey.GetValueOrDefault(tc.Key), tc, null);
        foreach (CalNode oc in oKids)
        {
            if (tKeys.Contains(oc.Key))
                MergeChild(bByKey.GetValueOrDefault(oc.Key), tByKey[oc.Key], oc);
            else
                OtherOnly(bByKey.GetValueOrDefault(oc.Key), oc)?.Invoke();
            if (targetAfter.TryGetValue(oc.Key, out var after))
                foreach (CalNode tc in after)
                    MergeChild(bByKey.GetValueOrDefault(tc.Key), tc, null);
        }

        for (int i = last + 1; i < tn.Children.Count; i++)
            Emit(_target, tn.Children[i]);
    }

    private static bool HasInteriorTrivia(CalNode n)
    {
        int first = n.Children.ToList().FindIndex(c => c.Kind != CalNodeKind.Trivia);
        int last = n.Children.ToList().FindLastIndex(c => c.Kind != CalNodeKind.Trivia);
        for (int i = first + 1; i < last; i++)
            if (n.Children[i].Kind == CalNodeKind.Trivia)
                return true;
        return false;
    }

    /// <summary>The OBJECT header line follows a rename made by only the other side; other trivia comes from the target.</summary>
    private void EmitTrivia(CalNode? bn, CalNode tn, CalNode on, CalNode tc)
    {
        if (tn.Kind == CalNodeKind.Object && tc.Key == "header")
        {
            CalNode? oh = on.Children.FirstOrDefault(c => c.Key == "header");
            CalNode? bh = bn?.Children.FirstOrDefault(c => c.Key == "header");
            if (oh is not null && bh is not null && Same(_base!, bh, _target, tc) && !Same(_base!, bh, _other, oh))
            {
                Emit(_other, oh);
                _merged.Add("object name");
                return;
            }
        }
        Emit(_target, tc);
    }

    private Action? OtherOnly(CalNode? bc, CalNode oc)
    {
        if (bc is null)
            return () =>
            {
                Emit(_other, oc);
                _merged.Add($"{oc.Path} (added)");
            };

        if (Same(_base!, bc, _other, oc))
            return null; // target deleted it, other left it alone

        return () => Conflict(ConflictKind.ModifyDelete, oc.Path, bc, null, oc, defaultEmit: () => { });
    }

    private void MergeChild(CalNode? bc, CalNode tc, CalNode? oc)
    {
        if (oc is null)
        {
            if (bc is null)
                Emit(_target, tc);                                   // added by target
            else if (Same(_base!, bc, _target, tc))
                _merged.Add($"{tc.Path} (deleted)");                 // deleted by other
            else
                Conflict(ConflictKind.ModifyDelete, tc.Path, bc, tc, null, () => Emit(_target, tc));
            return;
        }

        if (Same(_target, tc, _other, oc) || (bc is not null && Same(_base!, bc, _other, oc)))
        {
            Emit(_target, tc);
            return;
        }

        if (bc is not null && Same(_base!, bc, _target, tc))
        {
            Emit(_other, oc);
            _merged.Add(tc.Path);
            return;
        }

        // Both sides changed it (or both added it with different content).
        if (tc.Kind == CalNodeKind.Property && tc.Parent?.Key == "OBJECT-PROPERTIES" && TargetWinsProperties.Contains(tc.Key))
        {
            Emit(_target, tc);
            return;
        }

        if (IsComposite(tc) && IsComposite(oc))
        {
            MergeComposite(bc, tc, oc);
            return;
        }

        string tText = _target.GetText(tc);
        string oText = _other.GetText(oc);
        if (bc is null)
        {
            Conflict(ConflictKind.BothInserted, tc.Path, null, tc, oc, () => Emit(_target, tc));
            return;
        }

        string bText = _base!.GetText(bc);
        (string merged, int conflicts, string tFirst, string oFirst) = TextMerge3.Merge(bText, tText, oText);
        if (conflicts == 0)
        {
            EmitText(merged);
            _merged.Add(tc.Path);
            return;
        }

        // The documentation trigger is a change log; both sides' entries are kept, target's first.
        if (tc.Kind == CalNodeKind.Documentation)
        {
            EmitText(tFirst);
            _merged.Add($"{tc.Path} (both sides' entries)");
            return;
        }

        Conflict(ConflictKind.BothChanged, tc.Path, bc, tc, oc, () => EmitText(merged), tFirst, oFirst, conflicts);
    }

    // ---- conflicts ------------------------------------------------------------

    private void Conflict(ConflictKind kind, string path, CalNode? bc, CalNode? tc, CalNode? oc, Action defaultEmit,
        string? targetFirst = null, string? otherFirst = null, int hunks = 1)
    {
        string? tText = tc is null ? null : _target.GetText(tc);
        string? oText = oc is null ? null : _other.GetText(oc);
        var conflict = new MergeConflict
        {
            ObjectKey = _objectKey,
            Path = path,
            Kind = kind,
            BaseText = bc is null ? null : _base!.GetText(bc),
            TargetText = tText,
            OtherText = oText,
            TargetThenOtherText = targetFirst ?? (tText ?? string.Empty) + (oText ?? string.Empty),
            OtherThenTargetText = otherFirst ?? (oText ?? string.Empty) + (tText ?? string.Empty),
            HunkCount = hunks,
        };
        conflict.Resolution = _resolve(conflict.Hash);
        _conflicts.Add(conflict);

        switch (conflict.Resolution?.Kind)
        {
            case Resolution.TakeTarget:
                if (tc is not null) Emit(_target, tc);
                break;
            case Resolution.TakeOther:
                if (oc is not null) Emit(_other, oc);
                break;
            case Resolution.TargetThenOther:
                EmitText(conflict.TargetThenOtherText);
                break;
            case Resolution.OtherThenTarget:
                EmitText(conflict.OtherThenTargetText);
                break;
            case Resolution.Delete:
                break;
            case Resolution.Manual:
                EmitText(conflict.Resolution.Text ?? string.Empty);
                break;
            case Resolution.RenumberOther when int.TryParse(conflict.Resolution.Text, out int number):
                if (tc is not null) Emit(_target, tc);
                if (oText is not null) EmitText(Renumber.RenumberElement(oText, number));
                break;
            default:
                defaultEmit();
                break;
        }
    }

    // ---- output ---------------------------------------------------------------

    private void Emit(CalObject source, CalNode node) => _out.Write(source.Bytes, node.Start, node.Length);

    private void EmitText(string text)
    {
        if (text.Length == 0)
            return;
        byte[] bytes = Encodings.NavStrict.GetBytes(text);
        _out.Write(bytes);
    }

    private static bool Same(CalObject a, CalNode an, CalObject b, CalNode bn)
    {
        if (an.Length == bn.Length && a.Bytes.AsSpan(an.Start, an.Length).SequenceEqual(b.Bytes.AsSpan(bn.Start, bn.Length)))
            return true;
        return SemanticDiff.Normalize(a.GetText(an)) == SemanticDiff.Normalize(b.GetText(bn));
    }

    private static bool IsComposite(CalNode n) => n.Children.Any(c => c.Kind != CalNodeKind.Trivia);

    private static List<CalNode> Meaningful(CalNode n) => n.Children.Where(c => c.Kind != CalNodeKind.Trivia).ToList();
}
