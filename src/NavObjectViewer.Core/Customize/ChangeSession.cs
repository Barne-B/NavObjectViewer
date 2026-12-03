using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.Core.Customize;

/// <summary>
/// The change set of an open customize project: every edit (from the AI, an MCP client or the
/// user) lands here as the new text of a whole object, is checked at once and waits for a person
/// to accept it. The database export itself is never modified.
/// </summary>
public sealed class ChangeSession(Workspace workspace) : IChangeContext
{
    /// <summary>Source alias of the database being customized.</summary>
    public static readonly string DatabaseAlias = Workspace.AliasOf(SourceRole.B);

    /// <summary>Virtual source alias: the database with all pending and accepted changes applied.</summary>
    public const string WorkAlias = "work";

    private readonly object _gate = new();
    private readonly Dictionary<(NavObjectType, int), ObjectSymbols?> _symbolCache = [];

    /// <summary>Raised after a change was added, edited, accepted, rejected or removed (null: several).</summary>
    public event Action<ObjectChange?>? Changed;

    public bool IsActive => workspace.Project is { Kind: ProjectKind.Customize };

    public MergeProject Project => workspace.Project is { Kind: ProjectKind.Customize } p
        ? p
        : throw new ChangeException("No customize project is open. Changes belong to the database of a customize project.");

    public ExportSource? Database => workspace.TryGet(DatabaseAlias, out ExportSource? s) ? s : null;

    public ProjectRules Rules => workspace.Project?.Rules ?? new ProjectRules();

    public IReadOnlyList<ObjectChange> Changes
    {
        get
        {
            lock (_gate)
                return workspace.Project is { Kind: ProjectKind.Customize } p
                    ? p.Changes.OrderBy(c => c.Type).ThenBy(c => c.Id).ToList()
                    : [];
        }
    }

    public ObjectChange? Find(NavObjectType type, int id)
        => workspace.Project?.Changes.FirstOrDefault(c => c.Type == type && c.Id == id);

    /// <summary>The object as exported from the database (CRLF, one trailing line break); null when not exported.</summary>
    public string? OriginalText(NavObjectType type, int id)
        => Database?.Find(type, id) is { } o ? TextEdits.Normalize(ObjectReader.ReadText(o)) : null;

    /// <summary>The current text: the change if there is one, else the database export.</summary>
    public string CurrentText(NavObjectType type, int id)
        => Find(type, id)?.Text ?? OriginalText(type, id)
           ?? throw new ChangeException($"{type} {id} is not in the database export and not a new object. Ask the user to export it, or create it with create_object.");

    // ---- edits -----------------------------------------------------------------------

    public ObjectChange EditText(NavObjectType type, int id, string oldText, string newText, string explanation, string by)
        => Mutate(type, id, current => TextEdits.ReplaceUnique(current, oldText, newText, $"{type} {id}"), explanation, by);

    public ObjectChange ReplacePart(NavObjectType type, int id, IReadOnlyList<string> keys, string text, string explanation, string by)
        => Mutate(type, id, current => TextEdits.ReplacePart(current, keys, text, $"{type} {id}"), explanation, by);

    public ObjectChange InsertPart(NavObjectType type, int id, IReadOnlyList<string> afterKeys, string text, string explanation, string by)
        => Mutate(type, id, current => TextEdits.InsertPart(current, afterKeys, text, $"{type} {id}"), explanation, by);

    /// <summary>Replace the whole text (manual editor, inline AI edit).</summary>
    public ObjectChange SetText(NavObjectType type, int id, string text, string explanation, string by)
        => Mutate(type, id, _ => text, explanation, by);

    /// <summary>A new object from its complete text; the header decides type and number.</summary>
    public ObjectChange CreateObject(string text, string explanation, string by)
    {
        string normalized = TextEdits.Normalize(TextEdits.StripLineNumbers(TextEdits.Crlf(text)));
        CalObject cal = TextEdits.Parse(normalized);
        if (cal.Type == NavObjectType.Unknown)
            throw new ChangeException("The text must start with the header line \"OBJECT <Type> <Id> <Name>\".");
        if (Database?.Find(cal.Type, cal.Id) is not null)
            throw new ChangeException($"{cal.Type} {cal.Id} already exists in the database; change it with edit_object, replace_part or insert_part.");
        if (Find(cal.Type, cal.Id) is { IsNew: false })
            throw new ChangeException($"{cal.Type} {cal.Id} is an existing object.");
        return Mutate(cal.Type, cal.Id, _ => normalized, explanation, by, allowNew: true);
    }

