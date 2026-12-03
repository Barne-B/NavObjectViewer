using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Mcp;

/// <summary>
/// Customize projects: every edit becomes a change of the whole object, checked at once and
/// shown to the user, who accepts or rejects it. The database export is never modified.
/// </summary>
public sealed partial class NavTools
{
    /// <summary>Tools that edit the change set of a customize project.</summary>
    public static readonly string[] CustomizeTools =
    [
        "get_changes", "get_change", "edit_object", "replace_part", "insert_part", "create_object",
        "revert_change", "get_free_ids", "check_changes", "get_compile_errors",
    ];

    private const string EditNote = "Edits land in the change set; the user reviews and accepts them in the customize window. Read the result with source 'work'.";

    [McpServerTool(Name = "get_changes", ReadOnly = true, Idempotent = true)]
    [Description("The change set of the open customize project: each changed or new object with its review status (Pending/Accepted), check result and edit history.")]
    public string GetChanges()
    {
        ChangeSession changes = Session();
        IReadOnlyList<ObjectChange> list = changes.Changes;
        if (list.Count == 0)
            return "No changes yet. " + EditNote;
        var sb = new StringBuilder($"{list.Count} change(s): {list.Count(c => c.Status == ChangeStatus.Pending)} pending, {list.Count(c => c.Status == ChangeStatus.Accepted)} accepted\n");
        foreach (ObjectChange c in list)
        {
            int errors = c.Check?.Errors.Count() ?? 0;
            int warnings = c.Check?.Items.Count(i => i.Severity == CheckSeverity.Warning) ?? 0;
            string check = c.Check is null ? "not checked" : errors > 0 ? $"{errors} error(s)" : warnings > 0 ? $"ok, {warnings} warning(s)" : "ok";
            sb.AppendLine($"{c.Key} {c.Name} | {c.Status}{(c.IsNew ? " | new" : "")} | checks: {check} | {c.Edits.Count} edit(s)");
            foreach (ChangeEdit e in c.Edits.TakeLast(3))
                sb.AppendLine($"    {e.At:HH:mm} {e.By}: {e.Description}");
        }
        if (changes.CompiledAt is not null)
            sb.AppendLine(changes.CompileErrors.Count == 0 ? "Last compile: OK." : $"Last compile: {changes.CompileErrors.Count} error(s) — get_compile_errors.");
        return sb.ToString();
    }

    [McpServerTool(Name = "get_change", ReadOnly = true, Idempotent = true)]
    [Description("One change: status, all check messages and the line diff from the database export to the current text (the whole text for a new object).")]
    public string GetChange(string type, int id, int context = 3, int maxChars = DefaultMaxChars)
    {
        ChangeSession changes = Session();
        NavObjectType t = ParseType(type);
        ObjectChange c = changes.Find(t, id) ?? throw new McpException($"{t} {id} has no change. get_changes lists them.");
        var sb = new StringBuilder($"{c.Key} {c.Name}: {c.Status}{(c.IsNew ? ", new object" : "")}\n");
        sb.AppendLine(c.Check?.Format() ?? "not checked");
        sb.AppendLine();
        string? original = changes.OriginalText(t, id);
        sb.Append(original is null ? Prefixed('+', c.Text) : LineDiff.Unified(original, c.Text, context));
        if (sb.Length > maxChars)
        {
            sb.Length = maxChars;
            sb.Append($"\n[truncated at {maxChars:N0} chars — read parts with get_object_text source 'work']");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "edit_object", ReadOnly = false, Destructive = false)]
    [Description("Replace one exact piece of an object's current text (source 'work') with new text. oldText must occur exactly once; include a few surrounding lines to make it unique. Indentation and trailing spaces are tolerated, line numbers from get_object_text must not be included. Returns the check result.")]
    public string EditObject(
        [Description("Object type, e.g. Codeunit.")] string type,
        int id,
        [Description("The exact text to replace (whole lines, without line numbers).")] string oldText,
        [Description("The replacement text, indented like the surrounding code.")] string newText,
        [Description("What the edit does and why; shown to the user.")] string explanation)
    {
        NavObjectType t = ParseType(type);
        return Edit("Edited", s => s.EditText(t, id, oldText, newText, explanation, Actor));
    }

    [McpServerTool(Name = "replace_part", ReadOnly = false, Destructive = false)]
    [Description("Replace a whole part of an object (a field, a control, a property, a procedure, ...) by its key chain from get_object_outline, e.g. [\"CODE\",\"PostLines@12\"] or [\"FIELDS\",\"50000\"]. Give the complete new text of the part; an empty text deletes it. Returns the check result.")]
    public string ReplacePart(
        string type,
        int id,
        [Description("Key chain of the part, as in get_object_outline.")] string[] part,
        [Description("The complete new text of the part, indented like the export; empty to delete.")] string text,
        [Description("What the edit does and why; shown to the user.")] string explanation)
    {
        NavObjectType t = ParseType(type);
        return Edit("Replaced part in", s => s.ReplacePart(t, id, part, text, explanation, Actor));
    }

