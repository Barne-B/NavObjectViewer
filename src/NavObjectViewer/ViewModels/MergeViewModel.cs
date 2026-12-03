using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Merge;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.Core.Services;

namespace NavObjectViewer.ViewModels;

public sealed partial class MergeRowViewModel(ObjectMerge model) : ObservableObject
{
    public ObjectMerge Model { get; } = model;
    public MergeOutcome Outcome => Model.Outcome;
    public string TypeName => Model.Type.ToString();
    public int Id => Model.Id;
    public string Name => Model.Name;
    public string Glyph => MergeViewModel.OutcomeGlyph(Model.Outcome);
    public string OutcomeLabel => MergeViewModel.OutcomeText(Model.Outcome);
    public string ConflictInfo => Model.Conflicts.Count == 0 ? string.Empty : $"{Model.Conflicts.Count(c => !c.IsResolved)} / {Model.Conflicts.Count}";

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class OutcomeChip(MergeOutcome outcome, string label, bool isOn, Action changed) : ObservableObject
{
    public MergeOutcome Outcome { get; } = outcome;
    public string Label { get; } = label;
    public string Glyph => MergeViewModel.OutcomeGlyph(Outcome);

    [ObservableProperty] private bool _isOn = isOn;
    [ObservableProperty] private int _count;

    partial void OnIsOnChanged(bool value) => changed();
}

/// <summary>One entry in the selected object's list: the whole-object review or a conflict.</summary>
public sealed class MergeItemViewModel(MergeConflict? conflict, string label)
{
    public MergeConflict? Conflict { get; } = conflict;
    public string Label { get; } = label;
    public string Glyph => Conflict is null ? "◇" : Conflict.IsResolved ? "✓" : "⚠";
    public string State => Conflict is null ? "Object" : Conflict.IsResolved ? "Resolved" : "Open";
}

public partial class MergeViewModel : ObservableObject
{
    private readonly Workspace _workspace = new();
    private MergeRun? _run;
    private List<MergeRowViewModel> _rows = [];

    /// <summary>The window's workspace (shared with attached MCP clients).</summary>
    public Workspace Workspace => _workspace;

    public MergeViewModel()
    {
        _workspace.Dispatch = action =>
        {
            if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
                d.Invoke(action);
            else
                action();
        };
        _workspace.ProposalsChanged += () => System.Windows.Application.Current?.Dispatcher.BeginInvoke(AfterAiChange);
        Chips =
        [
            new OutcomeChip(MergeOutcome.Conflict, "Conflict", true, RefreshView),
            new OutcomeChip(MergeOutcome.NeedsExport, "Needs export", true, RefreshView),
            new OutcomeChip(MergeOutcome.Merged, "Merged", true, RefreshView),
            new OutcomeChip(MergeOutcome.FromOther, "From other", true, RefreshView),
            new OutcomeChip(MergeOutcome.Inserted, "Inserted", true, RefreshView),
            new OutcomeChip(MergeOutcome.Deleted, "Deleted", true, RefreshView),
            new OutcomeChip(MergeOutcome.FromTarget, "From target", false, RefreshView),
            new OutcomeChip(MergeOutcome.Identical, "Identical", false, RefreshView),
        ];
    }

    public ObservableCollection<OutcomeChip> Chips { get; }
    public ObservableCollection<string> Warnings { get; } = [];
    public ObservableCollection<MergeItemViewModel> Items { get; } = [];

    [ObservableProperty] private string _projectName = string.Empty;
    [ObservableProperty] private string _directionLabel = string.Empty;
    [ObservableProperty] private string _projectGoal = string.Empty;
    [ObservableProperty] private string _targetLabel = "Target";
    [ObservableProperty] private string _otherLabel = "Other";
    [ObservableProperty] private ICollectionView? _rowsView;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private MergeRowViewModel? _selectedRow;
    [ObservableProperty] private MergeItemViewModel? _selectedItem;
    [ObservableProperty] private SideBySide? _upperDiff;
    [ObservableProperty] private SideBySide? _lowerDiff;
    [ObservableProperty] private string _upperCaption = string.Empty;
    [ObservableProperty] private string _lowerCaption = string.Empty;
    [ObservableProperty] private string _objectHeader = "Run the merge to see the result.";
    [ObservableProperty] private string _objectNotes = string.Empty;
    [ObservableProperty] private string _resultText = string.Empty;
    [ObservableProperty] private bool _isConflictSelected;
    [ObservableProperty] private bool _canRenumber;
    [ObservableProperty] private string _renumberTo = string.Empty;
    [ObservableProperty] private string _statusText = "Open a merge project with base, A and B.";
    [ObservableProperty] private string _conflictSummary = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _exportChangedOnly = true;
    [ObservableProperty] private int _needsCount;
    [ObservableProperty] private string _needsSummary = string.Empty;

