using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Highlighting;
using NavObjectViewer.ViewModels;

namespace NavObjectViewer.Views;

public partial class MainWindow : Window
{
    // Segoe Fluent Icons glyphs.
    private static readonly string GlyphSun = char.ConvertFromUtf32(0xE706);   // shown in dark theme (click → light)
    private static readonly string GlyphMoon = char.ConvertFromUtf32(0xE708);  // shown in light theme (click → dark)

    private readonly MainViewModel _vm;
    private IHighlightingDefinition? _calHighlighting;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        LoadHighlighting();
        UpdateThemeGlyph();
        Loaded += OnLoaded;
        SourceInitialized += (_, _) => ApplyTitleBar();
        ThemeManager.Changed += OnThemeChanged;
        _vm.SearchCompleted += ScrollResultsToTop;
    }

    // After results repopulate, reset the tree's scroll to the top (Clear+Add keeps the
    // old offset, which otherwise clamps to the bottom of the new, shorter result set).
    private void ScrollResultsToTop()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (FindDescendant<ScrollViewer>(ResultsTree) is { } sv)
                sv.ScrollToTop();
        }), DispatcherPriority.Background);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            if (FindDescendant<T>(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    private void ApplyTitleBar()
        => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);

    private void OnThemeChanged()
    {
        LoadHighlighting();
        UpdateThemeGlyph();
        ApplyTitleBar();
        if (_vm.SelectedRow is not null)
            SetViewerText(_vm.ViewerText); // reapply so syntax colours match the new theme
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    private void UpdateThemeGlyph()
    {
        bool dark = ThemeManager.Current == ThemeManager.Mode.Dark;
        ThemeGlyph.Text = dark ? GlyphSun : GlyphMoon;
        ThemeToggleButton.ToolTip = dark ? "Switch to light theme" : "Switch to dark theme";
    }

    // Command-line auto-open: NavObjectViewer.exe "<path>" [--select-first] [--select-largest] [--search <term>]
    //   NavObjectViewer.exe project.navmerge | --compare "<left>" "<right>"
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        string[] cli = Environment.GetCommandLineArgs();
        if (cli.Length < 2)
            return;

        int ci = Array.IndexOf(cli, "--compare");
        if (ci >= 0 && ci + 2 < cli.Length)
        {
            new CompareWindow(cli[ci + 1], rightPath: cli[ci + 2]) { Owner = this }.Show();
            return;
        }

        string path = cli[1];
        if (path.EndsWith(Core.Projects.MergeProject.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            OpenProjectWindow(path);
            return;
        }

        try
        {
            if (Directory.Exists(path))
                await _vm.LoadPathAsync(path, isFolder: true);
            else if (File.Exists(path))
                await _vm.LoadPathAsync(path, isFolder: false);

            if (cli.Contains("--select-first") && _vm.RowsView is not null)
                _vm.SelectedRow = _vm.RowsView.Cast<ObjectRowViewModel>().FirstOrDefault();

            if (cli.Contains("--select-largest") && _vm.RowsView is not null)
                _vm.SelectedRow = _vm.RowsView.Cast<ObjectRowViewModel>()
                    .OrderByDescending(r => r.Model.ByteLength).FirstOrDefault();

            int si = Array.IndexOf(cli, "--search");
            if (si >= 0 && si + 1 < cli.Length)
            {
                _vm.SearchScope = SearchScopeKind.All;
                _vm.SearchQuery = cli[si + 1];
                await _vm.SearchCommand.ExecuteAsync(null);
                if (_vm.SearchNodes.Count > 0)
                    _vm.SearchNodes[0].IsExpanded = true;
            }
        }
        catch (Exception ex)
        {
            Logging.Log("OnLoaded auto-open", ex);
        }
    }

    private void LoadHighlighting()
    {
        try
        {
            _calHighlighting = CalHighlighting.Current;
            Editor.SyntaxHighlighting = _calHighlighting;
        }
        catch
        {
            // Highlighting is cosmetic; ignore load failures.
        }
    }

    // Push object text into the editor, degrading gracefully for very large or
    // very-long-line objects so rendering never hangs or throws unhandled.
    private void SetViewerText(string text)
    {
        try
        {
            bool heavy = CalHighlighting.IsHeavy(text);
            Editor.SyntaxHighlighting = heavy ? null : _calHighlighting;
            Editor.WordWrap = heavy;
            Editor.Text = text;
            Editor.ScrollToHome();
        }
        catch (Exception ex)
        {
            Logging.Log("SetViewerText", ex);
            try
            {
                Editor.SyntaxHighlighting = null;
                Editor.WordWrap = true;
                Editor.Text = $"// This object could not be displayed ({ex.GetType().Name}: {ex.Message}).";
            }
            catch { /* give up on the viewer, but never crash */ }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ViewerText):
                SetViewerText(_vm.ViewerText);
                break;

            case nameof(MainViewModel.ViewerScrollLine):
                int line = _vm.ViewerScrollLine;
                if (line > 0 && line <= Editor.Document.LineCount)
                {
                    Editor.ScrollToLine(line);
                    Editor.TextArea.Caret.Line = line;
                    Editor.TextArea.Caret.Column = 1;
                }
                break;

            case nameof(MainViewModel.SelectedRow) when _vm.SelectedRow is not null:
                ObjectsGrid.ScrollIntoView(_vm.SelectedRow);
                break;
        }
    }

    /// <summary>A project with sides A and B opens in the merge window, otherwise in the compare window.</summary>
    private void OpenProjectWindow(string path)
    {
        try
        {
            var project = Core.Projects.MergeProject.Load(path);
            bool canMerge = project.Source(Core.Projects.SourceRole.A) is not null && project.Source(Core.Projects.SourceRole.B) is not null;
            Window w = project.Kind == Core.Projects.ProjectKind.Customize ? new CustomizeWindow(path)
                : canMerge ? new MergeWindow(path) : new CompareWindow(projectPath: path);
            w.Owner = this;
            w.Show();
        }
        catch (Exception ex)
        {
            Logging.Log("OpenProjectWindow", ex);
            MessageBox.Show(this, $"Could not open the project: {ex.Message}", "Merge project", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Merge_Click(object sender, RoutedEventArgs e)
        => new MergeWindow { Owner = this }.Show();

    private void Customize_Click(object sender, RoutedEventArgs e)
        => new CustomizeWindow { Owner = this }.Show();

    private void Compare_Click(object sender, RoutedEventArgs e)
        => new CompareWindow(_vm.CurrentPath) { Owner = this }.Show();

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var objects = _vm.CheckedObjects;
        if (objects.Count == 0)
        {
            MessageBox.Show(this, "No objects are selected. Tick the checkboxes of the objects you want to export.",
                "Nothing selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new ExportDialog(objects) { Owner = this };
        dialog.ShowDialog();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm.SearchCommand.CanExecute(null))
            _vm.SearchCommand.Execute(null);
    }

    private void ResultsTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Object node → open it (Line = 0, no scroll); line node → jump to that line.
        if (ResultsTree.SelectedItem is SearchNodeViewModel node && node.Object is not null)
            _vm.JumpToLine(node.Object, node.Line);
    }
}
