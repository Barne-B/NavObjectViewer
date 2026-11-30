using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Model;

/// <summary>
/// Lossless, line-based parser for one C/AL object as written by C/SIDE (finsql)
/// text export. It relies on the export's fixed layout: sections at indent 2,
/// their entries at indent 4, nested sections (REQUESTPAGE) two deeper. Every
/// line ends up in exactly one leaf, so <see cref="CalObject.Serialize"/> always
/// returns the input bytes; anything unexpected becomes an
/// <see cref="CalNodeKind.Unparsed"/> node plus a diagnostic instead of an exception.
/// </summary>
public static partial class CalParser
{
    [GeneratedRegex(@"^OBJECT\s+(?<b>\[)?\s*(?<type>[A-Za-z]+)\s+(?<id>\d+)(?:\s+(?<name>.*?))?\s*\]?\s*$")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9-]*$")]
    private static partial Regex SectionNameRegex();

    [GeneratedRegex(@"^(?:LOCAL\s+)?PROCEDURE\s+(?<name>""[^""]*""|[^@(]+?)@(?<id>\d+)")]
    private static partial Regex ProcedureRegex();

    [GeneratedRegex(@"^EVENT\s+(?<name>.+?)\(")]
    private static partial Regex EventRegex();

    private static readonly HashSet<string> PropertySections = new(StringComparer.Ordinal)
    {
        "OBJECT-PROPERTIES", "PROPERTIES",
    };

    private static readonly HashSet<string> RawSections = new(StringComparer.Ordinal)
    {
        "RDLDATA", "WORDLAYOUT",
    };

    /// <summary>Sections whose entries are identified by the second column instead of the first.</summary>
    private static readonly HashSet<string> SecondColumnKeySections = new(StringComparer.Ordinal)
    {
        "KEYS", "MENUNODES",
    };

    public static CalObject Parse(byte[] bytes, Encoding? encoding = null)
    {
        Encoding enc = encoding ?? Encodings.Nav;
        var ctx = new Context(bytes, enc, SplitLines(bytes, enc));
        CalNode root = ctx.Node(CalNodeKind.Object, "", 0, ctx.Lines.Count);

        NavObjectType type = NavObjectType.Unknown;
        int id = 0;
        string name = string.Empty;

        Match m = ctx.Lines.Count > 0 ? HeaderRegex().Match(ctx.Lines[0].Text) : Match.Empty;
        if (!m.Success)
        {
            if (ctx.Lines.Count > 0)
                ctx.AddUnparsed(root, 0, ctx.Lines.Count, "Missing OBJECT header line.");
        }
        else
        {
            type = NavObjectTypes.Parse(m.Groups["type"].Value);
            id = int.Parse(m.Groups["id"].Value);
            name = m.Groups["name"].Value.Trim();
            ParseObjectBody(ctx, root);
        }

        ctx.CheckCoverage(root);
        return new CalObject(bytes, enc, ctx.Lines, type, id, name, root, ctx.Diagnostics);
    }

    private static void ParseObjectBody(Context ctx, CalNode root)
    {
        int n = ctx.Lines.Count;
        int open = 1;
        while (open < n && ctx.Lines[open].IsBlank)
            open++;

        if (open >= n || ctx.Lines[open].Text != "{")
        {
            root.Add(ctx.Node(CalNodeKind.Trivia, "header", 0, 1));
            if (n > 1)
                ctx.AddUnparsed(root, 1, n, "Expected '{' after the OBJECT header.");
            return;
        }

        root.Add(ctx.Node(CalNodeKind.Trivia, "header", 0, open + 1));

        // The object's closing brace is the last "}" at column 0; everything after it is trailing trivia.
        int close = n - 1;
        while (close > open && ctx.Lines[close].Text != "}")
            close--;

        if (close <= open)
        {
            ParseSections(ctx, root, open + 1, n, 2);
            ctx.Diagnostics.Add(new CalDiagnostic(n - 1, "Missing closing '}' of the object."));
            return;
        }

        ParseSections(ctx, root, open + 1, close, 2);
        root.Add(ctx.Node(CalNodeKind.Trivia, "end", close, n));
    }

