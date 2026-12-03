using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NavObjectViewer.Ai;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.ViewModels;

/// <summary>One changed or new object in the change list.</summary>
public sealed partial class ChangeRowViewModel(ObjectChange model) : ObservableObject
{
    public ObjectChange Model { get; } = model;
    public string Key => Model.Key;
    public string Name => Model.Name;
    public string Glyph => Model.IsNew ? "+" : Model.Status == ChangeStatus.Accepted ? "✓" : "✎";
    public string StatusLabel => (Model.IsNew ? "New · " : "") + (Model.Status == ChangeStatus.Accepted ? "Accepted" : "Pending review");
    public string CheckState => Model.Check is null ? "None" : !Model.Check.IsValid ? "Error" : Model.Check.Items.Any(i => i.Severity == CheckSeverity.Warning) ? "Warning" : "Ok";

    public string CheckLabel
    {
        get
        {
            if (Model.Check is null)
                return string.Empty;
            int errors = Model.Check.Errors.Count();
            int warnings = Model.Check.Items.Count(i => i.Severity == CheckSeverity.Warning);
            return errors > 0 ? $"{errors} error{(errors == 1 ? "" : "s")}" : warnings > 0 ? $"{warnings} warning{(warnings == 1 ? "" : "s")}" : "checks ok";
        }
    }

    public string LastEdit => Model.Edits.LastOrDefault() is { } e ? $"{e.By}: {e.Description}" : string.Empty;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>An object of the database export in the object list.</summary>
public sealed record DbObjectRow(NavObjectType Type, int Id, string Name, bool Changed)
{
    public string Key => $"{Type} {Id}";
    public string Label => $"{Type} {Id}  {Name}";
}

/// <summary>A compile error in the error panel.</summary>
public sealed record CompileErrorRow(CompileError Error)
{
    public string Key => Error.Key;
    public string Header => $"{Error.Key} {Error.ObjectName}".Trim();
    public string Message => Error.Message;
}

/// <summary>
/// The customize window: the database objects, the change set with review status, the editor
/// with its original-to-changed diff, inline AI edits, export, and the compile-error loop.
/// </summary>
public sealed partial class CustomizeViewModel : ObservableObject
{
    private readonly Workspace _workspace = new() { OwnedByApp = true };
    private List<DbObjectRow> _allObjects = [];
    private string _loadedText = string.Empty;

    public CustomizeViewModel()
    {
        _workspace.Dispatch = action =>
        {
            if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
                d.Invoke(action);
            else
                action();
        };
        _workspace.Changes.Changed += _ => Application.Current?.Dispatcher.BeginInvoke(RefreshChanges);
        Chat = new ChatViewModel(_workspace, SelectionContext, "Customize.Chat")
        {
            IntroTitle = "Build it with the assistant",
            IntroText = "The assistant knows C/AL and the project goal, reads the database export and edits objects. Every edit is checked and waits for your review; nothing is exported until you accept it.",
            Examples =
            [
                "Add a field \"Delivery Note\" (Text 80) to the customer and show it on the customer card",
                "Explain what this object does",
                "Fix the compile errors",
            ],
            Placeholder = "Describe a change, or ask about the selected object…",
        };
        Chat.TurnCompleted += () => Application.Current?.Dispatcher.BeginInvoke(RefreshChanges);
    }

    public Workspace Workspace => _workspace;
    public ChatViewModel Chat { get; }
    public MergeProject? Project => _workspace.Project;
    private ChangeSession Session => _workspace.Changes;

    public ObservableCollection<ChangeRowViewModel> Changes { get; } = [];
    public ObservableCollection<DbObjectRow> Objects { get; } = [];
    public ObservableCollection<CompileErrorRow> CompileErrors { get; } = [];

    [ObservableProperty] private string _projectName = "No project";
    [ObservableProperty] private string _projectGoal = string.Empty;
    [ObservableProperty] private string _databaseLabel = string.Empty;
    [ObservableProperty] private string _statusText = "Open or create a customize project.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _objectFilter = string.Empty;
    [ObservableProperty] private string _objectCount = string.Empty;
    [ObservableProperty] private string _changeSummary = string.Empty;

