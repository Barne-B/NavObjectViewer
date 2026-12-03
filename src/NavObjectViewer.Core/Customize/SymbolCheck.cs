using System.Text.RegularExpressions;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Core.Customize;

/// <summary>The names an object defines for others: fields, functions and (pages, codeunits) its record.</summary>
public sealed class ObjectSymbols
{
    public required NavObjectType Type { get; init; }
    public required int Id { get; init; }
    public required string Name { get; init; }
    public HashSet<string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Function name → true when LOCAL.</summary>
    public Dictionary<string, bool> Procedures { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Page SourceTable or codeunit TableNo: the table behind Rec.</summary>
    public int? RecordTable { get; init; }

    public string Label => $"{Type} {Id} {Name}";

    public static ObjectSymbols From(CalObject cal)
    {
        CalNode? props = cal.Section("PROPERTIES");
        int? recordTable = null;
        if (props is not null)
        {
            CalNode? p = props.Child(cal.Type == NavObjectType.Codeunit ? "TableNo" : "SourceTable");
            if (p is not null && Regex.Match(cal.GetText(p), @"=\s*(?:Table)?(\d+)") is { Success: true } m)
                recordTable = int.Parse(m.Groups[1].Value);
        }

        var symbols = new ObjectSymbols { Type = cal.Type, Id = cal.Id, Name = cal.Name, RecordTable = recordTable };
        if (cal.Section("FIELDS") is { } fields)
            foreach (CalNode f in fields.Children.Where(c => c.Kind == CalNodeKind.Element && c.Name is { Length: > 0 }))
                symbols.Fields.Add(f.Name!);
        if (cal.Section("CODE") is { } code)
            foreach (CalNode p in code.Children.Where(c => c.Kind == CalNodeKind.Procedure && c.Number is not null && c.Name is not null))
            {
                bool local = cal.Lines.Skip(p.StartLine).Take(p.EndLine - p.StartLine).Select(l => l.Text.TrimStart())
                    .FirstOrDefault(t => !t.StartsWith('['))?.StartsWith("LOCAL ", StringComparison.Ordinal) == true;
                symbols.Procedures.TryAdd(p.Name!, local);
            }
        return symbols;
    }
}

/// <summary>
/// Compile-like name checks on the changed lines of an object, so the AI cannot leave invented
/// variables, fields or functions behind: every name must be declared, be a field or function of
/// the record it is used on, a function of the object, or C/AL itself. Objects that are in no
/// export cannot be checked and are reported as warnings.
/// </summary>
public static partial class SymbolCheck
{
    /// <summary>System objects (Integer, Date, Company, ...) exist in every database and are never exported.</summary>
    public const int SystemIdStart = 2000000000;

    [GeneratedRegex(@"(?<name>""[^""\r\n]+""|[A-Za-z_]\w*)@(?<id>\d+)\s*:(?!:)\s*(?:TEMPORARY\s+)?(?:ARRAY\s*\[[^\]]*\]\s*OF\s+)?(?:TEMPORARY\s+)?(?:(?<type>[A-Za-z]+)(?:\s*(?<tid>\d+))?)?")]
    private static partial Regex DeclarationRegex();

    [GeneratedRegex(@"\)\s*(?<name>""[^""\r\n]+""|[A-Za-z_]\w*)\s*:\s*(?:TEMPORARY\s+)?(?<type>[A-Za-z]+)?\s*(?<tid>\d+)?[^;\r\n]*;")]
    private static partial Regex ReturnValueRegex();

    [GeneratedRegex(@"\bOn[A-Za-z]+=")]
    private static partial Regex TriggerRegex();