    private ObjectChange Mutate(NavObjectType type, int id, Func<string, string> edit, string explanation, string by, bool allowNew = false)
    {
        ObjectChange change;
        lock (_gate)
        {
            MergeProject project = Project;
            ObjectChange? existing = Find(type, id);
            string? original = OriginalText(type, id);
            string current = existing?.Text ?? original
                             ?? (allowNew ? string.Empty : throw new ChangeException(
                                 $"{type} {id} is not in the database export and not a new object. Ask the user to export it, or create it with create_object."));
            string updated = TextEdits.Normalize(edit(current));
            if (existing is not null && updated == existing.Text)
                throw new ChangeException("The edit changes nothing.");

            if (existing is null)
            {
                NavObject? dbObject = Database?.Find(type, id);
                existing = new ObjectChange
                {
                    Type = type,
                    Id = id,
                    IsNew = dbObject is null,
                    BaseHash = dbObject?.ContentHash ?? string.Empty,
                };
                project.Changes.Add(existing);
            }

            existing.Text = updated;
            existing.Name = TextEdits.Parse(updated) is { Type: not NavObjectType.Unknown } parsed ? parsed.Name : existing.Name;
            existing.Status = existing.AcceptedText == updated ? ChangeStatus.Accepted : ChangeStatus.Pending;
            existing.Edits.Add(new ChangeEdit { Description = explanation.Trim(), By = by, At = DateTime.Now });

            // Back to the exported text with nothing accepted: there is no change any more.
            if (original is not null && updated == original && existing.AcceptedText is null)
                project.Changes.Remove(existing);

            change = existing;
            RecheckAll();
            Save();
        }
        Changed?.Invoke(change);
        return change;
    }

    // ---- review ------------------------------------------------------------------------

    /// <summary>Accept a pending change. <paramref name="force"/> accepts despite failed checks (a person's decision).</summary>
    public void Accept(NavObjectType type, int id, bool force = false)
    {
        ObjectChange c;
        lock (_gate)
        {
            c = Find(type, id) ?? throw new ChangeException($"{type} {id} has no change.");
            if (c.Status == ChangeStatus.Accepted)
                return;
            if (!force && c.Check is { IsValid: false })
                throw new ChangeException($"{c.Key} fails its checks:\n{c.Check.Format()}");
            c.AcceptedText = c.Text;
            c.Status = ChangeStatus.Accepted;
            Save();
        }
        Changed?.Invoke(c);
    }

    /// <summary>Accept every pending change whose checks pass. Returns how many.</summary>
    public int AcceptAllValid()
    {
        int n = 0;
        lock (_gate)
        {
            foreach (ObjectChange c in Project.Changes.Where(c => c.CanAccept))
            {
                c.AcceptedText = c.Text;
                c.Status = ChangeStatus.Accepted;
                n++;
            }
            if (n > 0)
                Save();
        }
        if (n > 0)
            Changed?.Invoke(null);
        return n;
    }

    /// <summary>Drop the pending edits: back to the accepted text, or no change at all.</summary>
    public void Reject(NavObjectType type, int id)
    {
        lock (_gate)
        {
            ObjectChange c = Find(type, id) ?? throw new ChangeException($"{type} {id} has no change.");
            if (c.AcceptedText is null)
                Project.Changes.Remove(c);
            else
            {
                c.Text = c.AcceptedText;
                c.Status = ChangeStatus.Accepted;
                c.Edits.Add(new ChangeEdit { Description = "Pending edits rejected", By = "user", At = DateTime.Now });
            }
            RecheckAll();
            Save();
        }
        Changed?.Invoke(null);
    }

    /// <summary>Remove the change completely (the object stays as exported).</summary>
    public bool Revert(NavObjectType type, int id)
    {
        bool removed;
        lock (_gate)
        {
            removed = Find(type, id) is { } c && Project.Changes.Remove(c);
            if (removed)
            {
                RecheckAll();
                Save();
            }
        }
        if (removed)
            Changed?.Invoke(null);
        return removed;
    }