    [ObservableProperty] private ChangeRowViewModel? _selectedChange;
    [ObservableProperty] private DbObjectRow? _selectedObject;

    // the object in the editor
    [ObservableProperty] private bool _hasCurrent;
    [ObservableProperty] private NavObjectType _currentType;
    [ObservableProperty] private int _currentId;
    [ObservableProperty] private string _currentTitle = string.Empty;
    [ObservableProperty] private string _currentStatus = string.Empty;
    [ObservableProperty] private string _currentChecks = string.Empty;
    [ObservableProperty] private string _currentCheckState = "None";
    [ObservableProperty] private string _currentHistory = string.Empty;
    [ObservableProperty] private bool _currentHasChange;
    [ObservableProperty] private bool _currentIsPending;
    [ObservableProperty] private bool _currentCanAccept;
    [ObservableProperty] private string _editorText = string.Empty;
    [ObservableProperty] private bool _isEditorDirty;
    [ObservableProperty] private bool _isDiffMode;
    [ObservableProperty] private SideBySide? _currentDiff;

    // inline AI edit
    [ObservableProperty] private bool _isInlineOpen;
    [ObservableProperty] private string _inlineInstruction = string.Empty;
    [ObservableProperty] private string _inlineSelection = string.Empty;
    [ObservableProperty] private bool _hasInlineResult;
    [ObservableProperty] private string _inlineExplanation = string.Empty;
    [ObservableProperty] private string _inlineChecks = string.Empty;
    [ObservableProperty] private bool _isInlineValid;
    private InlineEditResult? _inlineResult;
    private (int First, int Last) _inlineRange;

    // compile
    [ObservableProperty] private bool _canCompile;
    [ObservableProperty] private string _compileTarget = string.Empty;
    [ObservableProperty] private string _compileSummary = string.Empty;
    [ObservableProperty] private bool _hasCompileResult;

    /// <summary>Raised when the editor should show <see cref="EditorText"/> (new object or reloaded text).</summary>
    public event Action? EditorReloaded;

    // ---- project -------------------------------------------------------------------