    [GeneratedRegex(@"^(Code|Text)\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex SizedTypeRegex();

    [GeneratedRegex(@"\bSourceExpr=(?<e>""[^""\r\n]+""|[A-Za-z_]\w*)\s*(?:;|\}|$)")]
    private static partial Regex SourceExprRegex();

    private enum Kind { Ident, Quoted, Punct, Other }

    private readonly record struct Lexeme(Kind Kind, string Text, int Line)
    {
        public bool IsName => Kind is Kind.Ident or Kind.Quoted;
        public bool Is(char c) => Kind == Kind.Punct && Text[0] == c;
    }

    private sealed record Decl(string Name, string Type, int? TypeId);

    /// <summary>Paren context for calls whose arguments cannot be judged (Query columns, XMLport nodes).</summary>
    private static readonly ObjectSymbols Anything = new() { Type = NavObjectType.Unknown, Id = 0, Name = "*" };

    /// <summary>
    /// Check the lines in <paramref name="changedLines"/> (0-based) of <paramref name="cal"/>.
    /// <paramref name="symbols"/> resolves other objects (null when they are in no export).
    /// </summary>
    public static void Run(CalObject cal, ISet<int> changedLines, Func<NavObjectType, int, ObjectSymbols?> symbols,
        Action<CheckSeverity, string> report)
    {
        if (cal.Type is not (NavObjectType.Table or NavObjectType.Page or NavObjectType.Codeunit or NavObjectType.Report))
            return;
        if (changedLines.Count == 0)
            return;

        var self = ObjectSymbols.From(cal);
        var unverifiable = new SortedSet<string>();
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Report(CheckSeverity s, int line, string message)
        {
            if (reported.Add(message))
                report(s, $"Line {line + 1}: {message}");
        }

        // Names used on unchanged lines are known to compile already.
        var knownUnchanged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < cal.Lines.Count; i++)
            if (!changedLines.Contains(i))
                knownUnchanged.UnionWith(ProposalCheck.Identifiers(cal.Lines[i].Text, skipStrings: true));

        var globals = new Dictionary<string, Decl>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cal.Section("CODE") is { } codeSection)
            foreach (CalNode v in codeSection.Children.Where(c => c.Kind == CalNodeKind.Variables))
                AddDeclarations(cal.GetText(v), globals, ambiguous);
        bool reportGuessing = false; // a data item whose name cannot be known

        // Report data items are record variables named after DataItemVarName or their table.
        var dataItems = new Dictionary<CalNode, int>();
        if (cal.Type == NavObjectType.Report && cal.Section("DATASET") is { } dataset)
            foreach (CalNode item in dataset.Children.Where(c => c.Kind == CalNodeKind.Element))
            {
                string text = cal.GetText(item);
                Match t = Regex.Match(text, @"DataItemTable=Table(\d+)");
                if (!t.Success)
                    continue;
                int table = int.Parse(t.Groups[1].Value);
                dataItems[item] = table;
                // NAV 2013+: "{ id ; indent ; DataItem ; Name ;"; older reports: DataItemVarName or the table name.
                string[] cols = cal.Lines[item.StartLine].Text.Split(';');
                Match v = Regex.Match(text, @"DataItemVarName=(?<n>[^;\r\n]+?)\s*;");
                string? name = cols.Length > 3 && cols[2].Trim() == "DataItem" && cols[3].Trim().Length > 0
                    ? cols[3].Trim().TrimEnd('}').Trim()
                    : v.Success ? v.Groups["n"].Value.Trim().Trim('"') : symbols(NavObjectType.Table, table)?.Name;
                if (name is { Length: > 0 })
                    globals.TryAdd(name, new Decl(name, "Record", table));
                else
                    reportGuessing = true;
            }

        // A report's request page may have its own SourceTable; its fields are then usable without a prefix.
        int? requestTable = null;
        if (cal.Type == NavObjectType.Report && cal.Find("REQUESTPAGE", "PROPERTIES", "SourceTable") is { } rpSource
            && Regex.Match(cal.GetText(rpSource), @"Table(\d+)") is { Success: true } rpm)
            requestTable = int.Parse(rpm.Groups[1].Value);

        int? recTable = cal.Type == NavObjectType.Table ? cal.Id : self.RecordTable ?? requestTable;
        ObjectSymbols? recSymbols = recTable is null ? null : recTable == cal.Id && cal.Type == NavObjectType.Table ? self : symbols(NavObjectType.Table, recTable.Value);
        if (recTable is not null && recSymbols is null)
            unverifiable.Add($"Table {recTable}");

        foreach (CodeBody codeBody in Bodies(cal))
        {
            CalNode unit = codeBody.Unit;
            List<(int Line, string Text)> body = codeBody.Lines;
            if (!body.Any(b => changedLines.Contains(b.Line)))
                continue;

            var locals = new Dictionary<string, Decl>(StringComparer.OrdinalIgnoreCase);
            var localAmbiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string unitText = cal.GetText(unit);
            AddDeclarations(unitText, locals, localAmbiguous);
            if (unit.Kind == CalNodeKind.Procedure && ReturnValueRegex().Match(unitText) is { Success: true } ret)
                locals.TryAdd(Unquote(ret.Groups["name"].Value), new Decl(Unquote(ret.Groups["name"].Value),
                    ret.Groups["type"].Success ? ret.Groups["type"].Value : "Option",
                    ret.Groups["tid"].Success ? int.Parse(ret.Groups["tid"].Value) : null));

            // Fields usable without a record: the table's own, the page's source table, a data item's table.
            var implicitTables = new List<ObjectSymbols>();
            bool requestPageUnit = requestTable is not null; // C/SIDE lets the whole report use the request page record
            bool recordUnit = cal.Type is NavObjectType.Table or NavObjectType.Page || requestPageUnit
                              || (cal.Type == NavObjectType.Codeunit && unit.Key == "OnRun");
            if (recordUnit && recSymbols is not null)
                implicitTables.Add(recSymbols);
            bool guessing = reportGuessing; // after a WITH on something unknown, bare names cannot be judged
            if (recordUnit && recTable is not null && recSymbols is null)
                guessing = true; // e.g. a system table as source table
            if (cal.Type == NavObjectType.Report && dataItems.TryGetValue(unit, out int itemTable))
            {
                if (symbols(NavObjectType.Table, itemTable) is { } its)
                    implicitTables.Add(its);
                else
                    guessing = true; // e.g. Integer data items: system tables are in no export
            }

            Decl? Resolve(string name)
            {
                if (localAmbiguous.Contains(name) || (!locals.ContainsKey(name) && ambiguous.Contains(name)))
                    return null;
                if (locals.TryGetValue(name, out Decl? d) || globals.TryGetValue(name, out d))
                    return d;
                if ((name.Equals("Rec", StringComparison.OrdinalIgnoreCase) || name.Equals("xRec", StringComparison.OrdinalIgnoreCase)) && recTable is not null)
                    return new Decl(name, "Record", recTable);
                return null;
            }

            ObjectSymbols? TableOf(Decl d, int line)
            {
                if (!d.Type.Equals("Record", StringComparison.OrdinalIgnoreCase) || d.TypeId is null)
                    return null;
                if (d.TypeId == cal.Id && cal.Type == NavObjectType.Table)
                    return self;
                ObjectSymbols? s = symbols(NavObjectType.Table, d.TypeId.Value);
                if (s is null && changedLines.Contains(line))
                    unverifiable.Add($"Table {d.TypeId}");
                return s;
            }

            bool IsKnownName(string name, IEnumerable<ObjectSymbols> contextTables)
                => contextTables.Contains(Anything)
                   || Resolve(name) is not null
                   || localAmbiguous.Contains(name) || ambiguous.Contains(name)
                   || self.Procedures.ContainsKey(name)
                   || implicitTables.Any(t => t.Fields.Contains(name) || t.Procedures.ContainsKey(name))
                   || contextTables.Any(t => t.Fields.Contains(name) || t.Procedures.ContainsKey(name))
                   || CalLanguage.IsKnown(name)
                   || CalLanguage.RecordMethods.Contains(name) && implicitTables.Count > 0
                   || SizedTypeRegex().IsMatch(name)
                   || knownUnchanged.Contains(name);

            List<Lexeme> lex = Lex(body);
            var parenTables = new Stack<ObjectSymbols?>();
            for (int k = 0; k < lex.Count; k++)
            {
                Lexeme l = lex[k];
                if (l.Is('('))
                {
                    // A field-taking record method: its arguments may name fields of that record.
                    ObjectSymbols? ctx = null;
                    if (k >= 3 && lex[k - 1].IsName && lex[k - 2].Is('.') && ReceiverOf(lex, k - 2) is { } ri && Resolve(lex[ri].Text) is { } rd)
                    {
                        if (rd.Type.Equals("Query", StringComparison.OrdinalIgnoreCase) || rd.Type.Equals("XMLport", StringComparison.OrdinalIgnoreCase))
                            ctx = Anything; // query columns and XMLport nodes as arguments
                        else if (CalLanguage.FieldArgumentMethods.Contains(lex[k - 1].Text) && rd.Type.Equals("Record", StringComparison.OrdinalIgnoreCase))
                            ctx = TableOf(rd, l.Line) ?? Anything; // a table in no export: its fields cannot be judged
                    }
                    else if (k >= 1 && lex[k - 1].IsName && CalLanguage.FieldArgumentMethods.Contains(lex[k - 1].Text)
                             && (k < 2 || !lex[k - 2].Is('.')) && implicitTables.Count > 0)
                        ctx = implicitTables[0];
                    parenTables.Push(ctx);
                    continue;
                }
                if (l.Is(')'))
                {
                    if (parenTables.Count > 0)
                        parenTables.Pop();
                    continue;
                }

                // WITH r DO: r's fields and functions can be used without "r.".
                if (l.Kind == Kind.Ident && l.Text.Equals("WITH", StringComparison.OrdinalIgnoreCase))
                {
                    int doAt = k + 1;
                    while (doAt < lex.Count && !lex[doAt].Text.Equals("DO", StringComparison.OrdinalIgnoreCase) && doAt - k < 40)
                        doAt++;
                    bool simple = doAt < lex.Count && lex[k + 1].IsName && (doAt == k + 2 || lex[k + 2].Is('['));
                    if (simple && Resolve(lex[k + 1].Text) is { } wd && TableOf(wd, l.Line) is { } wt)
                        implicitTables.Add(wt);
                    else
                        guessing = true;
                    continue;
                }

                if (!l.IsName || !changedLines.Contains(l.Line))
                    continue;

                bool afterDot = k >= 1 && lex[k - 1].Is('.');
                bool optionValue = k >= 2 && lex[k - 1].Is(':') && lex[k - 2].Is(':');
                if (optionValue)
                    continue;

                if (afterDot)
                {
                    if (ReceiverOf(lex, k - 1) is not { } rIndex || (rIndex >= 1 && lex[rIndex - 1].Is('.')))
                        continue; // a.b.c chains (CurrPage.Part.PAGE) and calls on results are not checked
                    Decl? receiver = Resolve(lex[rIndex].Text);
                    if (receiver is null)
                        continue;
                    CheckMember(receiver, l, symbols, TableOf, unverifiable, Report);
                    continue;
                }

                bool call = k + 1 < lex.Count && lex[k + 1].Is('(');
                if (guessing || IsKnownName(l.Text, parenTables.Where(t => t is not null)!))
                    continue;
                if (call)
                    Report(CheckSeverity.Warning, l.Line, $"\"{l.Text}\" is called but is neither a function of {cal.Type} {cal.Id} nor a known C/AL function.");
                else
                    Report(CheckSeverity.Error, l.Line, $"Unknown name \"{l.Text}\": not declared, not a field of the record and not C/AL. C/SIDE would say \"You have specified an unknown variable\".");
            }
        }

        // Page controls bound to a field: SourceExpr must name a field of the source table or a global.
        if (cal.Type == NavObjectType.Page)
            foreach (CalNode element in cal.Root.Descendants().Where(n => n.Kind == CalNodeKind.Element))
                for (int i = element.StartLine; i < element.EndLine; i++)
                {
                    if (!changedLines.Contains(i) || SourceExprRegex().Match(cal.Lines[i].Text) is not { Success: true } m)
                        continue;
                    string name = Unquote(m.Groups["e"].Value);
                    bool known = recSymbols?.Fields.Contains(name) == true || recSymbols?.Procedures.ContainsKey(name) == true
                                 || globals.ContainsKey(name) || self.Procedures.ContainsKey(name) || CalLanguage.IsKnown(name)
                                 || knownUnchanged.Contains(name);
                    if (!known && recSymbols is not null)
                        Report(CheckSeverity.Error, i, $"SourceExpr \"{name}\" is not a field of {recSymbols.Label} or a global variable.");
                }

        foreach (string missing in unverifiable.Where(u => !(int.TryParse(u[(u.LastIndexOf(' ') + 1)..], out int uid) && uid >= SystemIdStart)))
            report(CheckSeverity.Warning, $"{missing} is in no export, so names used on it cannot be checked. Ask the user to export it if it matters.");
    }