    /// <summary>Parse consecutive "NAME / { / ... / }" blocks at the given indent in [from, to).</summary>
    private static void ParseSections(Context ctx, CalNode parent, int from, int to, int indent)
    {
        string pad = new(' ', indent);
        string openLine = pad + "{";
        string closeLine = pad + "}";
        int i = from;

        while (i < to)
        {
            if (ctx.Lines[i].IsBlank)
            {
                int b = i;
                while (i < to && ctx.Lines[i].IsBlank)
                    i++;
                parent.Add(ctx.Node(CalNodeKind.Trivia, "blank", b, i));
                continue;
            }

            if (!IsSectionStart(ctx, i, to, indent))
            {
                int u = i;
                i++;
                while (i < to && !IsSectionStart(ctx, i, to, indent))
                    i++;
                ctx.AddUnparsed(parent, u, i, $"Unexpected content at indent {indent}.");
                continue;
            }

            string name = ctx.Lines[i].Text.Trim();
            int bodyStart = i + 2;
            int close = FindSectionClose(ctx, name, bodyStart, to, closeLine);
            if (close < 0)
            {
                ctx.AddUnparsed(parent, i, to, $"Section {name} has no closing brace.");
                return;
            }

            CalNode section = ctx.Node(CalNodeKind.Section, name, i, close + 1);
            section.Name = name;
            section.Add(ctx.Node(CalNodeKind.Trivia, "open", i, i + 2));
            ParseSectionBody(ctx, section, name, bodyStart, close, indent + 2);
            section.Add(ctx.Node(CalNodeKind.Trivia, "close", close, close + 1));
            parent.Add(section);
            i = close + 1;
        }
    }

    private static bool IsSectionStart(Context ctx, int i, int to, int indent)
    {
        CalLine line = ctx.Lines[i];
        if (line.Indent != indent || i + 1 >= to)
            return false;
        if (!SectionNameRegex().IsMatch(line.Text.AsSpan(indent).ToString()))
            return false;
        CalLine next = ctx.Lines[i + 1];
        return next.Indent == indent && next.Text.Length == indent + 1 && next.Text[indent] == '{';
    }

    private static int FindSectionClose(Context ctx, string name, int from, int to, string closeLine)
    {
        int i = from;
        if (RawSections.Contains(name))
        {
            // Layout payloads end with an END_OF_<NAME> marker; the closing brace follows it.
            for (int j = from; j < to; j++)
            {
                if (ctx.Lines[j].Text.TrimStart().StartsWith("END_OF_", StringComparison.Ordinal))
                {
                    i = j + 1;
                    break;
                }
            }
        }

        for (; i < to; i++)
            if (ctx.Lines[i].Text == closeLine)
                return i;
        return -1;
    }

    private static void ParseSectionBody(Context ctx, CalNode section, string name, int from, int to, int indent)
    {
        if (from >= to)
            return;

        int first = from;
        while (first < to && ctx.Lines[first].IsBlank)
            first++;

        if (first == to)
        {
            section.Add(ctx.Node(CalNodeKind.Trivia, "blank", from, to));
            return;
        }

        if (RawSections.Contains(name))
        {
            section.Add(ctx.Node(CalNodeKind.Raw, "content", from, to));
            return;
        }

        if (PropertySections.Contains(name))
        {
            ParseProperties(ctx, section, from, to, indent);
            return;
        }

        if (name == "CODE")
        {
            ParseCode(ctx, section, from, to, indent);
            return;
        }

        if (IsSectionStart(ctx, first, to, indent))
        {
            ParseSections(ctx, section, from, to, indent);
            return;
        }

        CalLine firstLine = ctx.Lines[first];
        if (firstLine.Indent == indent && firstLine.Text.Length > indent && firstLine.Text[indent] == '{')
        {
            ParseElements(ctx, section, name, from, to, indent);
            return;
        }

        section.Add(ctx.Node(CalNodeKind.Raw, "content", from, to));
    }

