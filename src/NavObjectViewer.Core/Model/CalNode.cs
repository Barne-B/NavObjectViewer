namespace NavObjectViewer.Core.Model;

public enum CalNodeKind
{
    /// <summary>The whole object; children cover every byte.</summary>
    Object,

    /// <summary>Bytes with no semantic meaning on their own (header line, braces, blank lines).</summary>
    Trivia,

    /// <summary>A named block such as PROPERTIES, FIELDS, CODE, REQUESTPAGE.</summary>
    Section,

    /// <summary>One "Name=Value" property (including multi-line trigger code).</summary>
    Property,

    /// <summary>One "{ ... }" entry in an element section: a field, key, control, data item, menu node, ...</summary>
    Element,

    /// <summary>The global VAR block of the CODE section.</summary>
    Variables,

    /// <summary>A PROCEDURE or EVENT member of the CODE section, including attributes and body.</summary>
    Procedure,

    /// <summary>The final "BEGIN { ... } END." documentation trigger.</summary>
    Documentation,

    /// <summary>Content kept verbatim without inner structure (RDLDATA, WORDLAYOUT, unknown sections).</summary>
    Raw,

    /// <summary>Lines the parser could not place. Never expected in a well-formed export.</summary>
    Unparsed,
}

/// <summary>
/// A node of the lossless C/AL tree. Every node owns the byte range
/// [<see cref="Start"/>, <see cref="End"/>) of its object; a composite node's
/// children cover that range contiguously, so concatenating the leaves
/// reproduces the original bytes exactly.
/// </summary>
public sealed class CalNode
{
    private readonly List<CalNode> _children = [];

    internal CalNode(CalNodeKind kind, string key, int startLine, int endLine, int start, int end)
    {
        Kind = kind;
        Key = key;
        StartLine = startLine;
        EndLine = endLine;
        Start = start;
        End = end;
    }

    public CalNodeKind Kind { get; }

    /// <summary>
    /// Stable identity within the parent, used to match nodes across versions:
    /// section name, property name, field/control number, key field list,
    /// menu node GUID, procedure "Name@Id". A repeated key gets a "~n" suffix,
    /// an element without any key column is named "~ordinal".
    /// </summary>
    public string Key { get; }

    /// <summary>Display name, e.g. a procedure name without its @id.</summary>
    public string? Name { get; internal set; }

    /// <summary>The C/SIDE number of a procedure (@id), field or control, when there is one.</summary>
    public int? Number { get; internal set; }

    public CalNode? Parent { get; private set; }
    public IReadOnlyList<CalNode> Children => _children;

    /// <summary>First line index (inclusive) within the object.</summary>
    public int StartLine { get; }

    /// <summary>Last line index (exclusive) within the object.</summary>
    public int EndLine { get; }

    /// <summary>Byte offset (inclusive) within the object.</summary>
    public int Start { get; }

    /// <summary>Byte offset (exclusive) within the object.</summary>
    public int End { get; }

    public int Length => End - Start;
    public bool IsLeaf => _children.Count == 0;

    /// <summary>
    /// Slash-separated key path for display, e.g. "FIELDS/1" or "CODE/PostLines@12".
    /// Not unambiguous (keys may contain '/'); use <see cref="CalObject.Find"/> with separate keys to look up.
    /// </summary>
    public string Path
    {
        get
        {
            var parts = new Stack<string>();
            for (CalNode? n = this; n is not null && n.Kind != CalNodeKind.Object; n = n.Parent)
                if (n.Kind != CalNodeKind.Trivia)
                    parts.Push(n.Key);
            return string.Join('/', parts);
        }
    }

    internal void Add(CalNode child)
    {
        child.Parent = this;
        _children.Add(child);
    }

    public IEnumerable<CalNode> Descendants()
    {
        foreach (CalNode c in _children)
        {
            yield return c;
            foreach (CalNode d in c.Descendants())
                yield return d;
        }
    }

    /// <summary>The first non-trivia child with the given key.</summary>
    public CalNode? Child(string key)
        => _children.FirstOrDefault(c => c.Kind != CalNodeKind.Trivia && c.Key == key);

    public override string ToString() => $"{Kind} {Path} [{Start}..{End})";
}
