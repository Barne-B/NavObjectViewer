using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NavObjectViewer.Core.Compare;
using NavObjectViewer.Core.Model;
using NavObjectViewer.Core.Models;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.ViewModels;

public sealed class ComparisonRowViewModel(ObjectComparison model)
{
    public ObjectComparison Model { get; } = model;
    public CompareStatus Status => Model.Status;
    public string TypeName => Model.Type.ToString();
    public int Id => Model.Id;
    public string Name => Model.IsRenamed ? $"{Model.Name}  (was {Model.Left!.Name})" : Model.Name;
    public string LeftVersion => Model.Left?.VersionList ?? "—";
    public string RightVersion => Model.Right?.VersionList ?? "—";
    public string Glyph => StatusGlyph(Status);
    public string StatusLabel => StatusText(Status);

    public static string StatusGlyph(CompareStatus s) => s switch
    {
        CompareStatus.Changed => "≠",
        CompareStatus.OnlyLeft => "−",
        CompareStatus.OnlyRight => "+",
        CompareStatus.MetadataOnly => "≈",
        _ => "=",
    };

    public static string StatusText(CompareStatus s) => s switch
    {
        CompareStatus.Changed => "Changed",
        CompareStatus.OnlyLeft => "Only left",
        CompareStatus.OnlyRight => "Only right",
        CompareStatus.MetadataOnly => "Metadata only",
        _ => "Identical",
    };
}

/// <summary>A status filter chip with its count.</summary>
public sealed partial class StatusChip(CompareStatus status, bool isOn, Action changed) : ObservableObject
{
    public CompareStatus Status { get; } = status;
    public string Glyph => ComparisonRowViewModel.StatusGlyph(Status);
    public string Label => ComparisonRowViewModel.StatusText(Status);

    [ObservableProperty] private bool _isOn = isOn;
    [ObservableProperty] private int _count;

    partial void OnIsOnChanged(bool value) => changed();
}

/// <summary>One semantic change of the selected object, or the whole object.</summary>
public sealed class ChangeItemViewModel(NodeDiff? diff, string label)
{
    public NodeDiff? Diff { get; } = diff;
    public string Label { get; } = label;
    public string Glyph => Diff?.Kind switch
    {
        DiffKind.Added => "+",
        DiffKind.Removed => "−",
        DiffKind.Changed => "≠",
        _ => "◇",
    };
    public string KindName => Diff?.Kind.ToString() ?? "Object";
}

public sealed record PairOption(string Label, SourceRole Left, SourceRole Right)
{
    public override string ToString() => Label;
}

public partial class CompareViewModel : ObservableObject
{
    private const string LeftAlias = "left";
    private const string RightAlias = "right";

    private readonly Workspace _workspace = new();
    private List<ComparisonRowViewModel> _all = [];
    private ObjectDiff? _currentDiff;
    private CancellationTokenSource? _diffCts;

    public CompareViewModel()
    {
        Chips =
        [
            new StatusChip(CompareStatus.Changed, true, RefreshView),
            new StatusChip(CompareStatus.OnlyLeft, true, RefreshView),
            new StatusChip(CompareStatus.OnlyRight, true, RefreshView),
            new StatusChip(CompareStatus.MetadataOnly, false, RefreshView),
            new StatusChip(CompareStatus.Identical, false, RefreshView),
        ];
        TypeFilters = ["All types", .. new[]
        {
            NavObjectType.Table, NavObjectType.Page, NavObjectType.Report, NavObjectType.Codeunit,
            NavObjectType.XMLport, NavObjectType.Query, NavObjectType.MenuSuite, NavObjectType.Form, NavObjectType.Dataport,
        }.Select(t => t.ToString())];
    }

    public ObservableCollection<StatusChip> Chips { get; }
    public ObservableCollection<string> TypeFilters { get; }
    public ObservableCollection<PairOption> PairOptions { get; } = [];
    public ObservableCollection<ChangeItemViewModel> Changes { get; } = [];

