using System.IO.Hashing;
using System.Runtime.InteropServices;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Services;

/// <summary>
/// Computes an object's two hashes line by line while it is being indexed:
/// <see cref="NavObject.ContentHash"/> over the exact bytes the exporter writes
/// (trailing line breaks and blank lines trimmed), and <see cref="NavObject.CompareHash"/>
/// ignoring Date, Time, Modified and Version List, blank lines, trailing whitespace
/// and the line-ending style.
/// </summary>
internal sealed class ObjectHasher
{
    private static readonly byte[] Lf = "\n"u8.ToArray();

    private readonly XxHash128 _content = new();
    private readonly XxHash128 _compare = new();
    private readonly List<byte> _pendingBreaks = new(64);
    private bool _hasContent;

    /// <summary>Add one line; <paramref name="line"/> excludes '\n' but may end with '\r'.</summary>
    public void AddLine(ReadOnlySpan<byte> line, bool isMetadata)
    {
        bool hasCr = line.Length > 0 && line[^1] == (byte)'\r';
        ReadOnlySpan<byte> text = hasCr ? line[..^1] : line;

        if (text.Length > 0)
        {
            // Line breaks are hashed only once more content follows them.
            if (_hasContent)
                _content.Append(CollectionsMarshal.AsSpan(_pendingBreaks));
            _pendingBreaks.Clear();
            _content.Append(text);
            _hasContent = true;
        }

        if (hasCr)
            _pendingBreaks.Add((byte)'\r');
        _pendingBreaks.Add((byte)'\n');

        if (isMetadata)
            return;

        ReadOnlySpan<byte> trimmed = text.TrimEnd(" \t"u8);
        if (trimmed.Length == 0)
            return;
        _compare.Append(trimmed);
        _compare.Append(Lf);
    }

    /// <summary>Store both hashes on the object and reset for the next one.</summary>
    public void Finish(NavObject obj)
    {
        obj.ContentHash = Convert.ToHexString(_content.GetHashAndReset());
        obj.CompareHash = Convert.ToHexString(_compare.GetHashAndReset());
        _pendingBreaks.Clear();
        _hasContent = false;
    }
}