    /// <summary>
    /// A property starts at a line at exactly <paramref name="indent"/> that is not a brace;
    /// deeper lines, blank lines and braces at the same indent (ActionList=ACTIONS { ... })
    /// continue it.
    /// </summary>
    private static void ParseProperties(Context ctx, CalNode section, int from, int to, int indent)
    {
        int i = from;
        if (!IsPropertyStart(ctx.Lines[i], indent))
        {
            int t = i;
            while (i < to && !IsPropertyStart(ctx.Lines[i], indent))
                i++;
            if (ctx.AllBlank(t, i))
                section.Add(ctx.Node(CalNodeKind.Trivia, "blank", t, i));
            else
                ctx.AddUnparsed(section, t, i, "Unexpected content before the first property.");
        }

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        while (i < to)
        {
            int start = i++;
            while (i < to && !IsPropertyStart(ctx.Lines[i], indent))
                i++;

            string text = ctx.Lines[start].Text;
            int eq = text.IndexOf('=', indent);
            string propName = (eq > indent ? text[indent..eq] : text[indent..]).Trim();
            CalNode prop = ctx.Node(CalNodeKind.Property, Unique(seen, propName), start, i);
            prop.Name = propName;
            if (eq > indent && text[(eq + 1)..].Trim() == "ACTIONS")
                ParseActionList(ctx, prop, start, i, indent);
            section.Add(prop);
        }
    }

    /// <summary>
    /// "ActionList=ACTIONS" followed by "{ ... }" on the same indent: each action becomes an
    /// element keyed by its id, so actions can be diffed and merged one by one.
    /// </summary>
    private static void ParseActionList(Context ctx, CalNode prop, int start, int end, int indent)
    {
        string pad = new(' ', indent);
        int open = start + 1;
        if (open >= end || ctx.Lines[open].Text != pad + "{")
            return;

        int close = open + 1;
        while (close < end && ctx.Lines[close].Text != pad + "}")
            close++;
        if (close >= end)
            return;

        prop.Add(ctx.Node(CalNodeKind.Trivia, "open", start, open + 1));
        if (close > open + 1)
            ParseElements(ctx, prop, "ACTIONS", open + 1, close, indent + 2);
        prop.Add(ctx.Node(CalNodeKind.Trivia, "close", close, end));
    }

    private static bool IsPropertyStart(CalLine line, int indent)
    {
        if (line.Indent != indent || line.Text.Length <= indent)
            return false;
        char c = line.Text[indent];
        return c != '{' && c != '}';
    }

    /// <summary>Each element starts with "{" at exactly <paramref name="indent"/> and runs until the next one.</summary>
    private static void ParseElements(Context ctx, CalNode section, string sectionName, int from, int to, int indent)
    {
        int i = from;
        if (!IsElementStart(ctx.Lines[i], indent))
        {
            int t = i;
            while (i < to && !IsElementStart(ctx.Lines[i], indent))
                i++;
            if (ctx.AllBlank(t, i))
                section.Add(ctx.Node(CalNodeKind.Trivia, "blank", t, i));
            else
                ctx.AddUnparsed(section, t, i, $"Unexpected content before the first {sectionName} entry.");
        }

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        int ordinal = 0;
        while (i < to)
        {
            int start = i++;
            while (i < to && !IsElementStart(ctx.Lines[i], indent))
                i++;

            ordinal++;
            string key = ElementKey(ctx.Lines[start].Text, indent, sectionName, out int? number, out string? name);
            if (key.Length == 0)
                key = "~" + ordinal;

            CalNode element = ctx.Node(CalNodeKind.Element, Unique(seen, key), start, i);
            element.Number = number;
            element.Name = name;
            section.Add(element);
        }
    }

    private static bool IsElementStart(CalLine line, int indent)
        => line.Indent == indent && line.Text.Length > indent && line.Text[indent] == '{';

