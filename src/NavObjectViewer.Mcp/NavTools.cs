using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using SourceRole = NavObjectViewer.Core.Projects.SourceRole;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Mcp;

/// <summary>
/// Tools over the open C/AL exports, the merge and the change set of a customize project.
/// Results are compact text sized for an LLM context: lists are paged, object text is returned
/// by part or line window, never whole multi-megabyte exports. Edits only ever land in the change
/// set, where a person reviews them.
/// </summary>
[McpServerToolType]
public sealed partial class NavTools
{
    private const int DefaultMaxChars = 20_000;
    private readonly FullTextSearch _search = new();
    private readonly Func<Workspace> _workspace;

    [ActivatorUtilitiesConstructor]
    public NavTools(Workspace workspace) : this(() => workspace)
    {
    }

    /// <summary>Tools over whatever workspace is current (the active window of the app, for an attached client).</summary>
    public NavTools(Func<Workspace> workspace) => _workspace = workspace;

    /// <summary>Who edits, as recorded in the change history ("MCP client", "AI chat").</summary>
    public string Actor { get; init; } = "MCP client";

    private Workspace workspace => _workspace();

    [McpServerTool(Name = "open_export", ReadOnly = true, Idempotent = true)]
    [Description("Index a C/AL text export (.txt) or a folder of exports and register it under an alias. Returns object counts per type.")]
    public string OpenExport(
        [Description("Absolute path of a .txt export or a folder of .txt exports.")] string path,
        [Description("Short alias used by the other tools; defaults to the file name.")] string? alias = null)
    {
        NotOwned("open exports");
        ExportSource s = Guard(() => workspace.Open(path, alias));
        return $"Opened '{s.Alias}': {s.Path}\n{Counts(s.Objects)}";
    }

    [McpServerTool(Name = "open_merge_project", ReadOnly = true, Idempotent = true)]
    [Description("Open a merge project (*.navmerge). Its sources become the aliases 'base', 'a' and 'b'. Returns the goal, direction, sources and rules.")]
    public string OpenMergeProject([Description("Absolute path of the .navmerge file.")] string path)
    {
        NotOwned("open projects");
        Guard(() => workspace.OpenProject(path));
        return DescribeProject();
    }

    [McpServerTool(Name = "list_sources", ReadOnly = true, Idempotent = true)]
    [Description("List the open sources (aliases) and the open merge project, if any.")]
    public string ListSources()
    {
        var sb = new StringBuilder();
        if (workspace.Project is not null)
            sb.AppendLine(DescribeProject()).AppendLine();
        if (workspace.Sources.Count == 0)
            return sb.Append("No sources open. Use open_export or open_merge_project.").ToString();
        foreach (ExportSource s in workspace.Sources)
            sb.AppendLine($"{s.Alias}: {s.Path} ({s.Objects.Count:N0} objects)");
        return sb.ToString();
    }

    [McpServerTool(Name = "list_objects", ReadOnly = true, Idempotent = true)]
    [Description("List objects of a source with optional filters. One line per object: type, id, name, version list, modified flag.")]
    public string ListObjects(
        [Description("Source alias.")] string source,
        [Description("Object type: Table, Page, Report, Codeunit, XMLport, Query, MenuSuite (or TAB, PAG, REP, COD, ...).")] string? type = null,
        [Description("Lowest object id.")] int? idFrom = null,
        [Description("Highest object id.")] int? idTo = null,
        [Description("Name filter: substring, or wildcard with * and ?.")] string? name = null,
        [Description("Substring the Version List must contain, e.g. 'CDO'.")] string? versionContains = null,
        [Description("Only objects with Modified=Yes.")] bool modifiedOnly = false,
        int offset = 0,
        int limit = 200)
    {
        ExportSource s = GetSource(source);
        NavObjectType? t = ParseTypeOrNull(type);
        var hits = s.Objects
            .Where(o => t is null || o.Type == t)
            .Where(o => (idFrom is null || o.Id >= idFrom) && (idTo is null || o.Id <= idTo))
            .Where(o => string.IsNullOrEmpty(name) || WildcardMatcher.IsMatch(o.Name, name))
            .Where(o => string.IsNullOrEmpty(versionContains) || o.VersionList.Contains(versionContains, StringComparison.OrdinalIgnoreCase))
            .Where(o => !modifiedOnly || o.Modified)
            .OrderBy(o => o.Type).ThenBy(o => o.Id)
            .ToList();

        var sb = new StringBuilder($"{hits.Count:N0} objects match");
        sb.AppendLine(Page(hits.Count, offset, limit));
        foreach (NavObject o in hits.Skip(offset).Take(limit))
            sb.AppendLine($"{o.Type} {o.Id} {o.Name} | {o.VersionList}{(o.Modified ? " | Modified" : "")}");
        return sb.ToString();
    }

