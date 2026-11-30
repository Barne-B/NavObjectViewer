using System.Text;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Model;

/// <summary>One physical line of an object: byte range plus decoded text without the line terminator.</summary>
public readonly record struct CalLine(int Start, int ContentEnd, int End, string Text)
{
    public bool IsBlank => string.IsNullOrWhiteSpace(Text);

    /// <summary>Number of leading spaces.</summary>
    public int Indent
    {
        get
        {
            int i = 0;
            while (i < Text.Length && Text[i] == ' ')
                i++;
            return i;
        }
    }
}

public sealed record CalDiagnostic(int Line, string Message);

/// <summary>
/// A parsed C/AL object: the original bytes plus a lossless tree over them.
/// <see cref="Serialize"/> rebuilds the bytes from the tree's leaves.
/// </summary>
public sealed class CalObject
{
    internal CalObject(byte[] bytes, Encoding encoding, IReadOnlyList<CalLine> lines,
        NavObjectType type, int id, string name, CalNode root, IReadOnlyList<CalDiagnostic> diagnostics)
    {
        Bytes = bytes;
        Encoding = encoding;
        Lines = lines;
        Type = type;
        Id = id;
        Name = name;
        Root = root;
        Diagnostics = diagnostics;
    }

    public byte[] Bytes { get; }
    public Encoding Encoding { get; }
    public IReadOnlyList<CalLine> Lines { get; }
    public NavObjectType Type { get; }
    public int Id { get; }
    public string Name { get; }
    public CalNode Root { get; }
    public IReadOnlyList<CalDiagnostic> Diagnostics { get; }

    public ReadOnlySpan<byte> GetBytes(CalNode node) => Bytes.AsSpan(node.Start, node.Length);

    public string GetText(CalNode node) => Encoding.GetString(Bytes, node.Start, node.Length);

    /// <summary>
    /// Find a node by its key chain, e.g. Find("FIELDS", "1") or Find("REQUESTPAGE", "CONTROLS", "5").
    /// Keys may themselves contain '/', so the chain is passed as separate keys.
    /// </summary>
    public CalNode? Find(params string[] keys)
    {
        CalNode? node = Root;
        foreach (string key in keys)
        {
            node = node.Child(key);
            if (node is null)
                return null;
        }
        return node;
    }

    public CalNode? Section(string name) => Root.Child(name);

    /// <summary>Concatenate all leaf bytes. Equals <see cref="Bytes"/> for every parsed object.</summary>
    public byte[] Serialize()
    {
        using var ms = new MemoryStream(Bytes.Length);
        Write(Root, ms);
        return ms.ToArray();
    }

    private void Write(CalNode node, Stream output)
    {
        if (node.IsLeaf)
        {
            output.Write(Bytes, node.Start, node.Length);
            return;
        }
        foreach (CalNode child in node.Children)
            Write(child, output);
    }

    public override string ToString() => $"{Type} {Id} {Name}";
}
