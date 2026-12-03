using System.Net;
using System.Text;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Merge;

/// <summary>Writes merge results (objects and report).</summary>
public static class MergeOutput
{
    private static readonly byte[] Crlf = "\r\n"u8.ToArray();

    /// <summary>Objects that are part of the result, ordered by type and id.</summary>
    public static IEnumerable<ObjectMerge> ResultObjects(MergeRun run)
        => run.Objects.Where(o => o.Result is not null).OrderBy(o => o.Type).ThenBy(o => o.Id);

    /// <summary>All result objects in one importable .txt. Returns the number of objects written.</summary>
    public static int WriteCombined(MergeRun run, string file, bool changedOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        int count = 0;
        using var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (ObjectMerge om in Select(run, changedOnly))
        {
            WriteBlock(fs, om.Result!);
            count++;
        }
        return count;
    }

    /// <summary>One &lt;Prefix&gt;&lt;Id&gt;.txt per object in per-type folders.</summary>
    public static int WritePerObject(MergeRun run, string directory, bool changedOnly = false)
    {
        int count = 0;
        foreach (ObjectMerge om in Select(run, changedOnly))
        {
            string dir = Path.Combine(directory, om.Type.ToString());
            Directory.CreateDirectory(dir);
            using var fs = new FileStream(Path.Combine(dir, $"{om.Type.Prefix()}{om.Id}.txt"), FileMode.Create, FileAccess.Write, FileShare.None);
            WriteBlock(fs, om.Result!);
            count++;
        }
        return count;
    }

    /// <summary>
    /// "Changed only" = everything that differs from the target database: what has to be
    /// imported into the target to get the merged state.
    /// </summary>
    private static IEnumerable<ObjectMerge> Select(MergeRun run, bool changedOnly)
        => ResultObjects(run).Where(o => !changedOnly || DiffersFromTarget(o));

    /// <summary>True when importing the result would change the target database's object.</summary>
    public static bool DiffersFromTarget(ObjectMerge om)
    {
        if (om.Result is null)
            return false;
        if (om.Target is null)
            return true;
        byte[] target = ObjectReader.ReadExportBytes(om.Target);
        return !Trim(target).SequenceEqual(Trim(om.Result));

        static ReadOnlySpan<byte> Trim(byte[] b)
        {
            int end = b.Length;
            while (end > 0 && (b[end - 1] == (byte)'\r' || b[end - 1] == (byte)'\n'))
                end--;
            return b.AsSpan(0, end);
        }
    }

    private static void WriteBlock(Stream s, byte[] bytes)
    {
        int end = bytes.Length;
        while (end > 0 && (bytes[end - 1] == (byte)'\r' || bytes[end - 1] == (byte)'\n'))
            end--;
        s.Write(bytes, 0, end);
        s.Write(Crlf);
        s.Write(Crlf);
    }