    [McpServerTool(Name = "get_object_outline", ReadOnly = true, Idempotent = true)]
    [Description("Structure of one object without its code: sections with line ranges, properties, fields (number and name), controls/actions/elements by id, and every procedure signature with its line range. Use this before reading text.")]
    public string GetObjectOutline([Description("Source alias; 'work' in a customize project = the database with all changes applied.")] string source,
        [Description("Object type, e.g. Table or TAB.")] string type, int id)
    {
        Loaded o = Load(source, type, id);
        CalObject cal = o.Cal;
        var sb = new StringBuilder();
        sb.AppendLine($"{o.Type} {o.Id} {o.Name} — source '{o.Alias}', {cal.Lines.Count} lines, Version List={o.VersionList}{o.Note}");
        foreach (CalNode section in cal.Root.Children.Where(c => c.Kind == CalNodeKind.Section))
            Outline(cal, section, sb, 0);
        return sb.ToString();
    }

    [McpServerTool(Name = "get_object_text", ReadOnly = true, Idempotent = true)]
    [Description("Text of an object, or of one part of it, with line numbers. 'part' is the key chain from the outline, e.g. [\"FIELDS\",\"10\"], [\"CODE\",\"PostLines@12\"], [\"PROPERTIES\",\"ActionList\",\"6175271\"]. Large texts are windowed with startLine/maxLines.")]
    public string GetObjectText(
        string source,
        string type,
        int id,
        [Description("Key chain of the part to return; omit for the whole object.")] string[]? part = null,
        [Description("First line (1-based, object line numbers).")] int startLine = 1,
        int maxLines = 400)
    {
        Loaded o = Load(source, type, id);
        CalObject cal = o.Cal;
        CalNode node = cal.Root;
        if (part is { Length: > 0 })
            node = cal.Find(part) ?? throw new McpException(
                $"{o.Type} {o.Id} has no part '{string.Join(" > ", part)}'. Use get_object_outline to see the keys.");

        if (node.Kind == CalNodeKind.Raw && node.Length > DefaultMaxChars)
            return $"{node.Path}: {node.Length:N0} bytes of layout data (RDLC/Word), not shown.";

        return Numbered(cal, node.StartLine, node.EndLine, startLine, maxLines);
    }

    [McpServerTool(Name = "get_procedure", ReadOnly = true, Idempotent = true)]
    [Description("Full text of one procedure or event subscriber with line numbers, found by name (case-insensitive) or Name@Id.")]
    public string GetProcedure(string source, string type, int id, [Description("Procedure name, e.g. 'PostLines' or 'PostLines@12'.")] string name)
    {
        Loaded o = Load(source, type, id);
        CalObject cal = o.Cal;
        CalNode? code = cal.Section("CODE");
        List<CalNode> procs = code?.Children.Where(c => c.Kind == CalNodeKind.Procedure).ToList() ?? [];
        CalNode? proc = procs.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? procs.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (proc is null)
            throw new McpException($"{o.Type} {o.Id} has no procedure '{name}'. Procedures: {string.Join(", ", procs.Select(p => p.Key))}");
        return Numbered(cal, proc.StartLine, proc.EndLine, 1, int.MaxValue);
    }