    [ObservableProperty] private string _leftPath = string.Empty;
    [ObservableProperty] private string _rightPath = string.Empty;
    [ObservableProperty] private string _leftLabel = "Left";
    [ObservableProperty] private string _rightLabel = "Right";
    [ObservableProperty] private MergeProject? _project;
    [ObservableProperty] private PairOption? _selectedPair;
    [ObservableProperty] private ICollectionView? _rowsView;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private string _selectedType = "All types";
    [ObservableProperty] private ComparisonRowViewModel? _selectedRow;
    [ObservableProperty] private ChangeItemViewModel? _selectedChange;
    [ObservableProperty] private SideBySide? _currentSideBySide;
    [ObservableProperty] private string _diffHeader = "Select an object to see its differences.";
    [ObservableProperty] private string _diffLeftCaption = string.Empty;
    [ObservableProperty] private string _diffRightCaption = string.Empty;
    [ObservableProperty] private bool _ignoreVersionList;
    [ObservableProperty] private string _statusText = "Choose two exports (or open a merge project) and press Compare.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private int _visibleCount;
    [ObservableProperty] private int _totalCount;

    public bool HasProject => Project is not null;
    public string ProjectTitle => Project is null ? string.Empty : $"{Project.Name}";
    public string ProjectGoal => Project?.Goal ?? string.Empty;