    private static void CheckMember(Decl receiver, Lexeme member, Func<NavObjectType, int, ObjectSymbols?> symbols,
        Func<Decl, int, ObjectSymbols?> tableOf, SortedSet<string> unverifiable, Action<CheckSeverity, int, string> report)
    {
        string m = member.Text;
        if (receiver.Type.Equals("Record", StringComparison.OrdinalIgnoreCase))
        {
            if (tableOf(receiver, member.Line) is not { } table)
                return;
            if (table.Fields.Contains(m) || table.Procedures.ContainsKey(m) || CalLanguage.RecordMethods.Contains(m))
                return;
            report(CheckSeverity.Error, member.Line, $"{table.Label} has no field or function \"{m}\" (used on {receiver.Name}).");
            return;
        }

        NavObjectType type = NavObjectTypes.Parse(receiver.Type);
        if (type is not (NavObjectType.Codeunit or NavObjectType.Page or NavObjectType.Report) || receiver.TypeId is null)
            return; // Query columns and XMLport nodes are members too; not checked
        if (CalLanguage.ObjectMethods.Contains(m))
            return;
        ObjectSymbols? target = symbols(type, receiver.TypeId.Value);
        if (target is null)
        {
            unverifiable.Add($"{type} {receiver.TypeId}");
            return;
        }
        if (!target.Procedures.TryGetValue(m, out bool local))
            report(CheckSeverity.Error, member.Line, $"{target.Label} has no function \"{m}\" (used on {receiver.Name}).");
        else if (local)
            report(CheckSeverity.Error, member.Line, $"\"{m}\" is a LOCAL function of {target.Label} and cannot be called from outside.");
    }