    /// <summary>Check every change again (after edits, or when the database export was reloaded).</summary>
    public void RecheckAll()
    {
        lock (_gate)
        {
            if (!IsActive)
                return;
            _symbolCache.Clear();
            foreach (ObjectChange c in Project.Changes)
                c.Check = ChangeCheck.Run(c, OriginalText(c.Type, c.Id), this);
        }
    }

    /// <summary>Check a text without storing it (preview of an inline edit).</summary>
    public ProposalCheckResult Preview(NavObjectType type, int id, string text)
    {
        lock (_gate)
        {
            ObjectChange existing = Find(type, id) ?? new ObjectChange
            {
                Type = type,
                Id = id,
                IsNew = Database?.Find(type, id) is null,
                BaseHash = Database?.Find(type, id)?.ContentHash ?? string.Empty,
            };
            var probe = new ObjectChange { Type = type, Id = id, IsNew = existing.IsNew, BaseHash = existing.BaseHash, Text = TextEdits.Normalize(text) };
            _symbolCache.Clear();
            return ChangeCheck.Run(probe, OriginalText(type, id), this);
        }
    }

    /// <summary>Free object numbers in the project's range (default 50000..99999) not used by any export or change.</summary>
    public List<int> FreeIds(NavObjectType type, int count)
    {
        var used = new HashSet<int>(workspace.Sources.SelectMany(s => s.Objects).Where(o => o.Type == type).Select(o => o.Id));
        used.UnionWith(Changes.Where(c => c.Type == type).Select(c => c.Id));
        var ranges = IdRanges.Parse(Rules.IdRangesB).ToList();
        if (ranges.Count == 0)
            ranges.Add((50000, 99999));
        var result = new List<int>();
        foreach ((int from, int to) in ranges)
            for (int id = from; id <= to && result.Count < count; id++)
                if (!used.Contains(id))
                    result.Add(id);
        return result;
    }

    /// <summary>Errors of the last compile (finsql or pasted from C/SIDE); empty when it compiled.</summary>
    public IReadOnlyList<CompileError> CompileErrors { get; private set; } = [];

    /// <summary>When the last compile ran; null when none has run in this session.</summary>
    public DateTime? CompiledAt { get; private set; }

    public void SetCompileErrors(IReadOnlyList<CompileError> errors)
    {
        CompileErrors = errors;
        CompiledAt = DateTime.Now;
        Changed?.Invoke(null);
    }

    /// <summary>The compile errors with the lines of the current change text where each reported name occurs.</summary>
    public string FormatCompileErrors()
        => CompiledAt is null ? "No compile has run in this session."
            : CompileErrors.Count == 0 ? $"The last compile ({CompiledAt:HH:mm}) succeeded."
            : $"Last compile ({CompiledAt:HH:mm}): {CompileErrors.Count} object(s) with errors. C/SIDE reports only the first error of each object.\n"
              + CompileLog.Format(CompileErrors, (t, i) => Find(t, i)?.Text ?? OriginalText(t, i));

    private void Save()
    {
        if (workspace.Project?.FilePath is { } file)
            workspace.Project.Save(file);
    }

    // ---- IChangeContext -----------------------------------------------------------------

    public ObjectSymbols? Symbols(NavObjectType type, int id)
    {
        if (_symbolCache.TryGetValue((type, id), out ObjectSymbols? cached))
            return cached;
        string? text = Find(type, id)?.Text;
        if (text is null)
        {
            ExportSource? source = Database?.Find(type, id) is not null
                ? Database
                : workspace.Sources.FirstOrDefault(s => s.Find(type, id) is not null);
            if (source?.Find(type, id) is { } o)
                text = ObjectReader.ReadText(o);
        }
        ObjectSymbols? symbols = text is null ? null : ObjectSymbols.From(TextEdits.Parse(text));
        _symbolCache[(type, id)] = symbols;
        return symbols;
    }

    public bool Exists(NavObjectType type, int id)
        => Find(type, id) is not null || workspace.Sources.Any(s => s.Find(type, id) is not null);

    public bool InExports(NavObjectType type, int id) => workspace.Sources.Any(s => s.Find(type, id) is not null);

    public string? DatabaseHash(NavObjectType type, int id) => Database?.Find(type, id)?.ContentHash;
}