    public async Task LoadProjectAsync(string path)
    {
        IsBusy = true;
        StatusText = $"Opening {Path.GetFileName(path)}…";
        try
        {
            MergeProject project = await Task.Run(() => _workspace.OpenProject(path));
            if (project.Kind != ProjectKind.Customize)
                throw new InvalidDataException("This is a merge project; open it with Merge.");
            ProjectName = project.Name;
            ProjectGoal = project.Goal;
            ExportSource? db = Session.Database;
            DatabaseLabel = db is null ? string.Empty
                : $"{(project.Source(SourceRole.B)?.Label is { Length: > 0 } l ? l : Path.GetFileName(db.Path))} · {db.Objects.Count:N0} objects";
            ReloadObjects();
            RefreshChanges();
            RefreshCompileTarget();
            Chat.StartOver();
            StatusText = Session.Changes.Count == 0
                ? "Pick an object, or describe the customization to the assistant (Ctrl+I)."
                : $"{Session.Changes.Count} change(s) loaded.";
        }
        catch (Exception ex)
        {
            Logging.Log("Customize.LoadProject", ex);
            StatusText = $"Could not open the project: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SaveAndReloadProjectAsync(MergeProject project, string path)
    {
        project.Save(path);
        await LoadProjectAsync(path);
    }

    public async Task AddExportAsync(string path)
    {
        IsBusy = true;
        try
        {
            ExportSource s = await Task.Run(() => _workspace.AddExport(SourceRole.B, path));
            ReloadObjects();
            RefreshChanges();
            StatusText = $"Added {Path.GetFileName(path)}: the database export now has {s.Objects.Count:N0} objects; all changes were checked again.";
        }
        catch (Exception ex)
        {
            Logging.Log("Customize.AddExport", ex);
            StatusText = $"Could not add the export: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void RefreshCompileTarget()
    {
        FinSqlTarget? target = Project?.FinSql;
        string? exe = target is { IsConfigured: true } ? FinSql.Locate(target.FinSqlPath) : null;
        CanCompile = exe is not null;
        CompileTarget = target is not { IsConfigured: true } ? "No development database configured (project settings)."
            : exe is null ? "finsql.exe not found." : $"{target.Server} · {target.Database}";
    }

    // ---- lists ----------------------------------------------------------------------

    private void ReloadObjects()
    {
        var changed = Session.Changes.Select(c => (c.Type, c.Id)).ToHashSet();
        _allObjects = (Session.Database?.Objects ?? [])
            .Select(o => new DbObjectRow(o.Type, o.Id, o.Name, changed.Contains((o.Type, o.Id))))
            .OrderBy(o => o.Type).ThenBy(o => o.Id).ToList();
        ApplyFilter();
    }

    partial void OnObjectFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        string[] tokens = ObjectFilter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = _allObjects.Where(o => tokens.All(t => Matches(o, t))).ToList();
        Objects.Clear();
        foreach (DbObjectRow o in hits.Take(3000))
            Objects.Add(o);
        ObjectCount = hits.Count == _allObjects.Count ? $"{hits.Count:N0}" : $"{hits.Count:N0} of {_allObjects.Count:N0}";
    }

    private static bool Matches(DbObjectRow o, string token)
    {
        if (int.TryParse(token, out int id))
            return o.Id.ToString().StartsWith(token, StringComparison.Ordinal) || o.Id == id;
        NavObjectType t = NavObjectTypes.ParseLoose(token);
        return (t != NavObjectType.Unknown && o.Type == t) || o.Name.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshChanges()
    {
        IReadOnlyList<ObjectChange> list = Session.Changes;
        ObjectChange? selected = SelectedChange?.Model;
        Changes.Clear();
        foreach (ObjectChange c in list)
            Changes.Add(new ChangeRowViewModel(c));
        int pending = list.Count(c => c.Status == ChangeStatus.Pending);
        int failing = list.Count(c => c.Check is { IsValid: false });
        ChangeSummary = list.Count == 0 ? "No changes yet"
            : $"{list.Count} changed · {pending} pending" + (failing > 0 ? $" · {failing} failing checks" : "");
        if (selected is not null)
            SelectedChange = Changes.FirstOrDefault(r => r.Model == selected);

        var changed = list.Select(c => (c.Type, c.Id)).ToHashSet();
        if (_allObjects.Any(o => o.Changed != changed.Contains((o.Type, o.Id))))
            ReloadObjects();

        RefreshCompileErrors();
        if (HasCurrent)
            ShowCurrent(reloadEditor: !IsEditorDirty);
    }

    partial void OnSelectedChangeChanged(ChangeRowViewModel? value)
    {
        if (value is not null && (value.Model.Type != CurrentType || value.Model.Id != CurrentId || !HasCurrent))
            Open(value.Model.Type, value.Model.Id);
    }

    partial void OnSelectedObjectChanged(DbObjectRow? value)
    {
        if (value is not null && (value.Type != CurrentType || value.Id != CurrentId || !HasCurrent))
            Open(value.Type, value.Id);
    }

    // ---- the current object ---------------------------------------------------------------

    /// <summary>Asked before unsaved editor text is dropped; false keeps the current object.</summary>
    public Func<bool>? ConfirmDiscard { get; set; }

    /// <summary>Show an object in the editor.</summary>
    public void Open(NavObjectType type, int id)
    {
        if (IsEditorDirty && HasCurrent && (type != CurrentType || id != CurrentId) && ConfirmDiscard?.Invoke() == false)
            return;
        IsEditorDirty = false;
        CurrentType = type;
        CurrentId = id;
        HasCurrent = true;
        DiscardInline();
        ShowCurrent(reloadEditor: true);
    }

    private void ShowCurrent(bool reloadEditor)
    {
        string text;
        try
        {
            text = Session.CurrentText(CurrentType, CurrentId);
        }
        catch (ChangeException)
        {
            HasCurrent = false;
            return;
        }

        ObjectChange? c = Session.Find(CurrentType, CurrentId);
        string? original = Session.OriginalText(CurrentType, CurrentId);
        string name = c?.Name ?? Session.Database?.Find(CurrentType, CurrentId)?.Name ?? string.Empty;
        CurrentTitle = $"{CurrentType} {CurrentId}  {name}";
        CurrentHasChange = c is not null;
        CurrentIsPending = c is { Status: ChangeStatus.Pending };
        CurrentCanAccept = c?.CanAccept == true;
        CurrentStatus = c is null ? "Unchanged (as exported)"
            : (c.IsNew ? "New object · " : "") + (c.Status == ChangeStatus.Accepted ? "Accepted" : c.AcceptedText is null ? "Pending review" : "Pending review (has an accepted version)");
        CurrentChecks = c?.Check?.Format() ?? string.Empty;
        CurrentCheckState = c?.Check is null ? "None" : c.Check.IsValid ? (c.Check.Items.Any(i => i.Severity == CheckSeverity.Warning) ? "Warning" : "Ok") : "Error";
        CurrentHistory = c is null ? string.Empty : string.Join("\n", c.Edits.TakeLast(8).Select(e => $"{e.At:dd.MM. HH:mm}  {e.By}: {e.Description}"));
        CurrentDiff = LineDiff.SideBySide((original ?? string.Empty).TrimEnd(), text.TrimEnd());

        if (reloadEditor || text != _loadedText && !IsEditorDirty)
        {
            _loadedText = text;
            EditorText = text;
            IsEditorDirty = false;
            EditorReloaded?.Invoke();
        }
    }

    /// <summary>The view reports edits in the editor.</summary>
    public void EditorChanged(string text) => IsEditorDirty = TextEdits.Normalize(text) != TextEdits.Normalize(_loadedText);

    /// <summary>Store the editor text as a change (pending review).</summary>
    public void SaveEditor(string text)
    {
        if (!HasCurrent || !IsEditorDirty)
            return;
        Try(() =>
        {
            ObjectChange c = Session.SetText(CurrentType, CurrentId, text, "Edited by hand", "user");
            IsEditorDirty = false;
            StatusText = c.Check?.IsValid == false ? $"{c.Key} saved — it fails its checks." : $"{c.Key} saved as a pending change.";
        });
    }

    public void RevertEditor()
    {
        IsEditorDirty = false;
        ShowCurrent(reloadEditor: true);
    }

    [RelayCommand]
    private void Accept() => Try(() =>
    {
        Session.Accept(CurrentType, CurrentId);
        StatusText = $"{CurrentType} {CurrentId} accepted.";
    });

    /// <summary>Accept despite failed checks: the view confirms first.</summary>
    public void AcceptAnyway() => Try(() =>
    {
        Session.Accept(CurrentType, CurrentId, force: true);
        StatusText = $"{CurrentType} {CurrentId} accepted despite failed checks.";
    });

    [RelayCommand]
    private void Reject() => Try(() =>
    {
        Session.Reject(CurrentType, CurrentId);
        StatusText = $"Pending edits of {CurrentType} {CurrentId} rejected.";
    });

    /// <summary>Drop the whole change: the view confirms first.</summary>
    public void Revert() => Try(() =>
    {
        bool isNew = Session.Find(CurrentType, CurrentId)?.IsNew == true;
        Session.Revert(CurrentType, CurrentId);
        StatusText = $"{CurrentType} {CurrentId} reverted to the export.";
        if (isNew)
            HasCurrent = false;
    });

    [RelayCommand]
    private void AcceptAllValid()
    {
        int n = Session.AcceptAllValid();
        StatusText = n == 0 ? "No pending change passes its checks." : $"{n} change(s) accepted.";
    }

    [RelayCommand]
    private void ToggleDiff() => IsDiffMode = !IsDiffMode;

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (ChangeException ex)
        {
            StatusText = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.Log("Customize", ex);
            StatusText = ex.Message;
        }
    }

    /// <summary>What the user is looking at, for the chat.</summary>
    private string? SelectionContext()
    {
        if (!HasCurrent)
            return null;
        var sb = new StringBuilder(CurrentTitle.Replace("  ", " "));
        sb.Append($" ({CurrentStatus})");
        if (InlineSelection.Length > 0)
            sb.Append($", editor selection {InlineSelection}");
        return sb.ToString();
    }

    // ---- new object -------------------------------------------------------------------------

    public List<int> FreeIds(NavObjectType type) => Session.IsActive ? Session.FreeIds(type, 1) : [];

    public void CreateObject(NavObjectType type, int id, string name) => Try(() =>
    {
        string text = Templates.NewObject(type, id, name);
        ObjectChange c = Session.CreateObject(text, $"New {type.ToString().ToLowerInvariant()} created", "user");
        Open(c.Type, c.Id);
        StatusText = $"{c.Key} {c.Name} created — edit it, or ask the assistant to fill it.";
    });

    // ---- inline AI edit ------------------------------------------------------------------------

    /// <summary>Open the inline edit bar for editor lines first..last (0-based).</summary>
    public void BeginInline(int first, int last)
    {
        if (!HasCurrent)
            return;
        _inlineRange = (first, last);
        InlineSelection = first == last ? $"line {first + 1}" : $"lines {first + 1}-{last + 1}";
        HasInlineResult = false;
        IsInlineOpen = true;
    }

    [RelayCommand]
    private async Task RunInlineAsync()
    {
        string instruction = InlineInstruction.Trim();
        if (instruction.Length == 0 || Chat.IsBusy || !HasCurrent)
            return;
        if (IsEditorDirty)
        {
            StatusText = "Save or revert your edits in the editor first: the inline edit works on the stored text.";
            return;
        }
        if (!Chat.EnsureReady())
            return;

        CancellationTokenSource cts = Chat.BeginWork();
        StatusText = $"Asking {Chat.Settings.Provider} to edit {InlineSelection}…";
        try
        {
            var editor = new InlineEditor(Chat.CreateClient(), Chat.Settings);
            InlineEditResult r = await editor.EditAsync(_workspace, CurrentType, CurrentId, _inlineRange.First, _inlineRange.Last, instruction, cts.Token);
            _inlineResult = r;
            HasInlineResult = true;
            InlineExplanation = r.Explanation;
            InlineChecks = r.Check.Format();
            IsInlineValid = r.Check.IsValid;
            CurrentDiff = LineDiff.SideBySide(Session.CurrentText(CurrentType, CurrentId).TrimEnd(), r.NewText.TrimEnd());
            IsDiffMode = true;
            StatusText = r.Check.IsValid ? "Review the edit in the diff, then apply or discard it." : "The edit still fails its checks — apply it to fix it by hand, or discard it.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Inline edit cancelled.";
        }
        catch (Exception ex)
        {
            Logging.Log("Customize.InlineEdit", ex);
            StatusText = $"No edit: {AiErrors.Friendly(ex, Chat.Settings.Provider)}";
        }
        finally
        {
            Chat.EndWork();
        }
    }

    [RelayCommand]
    private void ApplyInline()
    {
        if (_inlineResult is not { } r)
            return;
        Try(() =>
        {
            Session.SetText(CurrentType, CurrentId, r.NewText, $"{InlineInstruction.Trim()} — {r.Explanation}".Trim(' ', '—'), $"AI inline ({Chat.Settings.Model})");
            DiscardInline();
            IsDiffMode = false;
            ShowCurrent(reloadEditor: true);
        });
    }

    [RelayCommand]
    private void DiscardInline()
    {
        _inlineResult = null;
        HasInlineResult = false;
        IsInlineOpen = false;
        InlineInstruction = string.Empty;
        InlineSelection = string.Empty;
        if (HasCurrent)
            CurrentDiff = LineDiff.SideBySide((Session.OriginalText(CurrentType, CurrentId) ?? string.Empty).TrimEnd(),
                (Session.Find(CurrentType, CurrentId)?.Text ?? Session.OriginalText(CurrentType, CurrentId) ?? string.Empty).TrimEnd());
    }

    // ---- export, compile ---------------------------------------------------------------------

    public int AcceptedCount => Session.IsActive ? ChangeOutput.Select(Session.Changes).Count : 0;

    public int PendingCount => Session.IsActive ? Session.Changes.Count(c => c.Status == ChangeStatus.Pending) : 0;

    public void ExportTo(string path, bool perObject)
    {
        try
        {
            ProjectRules rules = Project?.Rules ?? new ProjectRules();
            int n = perObject
                ? ChangeOutput.WritePerObject(Session.Changes, path, rules, DateTime.Now)
                : ChangeOutput.WriteCombined(Session.Changes, path, rules, DateTime.Now);
            StatusText = $"{n} accepted object(s) written to {path}." + (PendingCount > 0 ? $" {PendingCount} pending change(s) were left out." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ChangeException)
        {
            Logging.Log("Customize.Export", ex);
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    public string ImportInstructions()
        => ChangeOutput.Select(Session.Changes) is { Count: > 0 } accepted
            ? ChangeOutput.Instructions(accepted)
            : "Nothing accepted yet: accept changes first, then export them.";

    [RelayCommand]
    private async Task CompileAsync()
    {
        RefreshCompileTarget();
        if (!CanCompile || Project?.FinSql is not { } target || FinSql.Locate(target.FinSqlPath) is not { } exe || IsBusy)
            return;
        List<ObjectChange> accepted = ChangeOutput.Select(Session.Changes);
        if (accepted.Count == 0)
        {
            StatusText = "Nothing accepted yet: only accepted changes are compiled.";
            return;
        }

        IsBusy = true;
        StatusText = $"Importing {accepted.Count} object(s) into {target.Database} and compiling…";
        string file = Path.Combine(Path.GetTempPath(), "NavObjectViewer", $"compile-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            ChangeOutput.WriteCombined(accepted, file, Project.Rules, DateTime.Now);
            IReadOnlyList<FinSqlResult> results = await new FinSql(exe, target).ImportAndCompileAsync(file, accepted);
            var errors = results.SelectMany(r => r.Errors).ToList();
            FinSqlResult? failed = results.FirstOrDefault(r => !r.Success && r.Errors.Count == 0);
            Session.SetCompileErrors(errors);
            StatusText = failed is not null ? $"{failed.Step} failed: {FirstLine(failed.Log)}"
                : errors.Count == 0 ? $"✓ {accepted.Count} object(s) imported and compiled without errors."
                : $"{errors.Count} object(s) do not compile — see the errors; \"Fix with AI\" hands them to the assistant.";
        }
        catch (Exception ex)
        {
            Logging.Log("Customize.Compile", ex);
            StatusText = $"Compile failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private static string FirstLine(string log)
        => log.Replace("\r", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no message";

    /// <summary>Errors copied from C/SIDE (compile on the customer system): one per paste.</summary>
    public void AddPastedErrors(string text)
    {
        CompileError? e = CompileLog.ParsePasted(text, Session.Find(CurrentType, CurrentId));
        if (e is null)
        {
            StatusText = "Could not tell which object the error belongs to: select the object first, then paste.";
            return;
        }
        var all = Session.CompileErrors.Where(x => x.Key != e.Key).Append(e).ToList();
        Session.SetCompileErrors(all);
        StatusText = $"Error for {e.Key} added.";
    }

    [RelayCommand]
    private void ClearCompileErrors()
    {
        Session.SetCompileErrors([]);
        HasCompileResult = false;
    }

    private void RefreshCompileErrors()
    {
        CompileErrors.Clear();
        foreach (CompileError e in Session.CompileErrors)
            CompileErrors.Add(new CompileErrorRow(e));
        HasCompileResult = Session.CompiledAt is not null;
        CompileSummary = Session.CompiledAt is null ? string.Empty
            : Session.CompileErrors.Count == 0 ? $"Compiled {Session.CompiledAt:HH:mm} — no errors"
            : $"{Session.CompileErrors.Count} object(s) with errors ({Session.CompiledAt:HH:mm}) · C/SIDE shows the first error per object";
    }

    [RelayCommand]
    private Task FixWithAiAsync()
        => Chat.SendTextAsync("Fix the compile errors (get_compile_errors). Change only what the errors need, then tell me what you changed so I can review and compile again.");

    public void GoToError(CompileErrorRow row) => Open(row.Error.Type, row.Error.Id);
}