    [McpServerTool(Name = "insert_part", ReadOnly = false, Destructive = false)]
    [Description("Insert new text into an object. 'after' is a key chain: a section (e.g. [\"FIELDS\"], [\"CODE\"]) appends the text as its last entry; [\"CODE\",\"VAR\"] adds global variables; a part (e.g. [\"CODE\",\"PostLines@12\"], [\"FIELDS\",\"10\"]) inserts right after it. Returns the check result.")]
    public string InsertPart(
        string type,
        int id,
        [Description("Key chain of the section or part to insert into/after.")] string[] after,
        [Description("The text to insert (whole lines, indented like the export).")] string text,
        [Description("What the edit does and why; shown to the user.")] string explanation)
    {
        NavObjectType t = ParseType(type);
        return Edit("Inserted into", s => s.InsertPart(t, id, after, text, explanation, Actor));
    }

    [McpServerTool(Name = "create_object", ReadOnly = false, Destructive = false)]
    [Description("Create a new object from its complete C/AL text, starting with \"OBJECT <Type> <Id> <Name>\". Take the number from get_free_ids. Write it like an export (OBJECT-PROPERTIES, PROPERTIES, sections, CODE with BEGIN END.). Returns the check result.")]
    public string CreateObject(
        [Description("The complete object text.")] string text,
        [Description("What the object is for; shown to the user.")] string explanation)
        => Edit("Created", s => s.CreateObject(text, explanation, Actor));

    [McpServerTool(Name = "revert_change", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Drop the change of one object completely (pending and accepted edits); the object stays as exported. Only when the user asks for it.")]
    public string RevertChange(string type, int id)
    {
        NavObjectType t = ParseType(type);
        ChangeSession changes = Session();
        bool removed = Guard(() => workspace.Invoke(() => changes.Revert(t, id)));
        return removed ? $"{t} {id}: change removed." : $"{t} {id} has no change.";
    }

    [McpServerTool(Name = "get_free_ids", ReadOnly = true, Idempotent = true)]
    [Description("Free object numbers of a type in the project's ID range (default 50000..99999), not used by any export or change.")]
    public string GetFreeIds(string type, int count = 5)
    {
        NavObjectType t = ParseType(type);
        List<int> ids = Session().FreeIds(t, Math.Clamp(count, 1, 50));
        return ids.Count == 0 ? $"No free {t} numbers in the ID range." : $"Free {t} numbers: {string.Join(", ", ids)}";
    }

    [McpServerTool(Name = "check_changes", ReadOnly = true, Idempotent = true)]
    [Description("Check every change again (parse, CP850, BEGIN/END, duplicates, names of variables, fields and functions on changed lines, object references) and list the results.")]
    public string CheckChanges()
    {
        ChangeSession changes = Session();
        Guard(() => workspace.Invoke(() => { changes.RecheckAll(); return 0; }));
        if (changes.Changes.Count == 0)
            return "No changes.";
        var sb = new StringBuilder();
        foreach (ObjectChange c in changes.Changes)
            sb.AppendLine($"=== {c.Key} {c.Name} ({c.Status}): {(c.Check!.IsValid ? "passes" : "FAILS")}").AppendLine(c.Check.Format());
        return sb.ToString();
    }

    [McpServerTool(Name = "get_compile_errors", ReadOnly = true, Idempotent = true)]
    [Description("Errors of the last compile (finsql run by the user, or errors pasted from C/SIDE), each with the lines of the current text where the reported name occurs. Fix them with edit_object; the user compiles again.")]
    public string GetCompileErrors() => Session().FormatCompileErrors();

    private ChangeSession Session()
    {
        ChangeSession changes = workspace.Changes;
        return changes.IsActive ? changes : throw new McpException("No customize project is open. Ask the user to open one (Customize in the app).");
    }

    private string Edit(string verb, Func<ChangeSession, ObjectChange> edit)
    {
        ChangeSession changes = Session();
        Workspace ws = workspace;
        ObjectChange c = Guard(() => ws.Invoke(() => edit(changes)));
        ProposalCheckResult check = c.Check ?? new ProposalCheckResult([]);
        var sb = new StringBuilder($"{verb} {c.Key} {c.Name}: {c.Status}{(c.IsNew ? ", new object" : "")}. ");
        sb.AppendLine(check.IsValid ? "Checks pass." : "CHECKS FAIL — fix with another edit before the user can accept it:");
        sb.AppendLine(check.Format());
        return sb.Append(EditNote).ToString();
    }
}
