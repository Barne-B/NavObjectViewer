using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Customize;

/// <summary>Writes accepted changes as importable C/AL text (CP850) with Modified, Date, Time and Version List set.</summary>
public static partial class ChangeOutput
{
    [GeneratedRegex(@"^(?<pad> +)Date=(?<v>[^;]*);", RegexOptions.Multiline)]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"^(?<pad> +)Time=(?<v>[^;]*);", RegexOptions.Multiline)]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"^(?<pad> +)Modified=(?<v>[^;]*);\r\n", RegexOptions.Multiline)]
    private static partial Regex ModifiedRegex();

    [GeneratedRegex(@"^(?<pad> +)Version List=(?<v>[^;\r\n]*);", RegexOptions.Multiline)]
    private static partial Regex VersionListRegex();

    [GeneratedRegex(@"^  OBJECT-PROPERTIES\r\n  \{\r\n", RegexOptions.Multiline)]
    private static partial Regex ObjectPropertiesRegex();

    /// <summary>The changes that go into an import: accepted ones by default.</summary>
    public static List<ObjectChange> Select(IEnumerable<ObjectChange> changes, bool includePending = false)
        => changes.Where(c => includePending || c.AcceptedText is not null)
            .OrderBy(c => c.Type).ThenBy(c => c.Id).ToList();

    /// <summary>The text that is imported: accepted text (or the pending one), stamped like C/SIDE does when saving.</summary>
    public static string Prepare(ObjectChange change, ProjectRules rules, DateTime now, bool includePending = false)
    {
        string text = (includePending ? change.Text : change.AcceptedText ?? change.Text).Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (!ObjectPropertiesRegex().IsMatch(text))
            return text;

        Match date = DateRegex().Match(text);
        string dateValue = date.Success && date.Groups["v"].Value.Contains('/')
            ? now.ToString("MM/dd/yy", CultureInfo.InvariantCulture)
            : now.ToString("dd.MM.yy", CultureInfo.InvariantCulture);
        string timeValue = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        text = date.Success
            ? DateRegex().Replace(text, m => $"{m.Groups["pad"].Value}Date={dateValue};", 1)
            : ObjectPropertiesRegex().Replace(text, m => $"{m.Value}    Date={dateValue};\r\n", 1);
        text = TimeRegex().IsMatch(text)
            ? TimeRegex().Replace(text, m => $"{m.Groups["pad"].Value}Time={timeValue};", 1)
            : DateRegex().Replace(text, m => $"{m.Value}\r\n{m.Groups["pad"].Value}Time={timeValue};", 1);
        text = ModifiedRegex().IsMatch(text)
            ? ModifiedRegex().Replace(text, m => $"{m.Groups["pad"].Value}Modified=Yes;\r\n", 1)
            : TimeRegex().Replace(text, m => $"{m.Value}\r\n{m.Groups["pad"].Value}Modified=Yes;", 1);

        string tag = rules.VersionTag.Trim();
        if (tag.Length > 0)
        {
            Match vl = VersionListRegex().Match(text);
            if (vl.Success)
            {
                string list = vl.Groups["v"].Value.Trim();
                bool present = list.Split(',').Any(t => t.Trim().Equals(tag, StringComparison.OrdinalIgnoreCase));
                if (!present)
                    text = VersionListRegex().Replace(text, m => $"{m.Groups["pad"].Value}Version List={(list.Length == 0 ? tag : list + "," + tag)};", 1);
            }
            else
                text = ModifiedRegex().Replace(text, m => $"{m.Value}{m.Groups["pad"].Value}Version List={tag};\r\n", 1);
        }
        return text;
    }

    /// <summary>All selected changes in one importable file. Returns the number of objects.</summary>
    public static int WriteCombined(IEnumerable<ObjectChange> changes, string file, ProjectRules rules, DateTime now, bool includePending = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var sb = new StringBuilder();
        int n = 0;
        foreach (ObjectChange c in Select(changes, includePending))
        {
            sb.Append(Prepare(c, rules, now, includePending).TrimEnd('\r', '\n')).Append("\r\n\r\n");
            n++;
        }
        File.WriteAllBytes(file, Encodings.NavStrict.GetBytes(sb.ToString()));
        return n;
    }

    /// <summary>One &lt;Prefix&gt;&lt;Id&gt;.txt per object in per-type folders.</summary>
    public static int WritePerObject(IEnumerable<ObjectChange> changes, string directory, ProjectRules rules, DateTime now, bool includePending = false)
    {
        int n = 0;
        foreach (ObjectChange c in Select(changes, includePending))
        {
            string dir = Path.Combine(directory, c.Type.ToString());
            Directory.CreateDirectory(dir);
            string text = Prepare(c, rules, now, includePending).TrimEnd('\r', '\n') + "\r\n\r\n";
            File.WriteAllBytes(Path.Combine(dir, $"{c.Type.Prefix()}{c.Id}.txt"), Encodings.NavStrict.GetBytes(text));
            n++;
        }
        return n;
    }

    /// <summary>How to import the file by hand (over remote desktop) with Object Designer filters.</summary>
    public static string Instructions(IReadOnlyCollection<ObjectChange> changes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Import into the customer database ({changes.Count} object(s)):");
        sb.AppendLine("  1. Back up the objects first: Object Designer → filter below → File → Export (.fob).");
        sb.AppendLine("  2. File → Import → the exported .txt. In the Import Worksheet choose Replace for existing objects.");
        sb.AppendLine("  3. Compile with the same filters: select all → Tools → Compile (F11). Paste any error into the assistant.");
        foreach (var g in changes.GroupBy(c => c.Type).OrderBy(g => g.Key))
            sb.AppendLine($"     {g.Key,-9} ID filter: {ExportRequests.Compress(g.Select(c => c.Id))}");
        if (changes.Any(c => c.Type == NavObjectType.Table))
            sb.AppendLine("  Tables: the import synchronizes the schema; check the NAV server's schema sync if fields were removed or changed.");
        return sb.ToString();
    }
}
