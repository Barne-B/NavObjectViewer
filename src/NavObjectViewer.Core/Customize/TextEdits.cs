using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Customize;

/// <summary>An edit could not be applied; the message tells the AI (or person) how to fix the request.</summary>
public sealed class ChangeException(string message) : Exception(message);

/// <summary>
/// Text operations on a whole object: replace an exact snippet, replace or insert a part found by
/// its key chain. All texts use CRLF line breaks like C/SIDE exports.
/// </summary>
public static partial class TextEdits
{
    [GeneratedRegex(@"\r\n|\r|\n")]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex(@"^ *\d+:(?: |$)")]
    private static partial Regex LineNumberRegex();

    /// <summary>CRLF line breaks and exactly one line break at the end.</summary>
    public static string Normalize(string text)
        => LineBreakRegex().Replace(text, "\r\n").TrimEnd('\r', '\n') + "\r\n";

    /// <summary>CRLF line breaks, the end left as it is.</summary>
    public static string Crlf(string text) => LineBreakRegex().Replace(text, "\r\n");

    /// <summary>Remove the "  123: " prefixes of get_object_text output when every line has one.</summary>
    public static string StripLineNumbers(string text)
    {
        string[] lines = text.Split("\r\n");
        var content = lines.Where(l => l.Trim().Length > 0).ToList();
        if (content.Count == 0 || !content.All(l => LineNumberRegex().IsMatch(l)))
            return text;
        return string.Join("\r\n", lines.Select(l => LineNumberRegex().Replace(l, string.Empty, 1)));
    }

    /// <summary>Replace the only occurrence of <paramref name="oldText"/>; whitespace at line ends and indentation are tolerated.</summary>
    public static string ReplaceUnique(string text, string oldText, string newText, string label)
    {
        string old = StripLineNumbers(Crlf(oldText));
        string repl = StripLineNumbers(Crlf(newText));
        if (old.Trim().Length == 0)
            throw new ChangeException("oldText is empty. To add a new part (procedure, field, action, variable block) use insert_part.");
        if (old.EndsWith("\r\n", StringComparison.Ordinal) && repl.Length > 0 && !repl.EndsWith("\r\n", StringComparison.Ordinal))
            repl += "\r\n";

        int first = text.IndexOf(old, StringComparison.Ordinal);
        if (first >= 0)
        {
            int count = Count(text, old);
            if (count > 1)
                throw new ChangeException($"oldText occurs {count} times in {label}. Include more surrounding lines so it is unique.");
            return string.Concat(text.AsSpan(0, first), repl, text.AsSpan(first + old.Length));
        }

        // Tolerant match: the same lines ignoring indentation and trailing blanks.
        string[] lines = text.Split("\r\n");
        string[] want = old.TrimEnd('\r', '\n').Split("\r\n").Select(l => l.Trim()).ToArray();
        var starts = new List<int>();
        for (int s = 0; s + want.Length <= lines.Length; s++)
        {
            bool match = true;
            for (int k = 0; k < want.Length && match; k++)
                match = lines[s + k].Trim() == want[k];
            if (match)
                starts.Add(s);
        }
        if (starts.Count > 1)
            throw new ChangeException($"oldText occurs {starts.Count} times in {label}. Include more surrounding lines so it is unique.");
        if (starts.Count == 0)
            throw new ChangeException($"oldText was not found in {label}. It must match the current text (read it again with get_object_text on source 'work'; leave out the line numbers).");

        int start = 0;
        for (int i = 0; i < starts[0]; i++)
            start += lines[i].Length + 2;
        int end = start;
        for (int i = starts[0]; i < starts[0] + want.Length; i++)
            end += lines[i].Length + (i < starts[0] + want.Length - 1 ? 2 : 0);
        return string.Concat(text.AsSpan(0, start), repl.TrimEnd('\r', '\n'), text.AsSpan(end));
    }

    /// <summary>Replace a part (procedure, field, trigger, action ...) found by its key chain; empty text deletes it.</summary>
    public static string ReplacePart(string text, IReadOnlyList<string> keys, string newText, string label)
    {
        (CalObject cal, CalNode node) = Locate(text, keys, label);
        if (node.Kind is CalNodeKind.Object or CalNodeKind.Section)
            throw new ChangeException($"{string.Join(" > ", keys)} is a whole {node.Kind.ToString().ToLowerInvariant()}; replace its entries one by one or use edit_object.");

        string replacement = StripLineNumbers(Crlf(newText));
        if (replacement.Trim().Length == 0)
            replacement = string.Empty;
        else
        {
            replacement = replacement.TrimEnd('\r', '\n') + "\r\n";
            if (cal.GetText(node).EndsWith("\r\n\r\n", StringComparison.Ordinal))
                replacement += "\r\n"; // keep the blank line that separates members
        }
        return string.Concat(text.AsSpan(0, node.Start), replacement, text.AsSpan(node.End));
    }

    /// <summary>
    /// Insert a new part after the part named by <paramref name="keys"/>; when the keys name a section
    /// (or an action list) the part becomes its last entry. A global VAR block goes to the top of CODE.
    /// </summary>
    public static string InsertPart(string text, IReadOnlyList<string> keys, string newText, string label)
    {
        (CalObject cal, CalNode node) = Locate(text, keys, label);
        string insert = StripLineNumbers(Crlf(newText)).TrimEnd('\r', '\n') + "\r\n";
        if (insert.Trim().Length == 0)
            throw new ChangeException("The text to insert is empty.");

        int position;
        bool container = node.Kind == CalNodeKind.Section
                         || (node.Kind == CalNodeKind.Property && node.Children.Any(c => c.Kind == CalNodeKind.Element));
        if (container)
        {
            var entries = node.Children.Where(c => c.Kind is not CalNodeKind.Trivia).ToList();
            CalNode? close = node.Children.LastOrDefault(c => c.Kind == CalNodeKind.Trivia && cal.GetText(c).Trim() == "}");
            if (node.Key == "CODE" && insert.TrimStart().StartsWith("VAR", StringComparison.Ordinal))
            {
                if (entries.Any(e => e.Kind == CalNodeKind.Variables))
                    throw new ChangeException($"{label} already has a global VAR block; add variables to it with edit_object.");
                position = entries.FirstOrDefault()?.Start ?? close?.Start
                           ?? throw new ChangeException($"Cannot find where CODE of {label} starts.");
            }
            else
            {
                CalNode? last = entries.LastOrDefault(e => e.Kind != CalNodeKind.Documentation);
                CalNode? doc = entries.FirstOrDefault(e => e.Kind == CalNodeKind.Documentation);
                position = last?.End ?? doc?.Start ?? close?.Start
                           ?? throw new ChangeException($"Cannot find the end of {string.Join(" > ", keys)} in {label}.");
            }
            if (node.Key == "CODE" && !insert.EndsWith("\r\n\r\n", StringComparison.Ordinal))
                insert += "\r\n";
        }
        else
        {
            position = node.End;
            if (node.Kind is CalNodeKind.Procedure or CalNodeKind.Variables && !insert.EndsWith("\r\n\r\n", StringComparison.Ordinal))
                insert += "\r\n";
        }
        return string.Concat(text.AsSpan(0, position), insert, text.AsSpan(position));
    }

    /// <summary>Find a part by key chain; keys are matched exactly, then ignoring case, procedures also by name without @id.</summary>
    public static CalNode? FindNode(CalObject cal, IReadOnlyList<string> keys)
    {
        IReadOnlyList<string> chain = keys.Count == 1 && keys[0].Contains('/') && cal.Find(keys[0]) is null
            ? keys[0].Split('/')
            : keys;
        CalNode node = cal.Root;
        foreach (string key in chain)
        {
            string k = key.Trim();
            CalNode? next = node.Child(k)
                            ?? node.Children.FirstOrDefault(c => c.Kind != CalNodeKind.Trivia && c.Key.Equals(k, StringComparison.OrdinalIgnoreCase))
                            ?? node.Children.FirstOrDefault(c => c.Kind == CalNodeKind.Procedure && string.Equals(c.Name, k.Trim('"'), StringComparison.OrdinalIgnoreCase));
            if (next is null)
                return null;
            node = next;
        }
        return node;
    }

    public static CalObject Parse(string text) => CalParser.Parse(Encodings.Nav.GetBytes(text));

    private static (CalObject, CalNode) Locate(string text, IReadOnlyList<string> keys, string label)
    {
        if (Encodings.Nav.GetByteCount(text) != text.Length)
            throw new ChangeException($"{label} contains characters CP850 cannot store; fix them with edit_object first.");
        CalObject cal = Parse(text);
        if (keys.Count == 0)
            throw new ChangeException("Give the key chain of the part, e.g. [\"CODE\",\"PostLines@12\"] or [\"FIELDS\",\"10\"].");
        CalNode? node = FindNode(cal, keys);
        if (node is not null)
            return (cal, node);

        // Say which keys exist at the deepest level that matched.
        CalNode parent = cal.Root;
        for (int depth = 1; depth < keys.Count; depth++)
        {
            CalNode? next = FindNode(cal, keys.Take(depth).ToList());
            if (next is null)
                break;
            parent = next;
        }
        string available = string.Join(", ", parent.Children.Where(c => c.Kind != CalNodeKind.Trivia).Select(c => c.Key).Take(40));
        throw new ChangeException($"{label} has no part '{string.Join(" > ", keys)}'. Keys under {(parent.Kind == CalNodeKind.Object ? "the object" : parent.Path)}: {available}");
    }

    private static int Count(string text, string part)
    {
        int n = 0;
        for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    /// <summary>Line numbers (1-based) where <paramref name="token"/> occurs as a whole word.</summary>
    public static List<int> FindToken(string text, string token)
    {
        var result = new List<int>();
        if (token.Trim().Length == 0)
            return result;
        string[] lines = text.Split("\r\n");
        var word = new Regex(@"(?<![\w""])" + Regex.Escape(token.Trim()) + @"(?![\w""])", RegexOptions.IgnoreCase);
        for (int i = 0; i < lines.Length; i++)
            if (word.IsMatch(lines[i]))
                result.Add(i + 1);
        return result;
    }

    /// <summary>A unified excerpt: the given lines with a little context, numbered.</summary>
    public static string Excerpt(string text, IEnumerable<int> lineNumbers, int context = 2)
    {
        string[] lines = text.Split("\r\n");
        var show = new SortedSet<int>();
        foreach (int n in lineNumbers)
            for (int i = Math.Max(1, n - context); i <= Math.Min(lines.Length, n + context); i++)
                show.Add(i);
        var sb = new StringBuilder();
        int prev = 0;
        foreach (int i in show)
        {
            if (prev > 0 && i > prev + 1)
                sb.AppendLine("  ...");
            sb.Append($"{i,5}: ").AppendLine(lines[i - 1]);
            prev = i;
        }
        return sb.ToString();
    }
}