    /// <summary>Plain-text summary for logs and MCP.</summary>
    public static string Summary(MergeRun run)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Merge '{run.Project.Name}': {run.OtherSide} into {run.TargetSide}, {run.Objects.Count:N0} objects");
        foreach ((MergeOutcome outcome, int count) in run.Summary().Where(kv => kv.Value > 0))
            sb.AppendLine($"  {outcome,-11} {count:N0}");
        sb.AppendLine($"  Conflicts   {run.Conflicts.Count():N0} ({run.OpenConflicts:N0} open)");
        sb.AppendLine($"  Auto-merge rate (objects changed on both sides): {run.AutoMergeRate:P0}");
        int needs = run.Needs.Count();
        if (needs > 0)
            sb.AppendLine($"  Exports needed: {needs} object(s) — see the export request.");
        foreach (string w in run.Warnings)
            sb.AppendLine($"  ⚠ {w}");
        return sb.ToString();
    }

    /// <summary>Self-contained HTML report: summary, warnings, conflicts with their texts, merged and deleted objects.</summary>
    public static void WriteReport(MergeRun run, string file)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Merge report</title><style>
            :root{--bg:#f6f7f9;--fg:#1a2130;--muted:#5a6475;--card:#fff;--line:#dde1e9;--add:#1f6feb;--del:#b86414;--chg:#7c3aed;--accent:#c9860e}
            @media (prefers-color-scheme:dark){:root{--bg:#0c0f15;--fg:#e8edf4;--muted:#98a4b6;--card:#141922;--line:#242c39;--add:#58a6ff;--del:#e8903b;--chg:#a78bfa;--accent:#e4a84c}}
            body{background:var(--bg);color:var(--fg);font:14px/1.5 "Segoe UI",system-ui,sans-serif;margin:0;padding:24px 16px}
            main{max-width:1180px;margin:auto}h1{font-size:22px;margin:0 0 4px}h2{font-size:16px;margin:28px 0 10px}
            .muted{color:var(--muted)}.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px 16px;margin:10px 0}
            .tiles{display:flex;flex-wrap:wrap;gap:10px}.tile{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:10px 14px;min-width:110px}
            .tile b{display:block;font-size:20px}.warn{border-left:3px solid var(--accent)}
            table{border-collapse:collapse;width:100%}td,th{text-align:left;padding:4px 8px;border-bottom:1px solid var(--line);vertical-align:top}
            pre{font:12px/1.45 "Cascadia Mono",Consolas,monospace;overflow:auto;max-height:420px;margin:6px 0;background:var(--bg);padding:8px;border-radius:6px}
            .add{color:var(--add)}.del{color:var(--del)}.chg{color:var(--chg)}details summary{cursor:pointer}
            </style></head><body><main>
            """);
        sb.Append($"<h1>Merge report — {H(run.Project.Name)}</h1>");
        sb.Append($"<div class=muted>{H(run.OtherSide)} into {H(run.TargetSide)} · {DateTime.Now:yyyy-MM-dd HH:mm} · {run.Objects.Count:N0} objects</div>");
        if (run.Project.Goal.Length > 0)
            sb.Append($"<div class=card><b>Goal</b><br>{H(run.Project.Goal)}</div>");

        sb.Append("<div class=tiles>");
        foreach ((MergeOutcome outcome, int count) in run.Summary())
            sb.Append($"<div class=tile><b>{count:N0}</b>{outcome}</div>");
        sb.Append($"<div class=tile><b>{run.OpenConflicts:N0}</b>open conflicts</div>");
        sb.Append($"<div class=tile><b>{run.AutoMergeRate:P0}</b>auto-merged</div></div>");

        foreach (string w in run.Warnings)
            sb.Append($"<div class='card warn'>⚠ {H(w)}</div>");

        List<ExportRequest> requests = ExportRequests.Build(run);
        if (requests.Count > 0)
            sb.Append($"<h2>Exports needed</h2><div class='card warn'><pre>{H(ExportRequests.Format(run, requests))}</pre></div>");

        ImportCheckResult check = ImportCheck.Run(run);
        sb.Append($"<h2>Pre-import check</h2><div class=card><pre>{H(ImportCheck.Format(check))}</pre></div>");

        var conflicted = run.Objects.Where(o => o.Conflicts.Count > 0).ToList();
        sb.Append($"<h2>Conflicts ({run.Conflicts.Count():N0})</h2>");
        foreach (ObjectMerge om in conflicted)
        {
            sb.Append($"<div class=card><b>{H(om.Key)} {H(om.Name)}</b>");
            foreach (MergeConflict c in om.Conflicts)
            {
                string state = c.IsResolved ? $"resolved: {c.Resolution!.Kind}" : "open";
                sb.Append($"<details><summary><span class=chg>{c.Kind}</span> {H(c.Path.Length == 0 ? "(whole object)" : c.Path)} — {H(state)}</summary>");
                if (c.Path.Length > 0)
                {
                    sb.Append($"<div class=muted>Base → {H(run.TargetSide)}</div><pre>{H(LineDiff.Unified(c.BaseText ?? "", c.TargetText ?? ""))}</pre>");
                    sb.Append($"<div class=muted>Base → {H(run.OtherSide)}</div><pre>{H(LineDiff.Unified(c.BaseText ?? "", c.OtherText ?? ""))}</pre>");
                }
                sb.Append("</details>");
            }
            sb.Append("</div>");
        }

        sb.Append("<h2>Objects</h2><table><tr><th>Outcome</th><th>Object</th><th>Details</th></tr>");
        foreach (ObjectMerge om in run.Objects.Where(o => o.Outcome is not (MergeOutcome.Identical or MergeOutcome.FromTarget) || o.Notes.Count > 0))
        {
            string css = om.Outcome switch
            {
                MergeOutcome.Inserted or MergeOutcome.FromOther => "add",
                MergeOutcome.Deleted => "del",
                _ => "chg",
            };
            string details = string.Join("<br>", om.Notes.Select(H).Concat(om.MergedParts.Take(12).Select(p => "merged: " + H(p))));
            sb.Append($"<tr><td class={css}>{om.Outcome}</td><td>{H(om.Key)} {H(om.Name)}</td><td class=muted>{details}</td></tr>");
        }
        sb.Append("</table>");

        var deleted = run.Objects.Where(o => o.Outcome == MergeOutcome.Deleted).ToList();
        if (deleted.Count > 0)
            sb.Append($"<div class='card warn'>{deleted.Count} object(s) are deleted in the result. A text import cannot delete objects — delete them in the Object Designer.</div>");

        sb.Append("</main></body></html>");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
    }
}
