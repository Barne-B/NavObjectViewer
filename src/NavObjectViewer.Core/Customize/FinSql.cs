using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Customize;

/// <summary>One compile error as finsql (or C/SIDE) reports it: C/SIDE stops at the first error per object.</summary>
public sealed record CompileError(NavObjectType Type, int Id, string ObjectName, string Message, string? Token)
{
    public string Key => $"{Type} {Id}";
}

public sealed record FinSqlResult(string Step, bool Success, int ExitCode, string Log, IReadOnlyList<CompileError> Errors);

/// <summary>Parses finsql error logs ("[23462397] message ... -- Object: Codeunit 50990 Name") and pasted C/SIDE errors.</summary>
public static partial class CompileLog
{
    [GeneratedRegex(@"^\[(?<code>-?\d+)\]\s*", RegexOptions.Multiline)]
    private static partial Regex EntryStartRegex();

    [GeneratedRegex(@"--\s*Object:\s*(?<type>Table|Page|Report|Codeunit|XMLport|Query|MenuSuite)\s+(?<id>\d+)\s*(?<name>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ObjectRegex();

    [GeneratedRegex(@"\b(?<type>Table|Page|Report|Codeunit|XMLport|Query)\s+(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LooseObjectRegex();

    public static List<CompileError> Parse(string log)
    {
        var result = new List<CompileError>();
        MatchCollection starts = EntryStartRegex().Matches(log);
        for (int i = 0; i < starts.Count; i++)
        {
            int from = starts[i].Index + starts[i].Length;
            int to = i + 1 < starts.Count ? starts[i + 1].Index : log.Length;
            string entry = log[from..to].Trim();
            Match o = ObjectRegex().Match(entry);
            if (!o.Success)
                continue; // e.g. "The command completed successfully"
            string body = entry[..o.Index].Trim();
            result.Add(new CompileError(NavObjectTypes.Parse(o.Groups["type"].Value), int.Parse(o.Groups["id"].Value),
                o.Groups["name"].Value.Trim(), Clean(body), Token(body)));
        }
        return result;
    }

    /// <summary>Text the user copied from a C/SIDE error dialog: one error, the object only when it is named.</summary>
    public static CompileError? ParsePasted(string text, ObjectChange? fallback)
    {
        if (text.Trim().Length == 0)
            return null;
        List<CompileError> parsed = Parse(text);
        if (parsed.Count > 0)
            return parsed[0];
        Match o = LooseObjectRegex().Match(text);
        if (o.Success)
            return new CompileError(NavObjectTypes.Parse(o.Groups["type"].Value), int.Parse(o.Groups["id"].Value), string.Empty, Clean(text), Token(text));
        return fallback is null ? null : new CompileError(fallback.Type, fallback.Id, fallback.Name, Clean(text), Token(text));
    }

    /// <summary>C/SIDE puts the offending name on its own paragraph: "unknown variable.\n\nFooBar\n\nDefine ...".</summary>
    private static string? Token(string body)
    {
        string[] paragraphs = Lf(body).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return paragraphs.Length >= 3 && paragraphs[1].Length is > 0 and <= 120 && !paragraphs[1].Contains('\n') ? paragraphs[1] : null;
    }

    /// <summary>finsql separates paragraphs with "\r\r", pasted dialogs with "\r\n\r\n".</summary>
    private static string Lf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string Clean(string body)
        => Regex.Replace(Lf(body).Trim(), @"\n{2,}", "\n").Replace("\n", " ⏎ ");

    /// <summary>Errors with the lines of the change where the reported name occurs, for the AI and the user.</summary>
    public static string Format(IReadOnlyList<CompileError> errors, Func<NavObjectType, int, string?> currentText)
    {
        var sb = new StringBuilder();
        foreach (CompileError e in errors)
        {
            sb.AppendLine($"{e.Key} {e.ObjectName}: {e.Message}");
            if (e.Token is { } token && currentText(e.Type, e.Id) is { } text)
            {
                List<int> lines = TextEdits.FindToken(text, token);
                if (lines.Count > 0)
                {
                    sb.AppendLine($"  \"{token}\" occurs at line(s) {string.Join(", ", lines.Take(10))}:");
                    sb.Append(TextEdits.Excerpt(text, lines.Take(5), 1));
                }
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Imports and compiles objects in a local development database with finsql.exe (NAV 2013 - BC14).
/// Optional: customer databases are usually reachable only by remote desktop.
/// </summary>
public sealed class FinSql(string exePath, FinSqlTarget target)
{
    private static readonly string[] SearchRoots =
    [
        @"Microsoft Dynamics 365 Business Central",
        @"Microsoft Dynamics NAV",
    ];

    public string ExePath { get; } = exePath;

    /// <summary>The configured finsql.exe, else the newest one installed (RoleTailored Client folders).</summary>
    public static string? Locate(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured.Trim().Trim('"')) ? configured.Trim().Trim('"') : null;
        foreach (string pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            foreach (string root in SearchRoots)
            {
                string dir = Path.Combine(pf, root);
                if (!Directory.Exists(dir))
                    continue;
                string? found = Directory.EnumerateDirectories(dir)
                    .OrderByDescending(d => int.TryParse(Path.GetFileName(d), out int v) ? v : 0)
                    .Select(d => Path.Combine(d, "RoleTailored Client", "finsql.exe"))
                    .FirstOrDefault(File.Exists);
                if (found is not null)
                    return found;
            }
        return null;
    }

    public string ImportArguments(string file, string logFile)
        => $"command=importobjects, file=\"{file}\", {Connection()}, importaction=overwrite, {Sync()}, logfile=\"{logFile}\"";

    public string CompileArguments(NavObjectType type, IEnumerable<int> ids, string logFile)
        => $"command=compileobjects, {Connection()}, filter=\"Type={type};ID={ExportRequests.Compress(ids)}\", {Sync()}, logfile=\"{logFile}\"";

    public string ExportArguments(string filter, string file, string logFile)
        => $"command=exportobjects, file=\"{file}\", {Connection()}, filter=\"{filter}\", logfile=\"{logFile}\"";

    private string Connection()
    {
        var sb = new StringBuilder($"servername={target.Server.Trim()}, database=\"{target.Database.Trim()}\"");
        sb.Append(target.NtAuthentication ? ", ntauthentication=yes" : ", ntauthentication=no");
        return sb.ToString();
    }

    private string Sync()
    {
        string sync = string.IsNullOrWhiteSpace(target.SynchronizeSchemaChanges) ? "No" : target.SynchronizeSchemaChanges.Trim();
        var sb = new StringBuilder($"synchronizeschemachanges={sync.ToLowerInvariant()}");
        if (!sync.Equals("No", StringComparison.OrdinalIgnoreCase) && target.NavServerName.Trim().Length > 0)
        {
            sb.Append($", navservername={target.NavServerName.Trim()}");
            if (target.NavServerInstance.Trim().Length > 0)
                sb.Append($", navserverinstance={target.NavServerInstance.Trim()}");
            if (target.NavServerManagementPort is { } port)
                sb.Append($", navservermanagementport={port}");
        }
        return sb.ToString();
    }

    /// <summary>Import the file (CP850 text), then compile exactly the imported objects, type by type.</summary>
    public async Task<IReadOnlyList<FinSqlResult>> ImportAndCompileAsync(string file, IReadOnlyCollection<ObjectChange> objects, CancellationToken ct = default)
    {
        var results = new List<FinSqlResult>();
        string work = Path.Combine(Path.GetTempPath(), "NavObjectViewer", "finsql", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(work);

        FinSqlResult import = await RunAsync("Import", ImportArguments(file, Path.Combine(work, "import.log")), work, ct);
        results.Add(import);
        if (!import.Success)
            return results;

        foreach (var g in objects.GroupBy(o => o.Type).OrderBy(g => g.Key))
            results.Add(await RunAsync($"Compile {g.Key}", CompileArguments(g.Key, g.Select(o => o.Id), Path.Combine(work, $"compile-{g.Key}.log")), work, ct));
        return results;
    }

    /// <summary>Export a filter to a file (read-only; used to test the connection).</summary>
    public Task<FinSqlResult> ExportAsync(string filter, string file, CancellationToken ct = default)
    {
        string work = Path.Combine(Path.GetTempPath(), "NavObjectViewer", "finsql", "export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(work);
        return RunAsync("Export", ExportArguments(filter, file, Path.Combine(work, "export.log")), work, ct);
    }

    private async Task<FinSqlResult> RunAsync(string step, string arguments, string work, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ExePath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = work,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {ExePath}.");
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        var log = new StringBuilder();
        Match logFile = Regex.Match(arguments, "logfile=\"(?<f>[^\"]+)\"");
        if (logFile.Success && File.Exists(logFile.Groups["f"].Value))
            log.Append(File.ReadAllText(logFile.Groups["f"].Value, Encodings.Nav));
        foreach (string result in new[] { Path.Combine(work, "navcommandresult.txt"), Path.Combine(Path.GetDirectoryName(logFile.Groups["f"].Value) ?? work, "navcommandresult.txt") }.Distinct())
            if (File.Exists(result))
            {
                string text = File.ReadAllText(result, Encodings.Nav).Trim();
                if (!log.ToString().Contains(text, StringComparison.Ordinal))
                    log.AppendLine(text);
                File.Delete(result);
            }

        string all = log.ToString();
        List<CompileError> errors = CompileLog.Parse(all);
        bool success = process.ExitCode == 0 && errors.Count == 0 && !all.Contains("error", StringComparison.OrdinalIgnoreCase);
        return new FinSqlResult(step, success, process.ExitCode, all.Trim(), errors);
    }
}