    [McpServerTool(Name = "search_code", ReadOnly = true, Idempotent = true)]
    [Description("Full-text search inside object bodies of a source. Returns matching objects with match count and up to 'linesPerObject' matching lines each.")]
    public string SearchCode(
        string source,
        string query,
        bool regex = false,
        bool ignoreCase = true,
        string? type = null,
        int? idFrom = null,
        int? idTo = null,
        int maxObjects = 50,
        int linesPerObject = 5)
    {
        ExportSource s = GetSource(source);
        NavObjectType? t = ParseTypeOrNull(type);
        var scope = s.Objects.Where(o => (t is null || o.Type == t)
                                         && (idFrom is null || o.Id >= idFrom) && (idTo is null || o.Id <= idTo)).ToList();
        List<ObjectHit> hits = _search.SearchObjects(scope, query, ignoreCase, regex);

        var sb = new StringBuilder($"{hits.Sum(h => (long)h.Count):N0} matches in {hits.Count:N0} objects (searched {scope.Count:N0})");
        sb.AppendLine(hits.Count > maxObjects ? $"; showing first {maxObjects}" : string.Empty);
        foreach (ObjectHit h in hits.Take(maxObjects))
        {
            sb.AppendLine($"{h.Object.Type} {h.Object.Id} {h.Object.Name} — {h.Count} match(es)");
            foreach (SearchMatch m in _search.MatchesInObject(h.Object, query, ignoreCase, regex).Take(linesPerObject))
                sb.AppendLine($"  {m.Line,5}: {m.Text.Trim()}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "compare_sources", ReadOnly = true, Idempotent = true)]
    [Description("Compare two sources object by object (matched by type + id). Status: Identical, MetadataOnly (only Date/Time/Version List/whitespace), Changed, OnlyLeft, OnlyRight. Returns counts and the paged list.")]
    public string CompareSources(
        [Description("Left source alias, e.g. 'base'.")] string left,
        [Description("Right source alias, e.g. 'b'.")] string right,
        [Description("Comma-separated statuses to list; default 'Changed,OnlyLeft,OnlyRight'.")] string? statuses = null,
        string? type = null,
        int offset = 0,
        int limit = 200)
    {
        ExportSource l = GetSource(left);
        ExportSource r = GetSource(right);
        List<ObjectComparison> all = ProjectComparer.Compare(l.Objects, r.Objects);
        HashSet<CompareStatus> wanted = ParseStatuses(statuses);
        NavObjectType? t = ParseTypeOrNull(type);

        var sb = new StringBuilder($"{left} ↔ {right}: ");
        sb.AppendLine(string.Join(", ", all.GroupBy(c => c.Status).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count():N0}")));

        var list = all.Where(c => wanted.Contains(c.Status) && (t is null || c.Type == t)).ToList();
        sb.AppendLine($"Listing {string.Join(",", wanted)}: {list.Count:N0}{Page(list.Count, offset, limit)}");
        foreach (ObjectComparison c in list.Skip(offset).Take(limit))
        {
            string extra = c.IsRenamed ? $" (renamed from '{c.Left!.Name}')" : string.Empty;
            if (c.HasDuplicates)
                extra += " (duplicate id in a source)";
            sb.AppendLine($"{c.Status,-12} {c.Type} {c.Id} {c.Name}{extra}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "diff_object", ReadOnly = true, Idempotent = true)]
    [Description("Semantic diff of one object between two sources: lists added/removed/changed parts (fields, controls, actions, procedures, properties) with a unified line diff for each. Date/Time/Modified are ignored.")]
    public string DiffObject(string left, string right, string type, int id, int context = 2, int maxChars = DefaultMaxChars)
    {
        NavObjectType t = ParseType(type);
        ExportSource l = GetSource(left);
        ExportSource r = GetSource(right);
        NavObject? lo = l.Find(t, id);
        NavObject? ro = r.Find(t, id);
        if (lo is null || ro is null)
            return $"{t} {id} exists only in '{(lo is null ? right : left)}' — nothing to diff. Use get_object_outline on that source.";

        ObjectDiff diff = SemanticDiff.Compare(l.Parse(lo), r.Parse(ro));
        if (!diff.HasChanges)
            return $"{t} {id} {ro.Name}: no differences (besides Date/Time/Modified).";

        List<NodeDiff> changes = diff.Changes.ToList();
        var sb = new StringBuilder($"{t} {id} {ro.Name}: {changes.Count} change(s) {left} → {right}\n");
        foreach (NodeDiff d in changes)
            sb.AppendLine($"  {d.Kind,-8} {d.Path}");
        sb.AppendLine();

        foreach (NodeDiff d in changes)
        {
            sb.AppendLine($"=== {d.Kind} {d.Path}");
            sb.Append(d.Kind switch
            {
                DiffKind.Added => Prefixed('+', diff.RightText(d)),
                DiffKind.Removed => Prefixed('-', diff.LeftText(d)),
                _ => LineDiff.Unified(diff.LeftText(d), diff.RightText(d), context),
            });
            if (sb.Length > maxChars)
            {
                sb.Length = maxChars;
                sb.Append($"\n[truncated at {maxChars:N0} chars — use get_object_text for single parts]");
                break;
            }
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "merge_project", ReadOnly = true, Idempotent = true)]
    [Description("Run the deterministic three-way merge of the open merge project (base / a / b, direction from the project). Nothing is written. Returns outcome counts, warnings and the objects with conflicts.")]
    public string MergeProjectTool(int maxObjects = 100)
    {
        if (workspace.Project is null)
            throw new McpException("No merge project is open. Use open_merge_project first.");
        if (workspace.OwnedByApp)
            return workspace.LastMerge is { } shown
                ? "The app runs the merge. Its current result:\n" + MergeOutput.Summary(shown)
                : throw new McpException("The app runs the merge; ask the user to run it in the merge window.");
        MergeRun run = Guard(() => ProjectMerger.Run(workspace));
        workspace.LastMerge = run;

        var sb = new StringBuilder(MergeOutput.Summary(run));
        var conflicted = run.Objects.Where(o => o.Conflicts.Count > 0).ToList();
        sb.AppendLine($"Objects with conflicts: {conflicted.Count}{(conflicted.Count > maxObjects ? $" (first {maxObjects})" : "")}");
        foreach (ObjectMerge om in conflicted.Take(maxObjects))
            sb.AppendLine($"  {om.Key} {om.Name}: " + string.Join(", ", om.Conflicts.Select(c => $"{c.Kind} {(c.Path.Length == 0 ? "(object)" : c.Path)}")));
        return sb.ToString();
    }

    [McpServerTool(Name = "list_merge_objects", ReadOnly = true, Idempotent = true)]
    [Description("List objects of the last merge by outcome: Identical, FromTarget, FromOther, Merged, Inserted, Deleted, Conflict. Includes merged parts and notes.")]
    public string ListMergeObjects([Description("Comma-separated outcomes; default all except Identical and FromTarget.")] string? outcomes = null,
        int offset = 0, int limit = 200)
    {
        MergeRun run = LastMerge();
        HashSet<MergeOutcome> wanted = string.IsNullOrWhiteSpace(outcomes)
            ? Enum.GetValues<MergeOutcome>().Except([MergeOutcome.Identical, MergeOutcome.FromTarget]).ToHashSet()
            : outcomes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(o => Enum.TryParse(o, true, out MergeOutcome x) ? x : throw new McpException($"Unknown outcome '{o}'.")).ToHashSet();
        var list = run.Objects.Where(o => wanted.Contains(o.Outcome)).ToList();
        var sb = new StringBuilder($"{list.Count:N0} objects{Page(list.Count, offset, limit)}\n");
        foreach (ObjectMerge om in list.Skip(offset).Take(limit))
        {
            sb.AppendLine($"{om.Outcome,-10} {om.Key} {om.Name}");
            foreach (string part in om.MergedParts.Take(8))
                sb.AppendLine($"    merged: {part}");
            foreach (string note in om.Notes)
                sb.AppendLine($"    note: {note}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "get_merge_conflicts", ReadOnly = true, Idempotent = true)]
    [Description("The conflicts of one object in the last merge: for each, the kind, the part path, and what the target and the other side changed relative to the base (unified diffs).")]
    public string GetMergeConflicts(string type, int id, int maxChars = DefaultMaxChars)
    {
        MergeRun run = LastMerge();
        ObjectMerge om = run.Find(ParseType(type), id) ?? throw new McpException($"{type} {id} is not part of the merge.");
        if (om.Conflicts.Count == 0)
            return $"{om.Key} {om.Name}: no conflicts ({om.Outcome}).";

        var sb = new StringBuilder($"{om.Key} {om.Name}: {om.Conflicts.Count} conflict(s); target = {run.TargetSide}, other = {run.OtherSide}\n");
        for (int i = 0; i < om.Conflicts.Count; i++)
        {
            MergeConflict c = om.Conflicts[i];
            sb.AppendLine($"=== #{i + 1} {c.Kind} {(c.Path.Length == 0 ? "(whole object)" : c.Path)} — {(c.IsResolved ? "resolved: " + c.Resolution!.Kind : "open")}");
            sb.AppendLine($"--- base → {run.TargetSide} (target)");
            sb.Append(c.BaseText is null ? Prefixed('+', c.TargetText ?? "") : LineDiff.Unified(c.BaseText, c.TargetText ?? ""));
            sb.AppendLine($"--- base → {run.OtherSide} (other)");
            sb.Append(c.BaseText is null ? Prefixed('+', c.OtherText ?? "") : LineDiff.Unified(c.BaseText, c.OtherText ?? ""));
            if (sb.Length > maxChars)
            {
                sb.Length = maxChars;
                sb.Append("\n[truncated]");
                break;
            }
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "get_export_requests", ReadOnly = true, Idempotent = true)]
    [Description("Objects the merge cannot decide because a partial export lacks them, grouped by source, with Object Designer ID filters and finsql lines. Ask the user to export exactly these objects from the named database (they usually work over remote desktop) and give you the file path; then call add_export.")]
    public string GetExportRequests()
    {
        MergeRun run = LastMerge();
        return ExportRequests.Format(run, ExportRequests.Build(run));
    }

    [McpServerTool(Name = "add_export", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("Add an export file the user provided to a source of the open merge project (base, a or b). Saves the project file (no object code is changed), reloads the source and reruns the merge. Returns the new merge summary.")]
    public string AddExport(
        [Description("Source role: base, a or b.")] string role,
        [Description("Absolute path of the .txt export the user created.")] string path)
    {
        if (workspace.Project is null)
            throw new McpException("No merge project is open. Use open_merge_project first.");
        NotOwned("add exports (\"Add export\" in the project window)");
        if (!Enum.TryParse(role, true, out SourceRole r))
            throw new McpException($"Unknown role '{role}'. Use base, a or b.");
        ExportSource s = Guard(() => workspace.AddExport(r, path));
        MergeRun run = Guard(() => ProjectMerger.Run(workspace));
        workspace.LastMerge = run;
        int open = run.Needs.Count();
        return $"Added {path} to {r} ({s.Objects.Count:N0} objects from {s.Paths.Count} file(s)).\n" + MergeOutput.Summary(run)
               + (open > 0 ? $"Still needed: {open} object(s) — call get_export_requests." : "No more exports needed.");
    }

    [McpServerTool(Name = "check_import", ReadOnly = true, Idempotent = true)]
    [Description("Pre-import check of the last merge result (there is usually no database to compile against): open conflicts, missing exports, parse errors, unbalanced BEGIN/END, duplicate objects, references to objects in no export, plus import and compile steps with ID filters for exactly the changed objects.")]
    public string CheckImport()
        => ImportCheck.Format(ImportCheck.Run(LastMerge()));

    [McpServerTool(Name = "propose_resolution", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("Propose a resolution for one conflict of the last merge. The proposal is checked (the merged object must parse, CP850 must store it, BEGIN/END must balance, it must not name variables, fields, functions or objects that exist in no version) and, if it passes, stored in the project for the user to accept or reject in the app. Nothing is applied. Kinds: TakeTarget, TakeOther, TargetThenOther, OtherThenTarget, Delete, Manual (give the complete merged text of the part, same format as the conflict texts), RenumberOther (give the new number).")]
    public string ProposeResolution(
        [Description("Object type, e.g. Codeunit.")] string type,
        int id,
        [Description("Conflict number as listed by get_merge_conflicts (1-based).")] int conflict,
        [Description("TakeTarget, TakeOther, TargetThenOther, OtherThenTarget, Delete, Manual or RenumberOther.")] string resolution,
        [Description("Why this resolution keeps both sides' intent; shown to the user.")] string explanation,
        [Description("0..1, how sure you are.")] double confidence,
        [Description("Manual: the complete merged text of the part. RenumberOther: the new number.")] string? text = null)
    {
        MergeRun run = LastMerge();
        ObjectMerge om = run.Find(ParseType(type), id) ?? throw new McpException($"{type} {id} is not part of the merge.");
        if (conflict < 1 || conflict > om.Conflicts.Count)
            throw new McpException($"{om.Key} has {om.Conflicts.Count} conflict(s).");
        if (!Enum.TryParse(resolution, true, out Resolution kind) || kind == Resolution.Unresolved)
            throw new McpException($"Unknown resolution '{resolution}'.");

        MergeConflict c = om.Conflicts[conflict - 1];
        var proposal = new ConflictProposal(c.Hash, new ConflictResolution(kind, text), explanation,
            Math.Clamp(confidence, 0, 1), Actor, DateTime.Now);
        Workspace ws = workspace;
        ConflictProposal result = Guard(() => ws.Invoke(() =>
        {
            ConflictProposal r = ProjectMerger.Propose(run, om, c, proposal);
            if (r.Check!.IsValid && ws.Project?.FilePath is { } file)
                ws.Project.Save(file);
            ws.NotifyProposalsChanged();
            return r;
        }));
        return result.Check!.IsValid
            ? $"Proposal stored for {om.Key} conflict #{conflict}; the user accepts or rejects it in the merge window.\n{result.Check.Format()}"
            : $"Proposal rejected — fix it and propose again:\n{result.Check.Format()}";
    }

    private MergeRun LastMerge() => workspace.LastMerge ?? throw new McpException("No merge has run yet. Call merge_project first.");

    // ---- helpers ------------------------------------------------------------

    /// <summary>Tool errors must be McpExceptions, otherwise the SDK hides the message from the client.</summary>
    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException
                                       or ArgumentException or System.Text.Json.JsonException or ChangeException
                                       or InvalidDataException or InvalidOperationException)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private ExportSource GetSource(string alias) => Guard(() => workspace.Get(alias));

    private sealed record Loaded(string Alias, NavObjectType Type, int Id, string Name, string VersionList, string Note, CalObject Cal);

    [GeneratedRegex(@"^\s*Version List=(?<v>[^;\r\n]*);", RegexOptions.Multiline)]
    private static partial Regex VersionListRegex();

    /// <summary>An object of a source; "work" is the database of a customize project with all its changes applied.</summary>
    private Loaded Load(string source, string type, int id)
    {
        NavObjectType t = ParseType(type);
        if (source.Trim().Equals(ChangeSession.WorkAlias, StringComparison.OrdinalIgnoreCase))
        {
            ChangeSession changes = workspace.Changes;
            if (!changes.IsActive)
                throw new McpException("'work' exists only in a customize project: the database export with all changes applied.");
            string text = Guard(() => changes.CurrentText(t, id));
            CalObject cal = TextEdits.Parse(text);
            ObjectChange? c = changes.Find(t, id);
            string note = c is null ? ", unchanged" : $", {(c.IsNew ? "new object, " : "")}{c.Status.ToString().ToLowerInvariant()} change";
            return new Loaded(ChangeSession.WorkAlias, t, id, cal.Name, VersionListRegex().Match(text).Groups["v"].Value, note, cal);
        }
        ExportSource s = GetSource(source);
        NavObject o = s.Find(t, id) ?? throw new McpException($"'{source}' has no {t} {id}.");
        return new Loaded(s.Alias, o.Type, o.Id, o.Name, o.VersionList, o.Modified ? ", Modified" : "", s.Parse(o));
    }

    private void NotOwned(string what)
    {
        if (workspace.OwnedByApp)
            throw new McpException($"The app window owns this project: ask the user to {what} in the app.");
    }

    private string DescribeProject()
    {
        MergeProject p = workspace.Project!;
        var sb = new StringBuilder();
        if (p.Kind == ProjectKind.Customize)
        {
            sb.AppendLine($"Customize project '{p.Name}' ({p.FilePath})");
            sb.AppendLine($"The database export is source 'b'; 'work' = 'b' with the {p.Changes.Count} change(s) applied. Edit with edit_object, replace_part, insert_part, create_object.");
        }
        else
        {
            sb.AppendLine($"Merge project '{p.Name}' ({p.FilePath})");
            sb.AppendLine($"Direction: {(p.Direction == MergeDirection.AIntoB ? "bring A into B" : "bring B into A")}");
        }
        if (!string.IsNullOrWhiteSpace(p.Goal))
            sb.AppendLine($"Goal: {p.Goal}");
        foreach (ProjectSource s in p.Sources)
            sb.AppendLine($"  {Workspace.AliasOf(s.Role)} = {s.Label} ({p.ResolvePath(s)})");
        ProjectRules r = p.Rules;
        if (r.IdRangesA.Count > 0) sb.AppendLine($"ID ranges A: {string.Join(", ", r.IdRangesA)}");
        if (r.IdRangesB.Count > 0) sb.AppendLine($"ID ranges B: {string.Join(", ", r.IdRangesB)}");
        if (r.ModificationMarker.Length > 0) sb.AppendLine($"Modification marker: {r.ModificationMarker}");
        if (r.VersionTag.Length > 0) sb.AppendLine($"Version List tag: {r.VersionTag}");
        if (r.ProtectedObjects.Count > 0) sb.AppendLine($"Protected objects: {string.Join(", ", r.ProtectedObjects)}");
        return sb.ToString().TrimEnd();
    }

    private static void Outline(CalObject cal, CalNode node, StringBuilder sb, int depth)
    {
        string pad = new(' ', depth * 2);
        List<CalNode> parts = node.Children.Where(c => c.Kind != CalNodeKind.Trivia).ToList();
        sb.Append($"{pad}{node.Key}  [lines {node.StartLine + 1}-{node.EndLine}]");

        if (parts.Count == 0)
        {
            sb.AppendLine();
            return;
        }

        if (parts.All(p => p.Kind == CalNodeKind.Element))
        {
            sb.AppendLine($": {parts.Count} entries");
            sb.AppendLine(pad + "  " + string.Join(", ", parts.Select(p => p.Name is null ? p.Key : $"{p.Key} {p.Name}")));
            return;
        }

        // Plain properties on one line; multi-line ones (triggers, CaptionML) show their range.
        var simple = parts.Where(p => p.Kind == CalNodeKind.Property && !p.Children.Any(c => c.Kind == CalNodeKind.Element)).ToList();
        if (simple.Count > 0)
            sb.Append(": ").Append(string.Join(", ", simple.Select(p =>
                p.EndLine - p.StartLine > 1 ? $"{p.Key} ({p.StartLine + 1}-{p.EndLine})" : p.Key)));
        sb.AppendLine();

        foreach (CalNode p in parts.Except(simple))
        {
            switch (p.Kind)
            {
                case CalNodeKind.Section:
                case CalNodeKind.Property:
                    Outline(cal, p, sb, depth + 1);
                    break;
                case CalNodeKind.Procedure:
                    string signature = cal.Lines.Skip(p.StartLine).Take(p.EndLine - p.StartLine)
                        .Select(l => l.Text.Trim())
                        .FirstOrDefault(t => !t.StartsWith('[')) ?? p.Key;
                    sb.AppendLine($"{pad}  {signature}  [lines {p.StartLine + 1}-{p.EndLine}]");
                    break;
                default:
                    sb.AppendLine($"{pad}  {p.Key}  [lines {p.StartLine + 1}-{p.EndLine}]");
                    break;
            }
        }
    }

    private static string Numbered(CalObject cal, int from, int to, int startLine, int maxLines)
    {
        int first = Math.Clamp(startLine - 1, from, Math.Max(from, to - 1));
        int last = (int)Math.Min(to, (long)first + Math.Max(1, maxLines));
        var sb = new StringBuilder();
        for (int i = first; i < last; i++)
            sb.Append($"{i + 1,5}: ").AppendLine(cal.Lines[i].Text);
        if (last < to)
            sb.AppendLine($"[{to - last} more lines — call again with startLine={last + 1}]");
        return sb.ToString();
    }

    private static string Prefixed(char mark, string text)
    {
        var sb = new StringBuilder();
        foreach (string line in text.Split('\n'))
        {
            string l = line.TrimEnd('\r');
            if (l.Trim().Length > 0)
                sb.Append(mark).Append(' ').AppendLine(l);
        }
        return sb.ToString();
    }

    private static string Counts(IEnumerable<NavObject> objects)
        => string.Join(", ", objects.GroupBy(o => o.Type).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count():N0}"));

    private static string Page(int total, int offset, int limit)
        => total > offset + limit ? $" (showing {offset + 1}-{offset + limit}; next offset {offset + limit})" : string.Empty;

    private static NavObjectType ParseType(string type)
    {
        NavObjectType t = NavObjectTypes.ParseLoose(type);
        return t != NavObjectType.Unknown ? t : throw new McpException($"Unknown object type '{type}'.");
    }

    private static NavObjectType? ParseTypeOrNull(string? type) => string.IsNullOrWhiteSpace(type) ? null : ParseType(type);

    private static HashSet<CompareStatus> ParseStatuses(string? statuses)
    {
        if (string.IsNullOrWhiteSpace(statuses))
            return [CompareStatus.Changed, CompareStatus.OnlyLeft, CompareStatus.OnlyRight];
        return statuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Enum.TryParse(s, true, out CompareStatus st) ? st : throw new McpException($"Unknown status '{s}'."))
            .ToHashSet();
    }
}