    /// <summary>The name a '.' at <paramref name="dot"/> is applied to: "x." or "x[i]."; null for anything else.</summary>
    private static int? ReceiverOf(List<Lexeme> lex, int dot)
    {
        int i = dot - 1;
        if (i < 0)
            return null;
        if (lex[i].IsName)
            return i;
        if (!lex[i].Is(']'))
            return null;
        int depth = 0;
        for (; i >= 0; i--)
        {
            if (lex[i].Is(']'))
                depth++;
            else if (lex[i].Is('[') && --depth == 0)
                break;
        }
        return i >= 1 && lex[i - 1].IsName ? i - 1 : null;
    }

    private static void AddDeclarations(string text, Dictionary<string, Decl> into, HashSet<string> ambiguous)
    {
        foreach (Match m in DeclarationRegex().Matches(text))
        {
            string name = Unquote(m.Groups["name"].Value);
            string type = m.Groups["type"].Success ? m.Groups["type"].Value : "Option";
            if (into.TryGetValue(name, out Decl? existing) && !existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                ambiguous.Add(name); // e.g. two triggers of one control declare the same name differently
            into.TryAdd(name, new Decl(name, type, m.Groups["tid"].Success ? int.Parse(m.Groups["tid"].Value) : null));
        }
    }

    private static string Unquote(string s) => s.Length > 1 && s[0] == '"' ? s[1..^1] : s;

    /// <summary>Code of a procedure, an object-level trigger or the triggers of an element.</summary>
    internal sealed record CodeBody(CalNode Unit, List<(int Line, string Text)> Lines, bool Balanced);

    /// <summary>Every code body of the object: procedures, object triggers, field/control/action/data item triggers.</summary>
    internal static IEnumerable<CodeBody> Bodies(CalObject cal)
        => cal.Root.Descendants().Where(IsCodeUnit).Select(u => Body(cal, u)).Where(b => b.Lines.Count > 0);

    /// <summary>Procedures, object-level triggers and elements (fields, controls, actions, data items) can hold code.</summary>
    private static bool IsCodeUnit(CalNode n)
        => n.Kind is CalNodeKind.Procedure or CalNodeKind.Element
           || (n.Kind == CalNodeKind.Property && n.Children.Count == 0 && n.Name is { } name && name.StartsWith("On", StringComparison.Ordinal));

    /// <summary>The code lines of a unit from its BEGIN to the matching END (declarations and headers excluded).</summary>
    private static CodeBody Body(CalObject cal, CalNode unit)
    {
        var result = new List<(int, string)>();
        bool procedure = unit.Kind == CalNodeKind.Procedure;
        bool waitingBegin = procedure;
        bool inBody = false;
        int balance = 0;
        int braceDepth = 0;
        for (int i = unit.StartLine; i < unit.EndLine; i++)
        {
            string text = cal.Lines[i].Text;
            int col = 0;
            if (!inBody)
            {
                if (waitingBegin)
                {
                    string t = text.TrimStart();
                    if (!StartsWithWord(t, "BEGIN"))
                        continue;
                    col = text.Length - t.Length;
                }
                else
                {
                    Match m = TriggerRegex().Match(text);
                    if (!m.Success)
                        continue;
                    string rest = text[(m.Index + m.Length)..];
                    string t = rest.TrimStart();
                    if (StartsWithWord(t, "VAR"))
                    {
                        waitingBegin = true;
                        continue;
                    }
                    if (!StartsWithWord(t, "BEGIN"))
                        continue;
                    col = text.Length - t.Length;
                }
                inBody = true;
                waitingBegin = false;
                balance = 0;
            }

            string segment = text[col..];
            result.Add((i, segment));
            balance += Balance(segment, ref braceDepth);
            if (balance <= 0)
            {
                inBody = false;
                if (procedure)
                    break;
            }
        }
        return new CodeBody(unit, result, !inBody);
    }

    private static bool StartsWithWord(string text, string word)
        => text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
           && (text.Length == word.Length || !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));

