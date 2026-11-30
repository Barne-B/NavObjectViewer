using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Views;

/// <summary>Edits a merge project: name, goal, direction, the three sources and the rules.</summary>
public partial class ProjectSettingsDialog : Window
{
    public sealed partial class SourceEdit : ObservableObject
    {
        public required SourceRole Role { get; init; }
        public required string Hint { get; init; }
        public List<string> AdditionalPaths { get; init; } = [];
        public string RoleName => Role.ToString();
        public string AdditionalInfo => AdditionalPaths.Count == 0 ? string.Empty : $"+ {AdditionalPaths.Count} supplementary export(s)";

        [ObservableProperty] private string _label = string.Empty;
        [ObservableProperty] private string _path = string.Empty;
        [ObservableProperty] private bool _complete;
    }

    private readonly MergeProject _project;
    private readonly List<SourceEdit> _sources;

    public ProjectSettingsDialog(MergeProject project)
    {
        InitializeComponent();
        _project = project;
        FileText.Text = project.FilePath ?? string.Empty;
        NameBox.Text = project.Name;
        GoalBox.Text = project.Goal;
        AiEnabledBox.IsChecked = project.AiEnabled;
        DirectionBox.SelectedIndex = project.Direction == MergeDirection.AIntoB ? 0 : 1;
        VersionTagBox.Text = project.Rules.VersionTag;
        MarkerBox.Text = project.Rules.ModificationMarker;
        RangesABox.Text = string.Join(", ", project.Rules.IdRangesA);
        RangesBBox.Text = string.Join(", ", project.Rules.IdRangesB);

        _sources =
        [
            Edit(SourceRole.Base, "Common ancestor: the standard objects both sides started from (same CU)."),
            Edit(SourceRole.A, "First modified version, e.g. the add-on (standard + add-on)."),
            Edit(SourceRole.B, "Second modified version, e.g. the customer database."),
        ];
        SourcesList.ItemsSource = _sources;
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
    }

    private SourceEdit Edit(SourceRole role, string hint)
    {
        ProjectSource? s = _project.Source(role);
        return new SourceEdit
        {
            Role = role,
            Hint = hint,
            Label = s?.Label ?? string.Empty,
            Path = s?.Path ?? string.Empty,
            Complete = s?.Complete ?? false,
            AdditionalPaths = s?.AdditionalPaths.ToList() ?? [],
        };
    }

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not SourceEdit s)
            return;
        var dlg = new OpenFileDialog { Title = $"Export for {s.Role}", Filter = "Text exports (*.txt)|*.txt|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true)
            s.Path = dlg.FileName;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not SourceEdit s)
            return;
        var dlg = new OpenFolderDialog { Title = $"Folder of exports for {s.Role}" };
        if (dlg.ShowDialog(this) == true)
            s.Path = dlg.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sources[1].Path) || string.IsNullOrWhiteSpace(_sources[2].Path))
        {
            MessageBox.Show(this, "Sources A and B are required (Base is strongly recommended).", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _project.Name = NameBox.Text.Trim();
        _project.Goal = GoalBox.Text.Trim();
        _project.AiEnabled = AiEnabledBox.IsChecked == true;
        _project.Direction = DirectionBox.SelectedIndex == 1 ? MergeDirection.BIntoA : MergeDirection.AIntoB;
        _project.Rules.VersionTag = VersionTagBox.Text.Trim();
        _project.Rules.ModificationMarker = MarkerBox.Text.Trim();
        _project.Rules.IdRangesA = Split(RangesABox.Text);
        _project.Rules.IdRangesB = Split(RangesBBox.Text);

        _project.Sources = _sources
            .Where(s => !string.IsNullOrWhiteSpace(s.Path))
            .Select(s => new ProjectSource
            {
                Role = s.Role,
                Label = s.Label.Trim(),
                Path = s.Path.Trim().Trim('"'),
                Complete = s.Complete,
                AdditionalPaths = s.AdditionalPaths,
            })
            .ToList();
        DialogResult = true;
    }

    private static List<string> Split(string text)
        => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