    partial void OnProjectChanged(MergeProject? value)
    {
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(ProjectTitle));
        OnPropertyChanged(nameof(ProjectGoal));
    }

    partial void OnFilterTextChanged(string value) => RefreshView();
    partial void OnSelectedTypeChanged(string value) => RefreshView();
    partial void OnSelectedRowChanged(ComparisonRowViewModel? value) => _ = LoadDiffAsync(value);
    partial void OnSelectedChangeChanged(ChangeItemViewModel? value) => ShowChange(value);
    partial void OnIgnoreVersionListChanged(bool value) => _ = LoadDiffAsync(SelectedRow);

    partial void OnSelectedPairChanged(PairOption? value)
    {
        if (value is null || Project is null)
            return;
        LeftPath = Project.ResolvePath(Project.Source(value.Left)!);
        RightPath = Project.ResolvePath(Project.Source(value.Right)!);
        LeftLabel = LabelOf(value.Left);
        RightLabel = LabelOf(value.Right);
        _ = CompareAsync();
    }

    private string LabelOf(SourceRole role)
    {
        ProjectSource? s = Project?.Source(role);
        return s is null ? role.ToString() : $"{role} · {(s.Label.Length > 0 ? s.Label : Path.GetFileName(s.Path))}";
    }

    // ---- source selection -------------------------------------------------

    [RelayCommand] private void BrowseLeftFile() => LeftPath = PickFile() ?? LeftPath;
    [RelayCommand] private void BrowseRightFile() => RightPath = PickFile() ?? RightPath;
    [RelayCommand] private void BrowseLeftFolder() => LeftPath = PickFolder() ?? LeftPath;
    [RelayCommand] private void BrowseRightFolder() => RightPath = PickFolder() ?? RightPath;

    [RelayCommand]
    private async Task SwapAsync()
    {
        (LeftPath, RightPath) = (RightPath, LeftPath);
        (LeftLabel, RightLabel) = (RightLabel, LeftLabel);
        if (_all.Count > 0)
            await CompareAsync();
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        var dlg = new OpenFileDialog { Title = "Open merge project", Filter = $"Merge projects (*{MergeProject.Extension})|*{MergeProject.Extension}" };
        if (dlg.ShowDialog() == true)
            await LoadProjectAsync(dlg.FileName);
    }

    public async Task LoadProjectAsync(string path)
    {
        try
        {
            MergeProject project = MergeProject.Load(path);
            Project = project;
            PairOptions.Clear();
            bool hasBase = project.Source(SourceRole.Base) is not null;
            bool hasA = project.Source(SourceRole.A) is not null;
            bool hasB = project.Source(SourceRole.B) is not null;
            if (hasBase && hasA) PairOptions.Add(new PairOption("Base ↔ A  (what A changed)", SourceRole.Base, SourceRole.A));
            if (hasBase && hasB) PairOptions.Add(new PairOption("Base ↔ B  (what B changed)", SourceRole.Base, SourceRole.B));
            if (hasA && hasB) PairOptions.Add(new PairOption("A ↔ B", SourceRole.A, SourceRole.B));
            SelectedPair = PairOptions.FirstOrDefault();
            if (SelectedPair is null)
                StatusText = "The project needs at least two sources.";
        }
        catch (Exception ex)
        {
            Logging.Log("LoadProject", ex);
            StatusText = $"Could not open project: {ex.Message}";
        }
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save merge project",
            Filter = $"Merge projects (*{MergeProject.Extension})|*{MergeProject.Extension}",
            FileName = "Merge" + MergeProject.Extension,
        };
        if (dlg.ShowDialog() != true)
            return;

        var project = new MergeProject { Name = Path.GetFileNameWithoutExtension(dlg.FileName) };
        if (LeftPath.Length > 0)
            project.Sources.Add(new ProjectSource { Role = SourceRole.Base, Label = Path.GetFileNameWithoutExtension(LeftPath), Path = LeftPath });
        if (RightPath.Length > 0)
            project.Sources.Add(new ProjectSource { Role = SourceRole.B, Label = Path.GetFileNameWithoutExtension(RightPath), Path = RightPath });
        project.Save(dlg.FileName);
        StatusText = $"Project saved to {dlg.FileName}. Add side A, goal and rules in the file (editor coming next).";
        await LoadProjectAsync(dlg.FileName);
    }

    // ---- compare ------------------------------------------------------------

    [RelayCommand]
    private async Task CompareAsync()
    {
        if (string.IsNullOrWhiteSpace(LeftPath) || string.IsNullOrWhiteSpace(RightPath))
        {
            StatusText = "Choose a left and a right export first.";
            return;
        }

        IsBusy = true;
        StatusText = "Indexing…";
        var progress = new Progress<double>(p => Progress = p);
        try
        {
            string left = LeftPath, right = RightPath;
            List<ObjectComparison> result = await Task.Run(() =>
            {
                ExportSource l = _workspace.Open(left, LeftAlias, progress);
                ExportSource r = _workspace.Open(right, RightAlias, progress);
                return ProjectComparer.Compare(l.Objects, r.Objects);
            });

            _all = result.Select(c => new ComparisonRowViewModel(c)).ToList();
            foreach (StatusChip chip in Chips)
                chip.Count = _all.Count(r => r.Status == chip.Status);
            TotalCount = _all.Count;

            var view = new CollectionViewSource { Source = _all }.View;
            view.Filter = Filter;
            RowsView = view;
            RefreshView();
            SelectedRow = null;
            StatusText = $"{_all.Count:N0} objects compared — {Chips[0].Count:N0} changed, {Chips[1].Count:N0} only left, {Chips[2].Count:N0} only right.";
        }
        catch (Exception ex)
        {
            Logging.Log("Compare", ex);
            StatusText = $"Compare failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }

    private bool Filter(object o)
    {
        var r = (ComparisonRowViewModel)o;
        if (!Chips.First(c => c.Status == r.Status).IsOn)
            return false;
        if (SelectedType != "All types" && r.TypeName != SelectedType)
            return false;
        if (string.IsNullOrWhiteSpace(FilterText))
            return true;
        string f = FilterText.Trim();
        return r.Id.ToString().StartsWith(f, StringComparison.Ordinal)
               || Core.Services.WildcardMatcher.IsMatch(r.Model.Name, f);
    }

    private void RefreshView()
    {
        RowsView?.Refresh();
        VisibleCount = RowsView?.Cast<object>().Count() ?? 0;
    }

    // ---- diff ---------------------------------------------------------------

    private async Task LoadDiffAsync(ComparisonRowViewModel? row)
    {
        _diffCts?.Cancel();
        _diffCts = new CancellationTokenSource();
        CancellationToken ct = _diffCts.Token;

        Changes.Clear();
        CurrentSideBySide = null;
        _currentDiff = null;
        if (row is null)
        {
            DiffHeader = "Select an object to see its differences.";
            return;
        }

        ObjectComparison c = row.Model;
        DiffHeader = $"{c.Type} {c.Id} {c.Name} — {row.StatusLabel}";
        DiffLeftCaption = LeftLabel;
        DiffRightCaption = RightLabel;
        bool ignoreVersion = IgnoreVersionList;

        try
        {
            (ObjectDiff? diff, string leftText, string rightText) = await Task.Run(() =>
            {
                ExportSource l = _workspace.Get(LeftAlias);
                ExportSource r = _workspace.Get(RightAlias);
                CalObject? lo = c.Left is null ? null : l.Parse(c.Left);
                CalObject? ro = c.Right is null ? null : r.Parse(c.Right);
                ObjectDiff? d = lo is not null && ro is not null
                    ? SemanticDiff.Compare(lo, ro, new DiffOptions { IgnoreVersionList = ignoreVersion })
                    : null;
                return (d, lo is null ? string.Empty : WithoutLayouts(lo), ro is null ? string.Empty : WithoutLayouts(ro));
            }, ct);

            if (ct.IsCancellationRequested)
                return;

            _currentDiff = diff;
            _wholeLeft = leftText;
            _wholeRight = rightText;
            Changes.Add(new ChangeItemViewModel(null, "Whole object"));
            if (diff is not null)
                foreach (NodeDiff d in diff.Changes)
                    Changes.Add(new ChangeItemViewModel(d, Describe(d)));

            // Start on the first real change; Version List and documentation edits are the least interesting.
            SelectedChange = Changes.Skip(1).FirstOrDefault(ch =>
                                 ch.Diff!.Node.Parent?.Key != "OBJECT-PROPERTIES" && ch.Diff.NodeKind != CalNodeKind.Documentation)
                             ?? (Changes.Count > 1 ? Changes[1] : Changes[0]);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logging.Log("LoadDiff", ex);
            DiffHeader = $"Could not diff {c.Type} {c.Id}: {ex.Message}";
        }
    }

    private string _wholeLeft = string.Empty;
    private string _wholeRight = string.Empty;

    private void ShowChange(ChangeItemViewModel? item)
    {
        if (item is null)
        {
            CurrentSideBySide = null;
            return;
        }

        string left, right;
        if (item.Diff is null || _currentDiff is null)
        {
            left = _wholeLeft;
            right = _wholeRight;
        }
        else
        {
            left = _currentDiff.LeftText(item.Diff);
            right = _currentDiff.RightText(item.Diff);
        }

        CurrentSideBySide = LineDiff.SideBySide(left.TrimEnd('\r', '\n'), right.TrimEnd('\r', '\n'));
    }

    /// <summary>Readable label for a change, e.g. "Field 10 Country/Region Code" or "Procedure PostLines@12".</summary>
    private static string Describe(NodeDiff d)
    {
        CalNode n = d.Node;
        string section = n.Parent?.Kind == CalNodeKind.Property ? n.Parent.Key : n.Parent?.Key ?? string.Empty;
        string what = n.Kind switch
        {
            CalNodeKind.Procedure => $"Procedure {n.Key}",
            CalNodeKind.Variables => "Global variables",
            CalNodeKind.Documentation => "Documentation trigger",
            CalNodeKind.Property => $"Property {n.Key}",
            CalNodeKind.Element => section switch
            {
                "FIELDS" => $"Field {n.Key}{(n.Name is null ? "" : " " + n.Name)}",
                "KEYS" => $"Key {n.Key}",
                "CONTROLS" => $"Control {n.Key}",
                "ActionList" => $"Action {n.Key}",
                "DATASET" or "DATAITEMS" => $"Data item {n.Key}",
                "ELEMENTS" => $"Element {n.Key}",
                "MENUNODES" => $"Menu node {n.Key}",
                _ => $"{section} {n.Key}",
            },
            CalNodeKind.Section => $"Section {n.Key}",
            _ => n.Path,
        };
        return $"{what}   ·   {d.Path}";
    }

    /// <summary>Object text with RDLDATA/WORDLAYOUT payloads replaced by a one-line placeholder.</summary>
    private static string WithoutLayouts(CalObject obj)
    {
        var sb = new StringBuilder();
        Append(obj, obj.Root, sb);
        return sb.ToString();

        static void Append(CalObject obj, CalNode node, StringBuilder sb)
        {
            if (node.Kind == CalNodeKind.Raw)
            {
                sb.Append($"    [layout data: {node.Length:N0} bytes]\r\n");
                return;
            }
            if (node.IsLeaf)
            {
                sb.Append(obj.GetText(node));
                return;
            }
            foreach (CalNode child in node.Children)
                Append(obj, child, sb);
        }
    }

    private static string? PickFile()
    {
        var dlg = new OpenFileDialog { Title = "Choose a C/AL export", Filter = "Text exports (*.txt)|*.txt|All files (*.*)|*.*" };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private static string? PickFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder of C/AL exports" };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }
}