    private static string ElementKey(string firstLine, int indent, string sectionName, out int? number, out string? name)
    {
        number = null;
        name = null;
        string inner = firstLine[(indent + 1)..];
        string[] cols = inner.Split(';');

        // Table fields: { No ; Enabled ; Name ; Type ; ...
        if (sectionName == "FIELDS" && cols.Length > 3)
            name = cols[2].Trim();
        int col = SecondColumnKeySections.Contains(sectionName) ? 1 : 0;
        if (cols.Length <= col)
            return string.Empty;

        string key = cols[col].Trim().TrimEnd('}').Trim();
        if (int.TryParse(key, out int n))
            number = n;
        return key;
    }

    /// <summary>
    /// CODE members sit at <paramref name="indent"/>: the global VAR block, procedures
    /// (with leading [attributes]) that end at "END;" on the same indent, and the
    /// documentation trigger "BEGIN ... END.". Blank lines after a member belong to it.
    /// </summary>
    private static void ParseCode(Context ctx, CalNode section, int from, int to, int indent)
    {
        string pad = new(' ', indent);
        string procEnd = pad + "END;";
        string docEnd = pad + "END.";
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        int i = from;

        int lead = i;
        while (i < to && ctx.Lines[i].IsBlank)
            i++;
        if (i > lead)
            section.Add(ctx.Node(CalNodeKind.Trivia, "blank", lead, i));

        while (i < to)
        {
            CalLine line = ctx.Lines[i];
            string body = line.Indent == indent ? line.Text[indent..] : string.Empty;
            int start = i;

            if (body == "VAR")
            {
                // Long TextConst values wrap onto continuation lines at the member indent.
                i++;
                while (i < to && !IsCodeMemberStart(ctx.Lines[i], indent))
                    i++;
                section.Add(ctx.Node(CalNodeKind.Variables, Unique(seen, "VAR"), start, i));
                continue;
            }

            if (body.StartsWith('[') || body.StartsWith("PROCEDURE ", StringComparison.Ordinal)
                || body.StartsWith("LOCAL PROCEDURE ", StringComparison.Ordinal)
                || body.StartsWith("EVENT ", StringComparison.Ordinal))
            {
                int header = i;
                while (header < to && ctx.Lines[header].Indent == indent
                       && ctx.Lines[header].Text.Length > indent && ctx.Lines[header].Text[indent] == '[')
                    header++;

                int end = header;
                while (end < to && ctx.Lines[end].Text != procEnd)
                    end++;

                if (header >= to || end >= to)
                {
                    ctx.AddUnparsed(section, start, to, "Procedure without END; at its indent.");
                    return;
                }

                i = SkipBlank(ctx, end + 1, to);
                string signature = ctx.Lines[header].Text[indent..];
                section.Add(ProcedureNode(ctx, seen, signature, start, i));
                continue;
            }

            if (IsDocumentationStart(body))
            {
                int end = i;
                while (end < to && ctx.Lines[end].Text != docEnd)
                    end++;
                if (end >= to)
                {
                    ctx.AddUnparsed(section, start, to, "Documentation trigger without END.");
                    return;
                }

                i = SkipBlank(ctx, end + 1, to);
                section.Add(ctx.Node(CalNodeKind.Documentation, Unique(seen, "Documentation"), start, i));
                continue;
            }

            i++;
            while (i < to && !IsCodeMemberStart(ctx.Lines[i], indent))
                i++;
            ctx.AddUnparsed(section, start, i, "Unexpected line in CODE.");
        }
    }

    private static bool IsCodeMemberStart(CalLine line, int indent)
    {
        if (line.Indent != indent || line.Text.Length <= indent)
            return false;
        string body = line.Text[indent..];
        return body == "VAR" || IsDocumentationStart(body) || body.StartsWith('[')
            || body.StartsWith("PROCEDURE ", StringComparison.Ordinal)
            || body.StartsWith("LOCAL PROCEDURE ", StringComparison.Ordinal)
            || body.StartsWith("EVENT ", StringComparison.Ordinal);
    }

