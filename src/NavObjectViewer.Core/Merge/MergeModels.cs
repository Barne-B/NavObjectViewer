using System.IO.Hashing;
using System.Text;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Merge;

/// <summary>What happened to one object, in the terms of Merge-NAVApplicationObject.</summary>
public enum MergeOutcome
{
    /// <summary>Same content on both modified sides.</summary>
    Identical,

    /// <summary>Only the target side changed it (or nobody did): target taken as is.</summary>
    FromTarget,

    /// <summary>Only the other side changed it: other side taken.</summary>
    FromOther,

    /// <summary>Both sides changed it; all changes merged automatically.</summary>
    Merged,

    /// <summary>New object coming from the other side.</summary>
    Inserted,

    /// <summary>Deleted by one side, untouched by the other: not part of the result.</summary>
    Deleted,

    /// <summary>At least one conflict needs a decision.</summary>
    Conflict,

    /// <summary>Cannot be merged safely until a missing object is exported (see <see cref="ObjectMerge.Needs"/>).</summary>
    NeedsExport,
}

/// <summary>An object that has to be exported from one source before the merge can decide.</summary>
public sealed record ExportNeed(Projects.SourceRole Role, NavObjectType Type, int Id, string Name, string Reason);

public enum ConflictKind
{
    /// <summary>Both sides changed the same lines (or property) differently.</summary>
    BothChanged,

    /// <summary>One side changed what the other deleted.</summary>
    ModifyDelete,

    /// <summary>Both sides added the same key (field / control / action number, procedure) with different content.</summary>
    BothInserted,

    /// <summary>Both sides added an object with the same type and id but different content.</summary>
    ObjectIdCollision,
}

public enum Resolution
{
    Unresolved,
    TakeTarget,
    TakeOther,

    /// <summary>Target's lines, then other's (code hunks).</summary>
    TargetThenOther,

    /// <summary>Other's lines, then target's (code hunks).</summary>
    OtherThenTarget,

    /// <summary>Remove the part.</summary>
    Delete,

    Manual,

    /// <summary>ID collision: keep the target's item and add the other's under the number in <see cref="ConflictResolution.Text"/>.</summary>
    RenumberOther,
}

/// <summary>A decision for a conflict; matched again by <see cref="MergeConflict.Hash"/> on reruns.</summary>
public sealed record ConflictResolution(Resolution Kind, string? Text = null);

public sealed class MergeConflict
{
    public required string ObjectKey { get; init; }

    /// <summary>Node path within the object ("" for an object-level conflict).</summary>
    public required string Path { get; init; }

    public required ConflictKind Kind { get; init; }
    public string? BaseText { get; init; }
    public string? TargetText { get; init; }
    public string? OtherText { get; init; }

    /// <summary>For code conflicts: merged text with conflicting hunks as target+other / other+target.</summary>
    public string? TargetThenOtherText { get; init; }
    public string? OtherThenTargetText { get; init; }

    /// <summary>Number of conflicting hunks inside a code body (1 for non-text conflicts).</summary>
    public int HunkCount { get; init; } = 1;

    public ConflictResolution? Resolution { get; set; }

    /// <summary>An AI proposal for this conflict, not applied until a person accepts it.</summary>
    public ConflictProposal? Proposal { get; set; }
    public bool IsResolved => Resolution is { Kind: not Merge.Resolution.Unresolved };

    /// <summary>Stable identity: object, path and the three texts.</summary>
    public string Hash => ComputeHash(ObjectKey, Path, BaseText, TargetText, OtherText);

    public static string ComputeHash(string obj, string path, string? b, string? t, string? o)
    {
        var h = new XxHash64();
        foreach (string? s in new[] { obj, path, b, t, o })
        {
            h.Append(Encoding.UTF8.GetBytes(s ?? "\u0000"));
            h.Append([0xFF]);
        }
        return Convert.ToHexString(h.GetCurrentHash());
    }

    public override string ToString() => $"{Kind} {ObjectKey} {Path}";
}

/// <summary>Merge state of one object across base, target and other.</summary>
public sealed class ObjectMerge
{
    public required NavObjectType Type { get; init; }
    public required int Id { get; init; }
    public NavObject? Base { get; init; }
    public NavObject? Target { get; init; }
    public NavObject? Other { get; init; }

    public MergeOutcome Outcome { get; internal set; }
    public List<MergeConflict> Conflicts { get; } = [];

    /// <summary>Paths merged automatically although both sides changed the object.</summary>
    public List<string> MergedParts { get; } = [];

    /// <summary>Notes such as renumbering or Version List changes.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Exports the merge needs to decide this object (partial exports).</summary>
    public List<ExportNeed> Needs { get; } = [];

    /// <summary>Set when this object was created by renumbering another object ("Table 50010").</summary>
    public string? RenumberedFrom { get; init; }

    /// <summary>Resulting object bytes; null when the object is not part of the result (deleted).</summary>
    public byte[]? Result { get; internal set; }

    public string Key => $"{Type} {Id}";
    public string Name => Target?.Name ?? Other?.Name ?? Base?.Name ?? string.Empty;
    public bool HasOpenConflicts => Conflicts.Any(c => !c.IsResolved);

    public override string ToString() => $"{Key} {Name}: {Outcome}";
}