    public MergeProject? Project => _workspace.Project;

    /// <summary>The project's roles with their labels, for the add-export dialog.</summary>
    public IEnumerable<(SourceRole Role, string Label)> Roles()
        => Enum.GetValues<SourceRole>().Select(r => (r, _workspace.Project?.Source(r) is { } s && s.Label.Length > 0 ? $"{r} · {s.Label}" : r.ToString()));

    public string ExportRequestText()
        => _run is null ? "Run the merge first." : ExportRequests.Format(_run, ExportRequests.Build(_run));

    /// <summary>The source the most objects are needed from (preselected when adding an export).</summary>
    public SourceRole? MostNeededRole()
        => _run?.Needs.GroupBy(n => n.Role).OrderByDescending(g => g.Count()).Select(g => (SourceRole?)g.Key).FirstOrDefault();

    public string ImportCheckText()
        => _run is null ? "Run the merge first." : ImportCheck.Format(ImportCheck.Run(_run));

    public async Task AddExportAsync(SourceRole role, string path)
    {
        IsBusy = true;
        StatusText = $"Adding {Path.GetFileName(path)} to {role}…";
        try
        {
            ExportSource s = await Task.Run(() => _workspace.AddExport(role, path));
            StatusText = $"Added {Path.GetFileName(path)} to {role} ({s.Paths.Count} file(s)).";
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.AddExport", ex);
            StatusText = $"Could not add the export: {ex.Message}";
            IsBusy = false;
            return;
        }
        IsBusy = false;
        await RunMergeAsync();
    }

    /// <summary>Save the edited project and load it again (sources may have changed).</summary>
    public async Task SaveAndReloadProjectAsync(MergeProject project, string path)
    {
        try
        {
            project.Save(path);
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.SaveProject", ex);
            StatusText = $"Could not save the project: {ex.Message}";
            return;
        }
        await LoadProjectAsync(path);
    }

    public bool HasRun => _run is not null;

    partial void OnFilterTextChanged(string value) => RefreshView();
    partial void OnSelectedRowChanged(MergeRowViewModel? value) => ShowObject(value);
    partial void OnSelectedItemChanged(MergeItemViewModel? value) => ShowItem(value);

    public static string OutcomeGlyph(MergeOutcome o) => o switch
    {
        MergeOutcome.Conflict => "⚠",
        MergeOutcome.Merged => "⇄",
        MergeOutcome.FromOther => "→",
        MergeOutcome.Inserted => "+",
        MergeOutcome.Deleted => "−",
        MergeOutcome.FromTarget => "·",
        MergeOutcome.NeedsExport => "?",
        _ => "=",
    };

    public static string OutcomeText(MergeOutcome o) => o switch
    {
        MergeOutcome.FromOther => "From other",
        MergeOutcome.FromTarget => "From target",
        MergeOutcome.NeedsExport => "Needs export",
        _ => o.ToString(),
    };

    // ---- project ------------------------------------------------------------

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        var dlg = new OpenFileDialog { Title = "Open merge project", Filter = $"Merge projects (*{MergeProject.Extension})|*{MergeProject.Extension}" };
        if (dlg.ShowDialog() == true)
            await LoadProjectAsync(dlg.FileName);
    }