    /// <summary>BEGIN/CASE minus END on one line, with brace comments carried across lines.</summary>
    private static int Balance(string line, ref int braceDepth)
    {
        int balance = 0;
        foreach ((Kind kind, string text) in Tokens(line, ref braceDepth))
        {
            if (kind != Kind.Ident)
                continue;
            if (text.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) || text.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                balance++;
            else if (text.Equals("END", StringComparison.OrdinalIgnoreCase))
                balance--;
        }
        return balance;
    }

    private static List<Lexeme> Lex(List<(int Line, string Text)> body)
    {
        var result = new List<Lexeme>();
        int braceDepth = 0;
        foreach ((int line, string text) in body)
            foreach ((Kind kind, string t) in Tokens(text, ref braceDepth))
                result.Add(new Lexeme(kind, t, line));
        return result;
    }

    /// <summary>Names, "quoted names" and punctuation of one line; strings, numbers and comments are skipped.</summary>
    private static List<(Kind, string)> Tokens(string line, ref int braceDepth)
    {
        var result = new List<(Kind, string)>();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (braceDepth > 0)
            {
                if (c == '{') braceDepth++;
                else if (c == '}') braceDepth--;
                continue;
            }
            switch (c)
            {
                case '{':
                    braceDepth++;
                    continue;
                case '/' when i + 1 < line.Length && line[i + 1] == '/':
                    return result;
                case '\'':
                {
                    int close = line.IndexOf('\'', i + 1);
                    while (close >= 0 && close + 1 < line.Length && line[close + 1] == '\'')
                        close = line.IndexOf('\'', close + 2);
                    result.Add((Kind.Other, "'"));
                    i = close < 0 ? line.Length : close;
                    continue;
                }
                case '"':
                {
                    int close = line.IndexOf('"', i + 1);
                    if (close < 0)
                        return result;
                    result.Add((Kind.Quoted, line[(i + 1)..close]));
                    i = close;
                    continue;
                }
            }
            if (char.IsLetter(c) || c == '_')
            {
                int end = i;
                while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_'))
                    end++;
                result.Add((Kind.Ident, line[i..end]));
                i = end - 1;
                continue;
            }
            if (char.IsDigit(c))
            {
                int end = i;
                while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '.' && end + 1 < line.Length && char.IsDigit(line[end + 1])))
                    end++;
                result.Add((Kind.Other, "0"));
                i = end - 1;
                continue;
            }
            if (c is '.' or ':' or '(' or ')' or '[' or ']' or ',' or ';' or '=')
                result.Add((Kind.Punct, c.ToString()));
            else if (!char.IsWhiteSpace(c))
                result.Add((Kind.Other, c.ToString()));
        }
        return result;
    }
}