    /// <summary>"BEGIN", or "BEGIN    {" when the documentation comment opens on the same line.</summary>
    private static bool IsDocumentationStart(string body)
        => body.StartsWith("BEGIN", StringComparison.Ordinal)
           && (body.Length == 5 || body[5] == ' ' || body[5] == '{');

    private static CalNode ProcedureNode(Context ctx, Dictionary<string, int> seen, string signature, int start, int end)
    {
        string key;
        string name;
        int? number = null;

        Match p = ProcedureRegex().Match(signature);
        if (p.Success)
        {
            name = p.Groups["name"].Value.Trim().Trim('"');
            number = int.Parse(p.Groups["id"].Value);
            key = $"{name}@{number}";
        }
        else
        {
            Match e = EventRegex().Match(signature);
            name = e.Success ? e.Groups["name"].Value.Trim() : signature.Trim();
            key = "EVENT " + name;
        }

        CalNode node = ctx.Node(CalNodeKind.Procedure, Unique(seen, key), start, end);
        node.Name = name;
        node.Number = number;
        return node;
    }

    private static int SkipBlank(Context ctx, int i, int to)
    {
        while (i < to && ctx.Lines[i].IsBlank)
            i++;
        return i;
    }

    private static string Unique(Dictionary<string, int> seen, string key)
    {
        if (!seen.TryGetValue(key, out int count))
        {
            seen[key] = 1;
            return key;
        }
        seen[key] = ++count;
        return $"{key}~{count}";
    }

    private static List<CalLine> SplitLines(byte[] bytes, Encoding enc)
    {
        var lines = new List<CalLine>();
        int start = 0;
        while (start < bytes.Length)
        {
            int nl = Array.IndexOf(bytes, (byte)'\n', start);
            int end = nl < 0 ? bytes.Length : nl + 1;
            int contentEnd = nl < 0 ? bytes.Length : nl;
            if (contentEnd > start && bytes[contentEnd - 1] == (byte)'\r')
                contentEnd--;
            lines.Add(new CalLine(start, contentEnd, end, enc.GetString(bytes, start, contentEnd - start)));
            start = end;
        }
        return lines;
    }

    private sealed class Context(byte[] bytes, Encoding enc, List<CalLine> lines)
    {
        public byte[] Bytes { get; } = bytes;
        public Encoding Encoding { get; } = enc;
        public List<CalLine> Lines { get; } = lines;
        public List<CalDiagnostic> Diagnostics { get; } = [];

        public CalNode Node(CalNodeKind kind, string key, int startLine, int endLine)
        {
            int start = startLine < Lines.Count ? Lines[startLine].Start : Bytes.Length;
            int end = endLine > startLine ? Lines[endLine - 1].End : start;
            return new CalNode(kind, key, startLine, endLine, start, end);
        }

        public bool AllBlank(int from, int to)
        {
            for (int i = from; i < to; i++)
                if (!Lines[i].IsBlank)
                    return false;
            return true;
        }

        public void AddUnparsed(CalNode parent, int from, int to, string message)
        {
            parent.Add(Node(CalNodeKind.Unparsed, $"unparsed@{from + 1}", from, to));
            Diagnostics.Add(new CalDiagnostic(from + 1, message));
        }

        /// <summary>Verify that every composite node's children tile its range with no gap or overlap.</summary>
        public void CheckCoverage(CalNode node)
        {
            if (node.IsLeaf)
                return;
            int pos = node.Start;
            foreach (CalNode child in node.Children)
            {
                if (child.Start != pos)
                    Diagnostics.Add(new CalDiagnostic(child.StartLine + 1, $"Coverage gap before {child}."));
                pos = child.End;
                CheckCoverage(child);
            }
            if (pos != node.End)
                Diagnostics.Add(new CalDiagnostic(node.EndLine, $"Coverage gap at end of {node}."));
        }
    }
}
