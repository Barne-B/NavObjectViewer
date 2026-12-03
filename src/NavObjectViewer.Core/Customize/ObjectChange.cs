using System.Text.Json.Serialization;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Customize;

public enum ChangeStatus
{
    /// <summary>Has edits nobody reviewed yet.</summary>
    Pending,

    /// <summary>Reviewed: the text is what gets exported and compiled.</summary>
    Accepted,
}

/// <summary>One edit of a change, e.g. "Added field 50000 Customer Group" by the AI.</summary>
public sealed class ChangeEdit
{
    public string Description { get; set; } = string.Empty;
    public string By { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>
/// The new text of one object of the database: a changed existing object or a new one. Edits (by
/// the AI, an MCP client or the user) make it Pending; a person accepts it after looking at the diff.
/// </summary>
public sealed class ObjectChange
{
    public NavObjectType Type { get; set; }
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>True for an object that is not in the database export.</summary>
    public bool IsNew { get; set; }

    /// <summary>Content hash of the database object when the change was started ("" for new objects).</summary>
    public string BaseHash { get; set; } = string.Empty;

    /// <summary>The complete object text (CRLF line breaks).</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The text as last accepted; null when never accepted.</summary>
    public string? AcceptedText { get; set; }

    public ChangeStatus Status { get; set; }
    public List<ChangeEdit> Edits { get; set; } = [];

    /// <summary>Result of the last <see cref="ChangeCheck"/>.</summary>
    [JsonIgnore]
    public ProposalCheckResult? Check { get; set; }

    [JsonIgnore]
    public string Key => $"{Type} {Id}";

    [JsonIgnore]
    public bool CanAccept => Status == ChangeStatus.Pending && Check is { IsValid: true };

    public override string ToString() => $"{Key} {Name} ({Status})";
}