    public async Task LoadProjectAsync(string path)
    {
        IsBusy = true;
        StatusText = "Indexing sources…";
        var progress = new Progress<double>(p => Progress = p);
        try
        {
            MergeProject project = await Task.Run(() => _workspace.OpenProject(path, progress));
            ProjectName = project.Name;
            ProjectGoal = project.Goal;
            bool aIntoB = project.Direction == MergeDirection.AIntoB;
            string LabelOf(SourceRole r) => project.Source(r) is { } s ? $"{r} · {(s.Label.Length > 0 ? s.Label : Path.GetFileNameWithoutExtension(s.Path))}" : r.ToString();
            TargetLabel = LabelOf(aIntoB ? SourceRole.B : SourceRole.A);
            OtherLabel = LabelOf(aIntoB ? SourceRole.A : SourceRole.B);
            DirectionLabel = $"{OtherLabel}  →  {TargetLabel}";
            Chat.StartOver();
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.LoadProject", ex);
            StatusText = $"Could not open the project: {ex.Message}";
            IsBusy = false;
            return;
        }
        IsBusy = false;
        await RunMergeAsync();
    }

    [RelayCommand]
    private async Task RunMergeAsync()
    {
        if (_workspace.Project is null)
        {
            StatusText = "Open a merge project first.";
            return;
        }

        IsBusy = true;
        StatusText = "Merging…";
        var progress = new Progress<double>(p => Progress = p);
        try
        {
            _run = await Task.Run(() => ProjectMerger.Run(_workspace, progress));
            _workspace.LastMerge = _run;
            _rows = _run.Objects.Select(o => new MergeRowViewModel(o)).ToList();
            var view = new CollectionViewSource { Source = _rows }.View;
            view.Filter = Filter;
            RowsView = view;
            Warnings.Clear();
            foreach (string w in _run.Warnings)
                Warnings.Add(w);
            UpdateCounts();
            RefreshView();
            OnPropertyChanged(nameof(HasRun));
            SelectedRow = _rows.FirstOrDefault(r => r.Model.HasOpenConflicts) ?? _rows.FirstOrDefault(r => r.Outcome == MergeOutcome.Merged);
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.Run", ex);
            StatusText = $"Merge failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }

    private void UpdateCounts()
    {
        if (_run is null)
            return;
        foreach (OutcomeChip chip in Chips)
            chip.Count = _run.Objects.Count(o => o.Outcome == chip.Outcome);
        int total = _run.Conflicts.Count();
        ConflictSummary = total == 0 ? "No conflicts" : $"{_run.OpenConflicts} of {total} conflicts open";
        NeedsCount = _run.Needs.Count();
        NeedsSummary = NeedsCount == 0
            ? string.Empty
            : $"{NeedsCount} object(s) can only be merged once they are exported: "
              + string.Join(", ", _run.Needs.GroupBy(n => n.Role).Select(g => $"{g.Count()} from {g.Key}"))
              + ". The export request lists the Object Designer filters.";
        StatusText = $"{_run.Objects.Count:N0} objects · auto-merged {_run.AutoMergeRate:P0} of the objects both sides changed · {ConflictSummary}";
    }

    private bool Filter(object o)
    {
        var r = (MergeRowViewModel)o;
        if (!Chips.First(c => c.Outcome == r.Outcome).IsOn)
            return false;
        if (string.IsNullOrWhiteSpace(FilterText))
            return true;
        string f = FilterText.Trim();
        return r.Id.ToString().StartsWith(f, StringComparison.Ordinal) || WildcardMatcher.IsMatch(r.Name, f);
    }

    private void RefreshView() => RowsView?.Refresh();

    // ---- selection ----------------------------------------------------------

    private void ShowObject(MergeRowViewModel? row)
    {
        Items.Clear();
        if (row is null || _run is null)
        {
            ObjectHeader = "Select an object.";
            ObjectNotes = string.Empty;
            UpperDiff = LowerDiff = null;
            return;
        }

        ObjectMerge om = row.Model;
        ObjectHeader = $"{om.Key} {om.Name} — {OutcomeText(om.Outcome)}";
        ObjectNotes = string.Join("   ·   ", om.Needs.Select(n => $"needs export from {n.Role}: {n.Reason}")
            .Concat(om.Notes).Concat(om.MergedParts.Take(6).Select(p => "merged " + p)));
        Items.Add(new MergeItemViewModel(null, "Whole object: target → result"));
        foreach (MergeConflict c in om.Conflicts)
            Items.Add(new MergeItemViewModel(c, $"{c.Kind}   ·   {(c.Path.Length == 0 ? "whole object" : c.Path)}{(c.HunkCount > 1 ? $"   ·   {c.HunkCount} hunks" : "")}"));
        SelectedItem = Items.FirstOrDefault(i => i.Conflict is { IsResolved: false }) ?? Items[0];
    }

    private void ShowItem(MergeItemViewModel? item)
    {
        IsConflictSelected = item?.Conflict is not null;
        CanRenumber = false;
        UpdateProposal();
        if (item is null || SelectedRow is null || _run is null)
            return;

        ObjectMerge om = SelectedRow.Model;
        if (item.Conflict is null && om.Outcome == MergeOutcome.NeedsExport)
        {
            string b = om.Base is null ? string.Empty : ObjectReader.ReadText(om.Base);
            string other = om.Other is null ? string.Empty : ObjectReader.ReadText(om.Other);
            UpperCaption = $"Base  →  {OtherLabel} (other) — the target's version is needed to merge";
            UpperDiff = LineDiff.SideBySide(b.TrimEnd(), other.TrimEnd());
            LowerCaption = string.Empty;
            LowerDiff = null;
            ResultText = string.Empty;
            return;
        }

        if (item.Conflict is null)
        {
            string target = om.Target is null ? string.Empty : ObjectReader.ReadText(om.Target);
            string result = om.Result is null ? string.Empty : Encodings.Nav.GetString(om.Result);
            UpperCaption = $"{TargetLabel}  →  result (what changes in the target)";
            UpperDiff = LineDiff.SideBySide(target.TrimEnd(), result.TrimEnd());
            LowerCaption = string.Empty;
            LowerDiff = null;
            ResultText = string.Empty;
            return;
        }

        MergeConflict c = item.Conflict;
        UpperCaption = $"Base  →  {TargetLabel} (target)";
        LowerCaption = $"Base  →  {OtherLabel} (other)";
        UpperDiff = LineDiff.SideBySide((c.BaseText ?? string.Empty).TrimEnd(), (c.TargetText ?? string.Empty).TrimEnd());
        LowerDiff = LineDiff.SideBySide((c.BaseText ?? string.Empty).TrimEnd(), (c.OtherText ?? string.Empty).TrimEnd());
        ResultText = c.Resolution?.Kind == Resolution.Manual ? c.Resolution.Text ?? string.Empty : c.TargetThenOtherText ?? c.TargetText ?? string.Empty;

        CanRenumber = c.Kind is ConflictKind.BothInserted or ConflictKind.ObjectIdCollision;
        RenumberTo = CanRenumber ? ProjectMerger.SuggestNumber(_run, om, c)?.ToString() ?? string.Empty : string.Empty;
        UpdateProposal();
    }

    // ---- resolutions ------------------------------------------------------------

    [RelayCommand] private void TakeTarget() => Resolve(new ConflictResolution(Resolution.TakeTarget));
    [RelayCommand] private void TakeOther() => Resolve(new ConflictResolution(Resolution.TakeOther));
    [RelayCommand] private void TargetThenOther() => Resolve(new ConflictResolution(Resolution.TargetThenOther));
    [RelayCommand] private void OtherThenTarget() => Resolve(new ConflictResolution(Resolution.OtherThenTarget));
    [RelayCommand] private void DeletePart() => Resolve(new ConflictResolution(Resolution.Delete));
    [RelayCommand] private void ApplyManual() => Resolve(new ConflictResolution(Resolution.Manual, ResultText));

    [RelayCommand]
    private void RenumberOther()
    {
        if (!int.TryParse(RenumberTo, out int n) || n <= 0)
        {
            StatusText = "Enter the new number for the other side's item.";
            return;
        }
        Resolve(new ConflictResolution(Resolution.RenumberOther, n.ToString()));
    }

    [RelayCommand]
    private void Unresolve() => Resolve(null);

    private void Resolve(ConflictResolution? resolution)
    {
        if (_run is null || SelectedRow is null || SelectedItem?.Conflict is not { } conflict)
            return;

        if (resolution?.Kind == Resolution.Manual)
        {
            try
            {
                Encodings.NavStrict.GetBytes(resolution.Text ?? string.Empty);
            }
            catch (System.Text.EncoderFallbackException)
            {
                StatusText = "The text contains characters that CP850 cannot store (C/SIDE would import '?'). Remove them first.";
                return;
            }
        }

        // The same checks an AI proposal must pass; for a person's choice they only warn.
        ProposalCheckResult? check = resolution is null ? null : ProposalCheck.Run(_run, SelectedRow.Model, conflict, resolution);

        conflict.Resolution = resolution;
        MergeRowViewModel row = SelectedRow;
        int conflictIndex = row.Model.Conflicts.IndexOf(conflict);
        ProjectMerger.Remerge(_run, row.Model);

        if (_run.Objects.Count != _rows.Count)
        {
            // Renumbering added or removed objects: rebuild the list, keep the selection.
            _rows = _run.Objects.Select(o => new MergeRowViewModel(o)).ToList();
            var view = new CollectionViewSource { Source = _rows }.View;
            view.Filter = Filter;
            RowsView = view;
            row = _rows.First(r => r.Model == row.Model);
            SelectedRow = row;
        }

        row.Refresh();
        UpdateCounts();
        ShowObject(row);

        // Continue with the next open conflict of this object, else stay on the resolved one.
        SelectedItem = Items.Skip(1).FirstOrDefault(i => i.Conflict is { IsResolved: false })
                       ?? Items.ElementAtOrDefault(conflictIndex + 1) ?? Items.LastOrDefault();

        if (check is { IsValid: false })
            StatusText = $"Applied, but check it: {check.Errors.First().Message}";
    }

    /// <summary>Jump to the next object with an open conflict (F8).</summary>
    [RelayCommand]
    private void NextConflict()
    {
        if (RowsView is null)
            return;
        var visible = RowsView.Cast<MergeRowViewModel>().ToList();
        int start = SelectedRow is null ? -1 : visible.IndexOf(SelectedRow);
        MergeRowViewModel? next = visible.Skip(start + 1).FirstOrDefault(r => r.Model.HasOpenConflicts)
                                  ?? visible.Take(Math.Max(0, start)).FirstOrDefault(r => r.Model.HasOpenConflicts);
        if (next is not null)
            SelectedRow = next;
        else
            StatusText = "No open conflicts left.";
    }

    // ---- save / export --------------------------------------------------------

    [RelayCommand]
    private void SaveDecisions()
    {
        if (_run is null || _workspace.Project?.FilePath is null)
            return;
        ProjectMerger.SaveDecisions(_run, Environment.UserName);
        _workspace.Project.Save(_workspace.Project.FilePath);
        StatusText = $"{_workspace.Project.Decisions.Count} decision(s) saved to {Path.GetFileName(_workspace.Project.FilePath)}; a rerun applies them again.";
    }

    [RelayCommand]
    private void Export()
    {
        if (_run is null)
            return;
        if (_run.OpenConflicts > 0)
            StatusText = $"Note: {_run.OpenConflicts} conflict(s) are still open — their target version is exported.";

        var dlg = new SaveFileDialog
        {
            Title = "Export merged objects",
            Filter = "Text export (*.txt)|*.txt",
            FileName = $"{ProjectName}-merged.txt",
        };
        if (dlg.ShowDialog() != true)
            return;

        try
        {
            int count = MergeOutput.WriteCombined(_run, dlg.FileName, ExportChangedOnly);
            string report = Path.ChangeExtension(dlg.FileName, ".report.html");
            MergeOutput.WriteReport(_run, report);
            StatusText = $"{count:N0} object(s) exported to {Path.GetFileName(dlg.FileName)}; report: {Path.GetFileName(report)}"
                         + (_run.OpenConflicts > 0 ? $" — {_run.OpenConflicts} conflict(s) still open." : ".");
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.Export", ex);
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenReport()
    {
        if (_run is null)
            return;
        try
        {
            string file = Path.Combine(Path.GetTempPath(), $"navmerge-report-{Guid.NewGuid():N}.html");
            MergeOutput.WriteReport(_run, file);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logging.Log("Merge.Report", ex);
            StatusText = $"Could not open the report: {ex.Message}";
        }
    }
}
