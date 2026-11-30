using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using System.IO;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.ViewModels;

namespace NavObjectViewer.Views;

public partial class MergeWindow : Window
{
    private readonly MergeViewModel _vm = new();

    public MergeWindow(string? projectPath = null)
    {
        InitializeComponent();
        DataContext = _vm;

        InputBindings.Add(new KeyBinding(_vm.NextConflictCommand, Key.F8, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => UpperView.NextDifference()), Key.F7, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => UpperView.PreviousDifference()), Key.F7, ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(_vm.TakeTargetCommand, Key.Left, ModifierKeys.Alt));
        InputBindings.Add(new KeyBinding(_vm.TakeOtherCommand, Key.Right, ModifierKeys.Alt));
        InputBindings.Add(new KeyBinding(_vm.ProposeCommand, Key.P, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() =>
        {
            _vm.IsChatOpen = true;
            Dispatcher.BeginInvoke(() => ChatInputBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        }), Key.I, ModifierKeys.Control));

        _vm.ManualEditorRequested += () => ManualExpander.IsExpanded = true;
        _vm.ChatItems.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is null)
                return;
            foreach (ChatItemViewModel item in e.NewItems)
                item.PropertyChanged += (_, _) => ChatScroll.ScrollToEnd();
            ChatScroll.ScrollToEnd();
        };

        UpperView.HunkChanged += (i, n) => HunkLabel.Text = n == 0 ? "no diff" : $"{i} / {n}";
        ResultEditor.SyntaxHighlighting = CalHighlighting.Current;
        _vm.PropertyChanged += OnViewModelPropertyChanged;

        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= OnThemeChanged;

        if (!string.IsNullOrEmpty(projectPath))
            Loaded += async (_, _) => await _vm.LoadProjectAsync(projectPath);
    }

    private void OnThemeChanged()
    {
        NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        ResultEditor.SyntaxHighlighting = CalHighlighting.Current;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MergeViewModel.ResultText):
                ResultEditor.Text = _vm.ResultText;
                break;
            case nameof(MergeViewModel.SelectedRow) when _vm.SelectedRow is not null:
                ObjectsGrid.ScrollIntoView(_vm.SelectedRow);
                break;
        }
    }

    private void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            return;
        e.Handled = true;
        _vm.SendChatCommand.Execute(null);
    }

    private void AiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (new AiSettingsDialog(Ai.AiSettings.Load()) { Owner = this }.ShowDialog() == true)
            _vm.ReloadAiSettings();
    }

    private void ApplyManual_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResultText = ResultEditor.Text;
        _vm.ApplyManualCommand.Execute(null);
    }

    private async void NewProject_Click(object sender, RoutedEventArgs e)
    {
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Create merge project",
            Filter = $"Merge projects (*{MergeProject.Extension})|*{MergeProject.Extension}",
            FileName = "Merge" + MergeProject.Extension,
        };
        if (save.ShowDialog(this) != true)
            return;

        var project = new MergeProject { Name = Path.GetFileNameWithoutExtension(save.FileName) };
        if (new ProjectSettingsDialog(project) { Owner = this }.ShowDialog() == true)
            await _vm.SaveAndReloadProjectAsync(project, save.FileName);
    }

    private async void ProjectSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project?.FilePath is not { } path)
        {
            NewProject_Click(sender, e);
            return;
        }
        MergeProject copy = MergeProject.Load(path); // edit a copy; the open one stays intact on cancel
        if (new ProjectSettingsDialog(copy) { Owner = this }.ShowDialog() == true)
            await _vm.SaveAndReloadProjectAsync(copy, path);
    }

    private void AddExport_Click(object sender, RoutedEventArgs e) => ShowAddExport(null);

    private async void ShowAddExport(string? path)
    {
        if (_vm.Project is null)
        {
            MessageBox.Show(this, "Open or create a merge project first.", "Add export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new AddExportDialog(_vm.Roles().Select(r => new AddExportDialog.RoleOption(r.Role, r.Label)), _vm.MostNeededRole(), path)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() == true)
            await _vm.AddExportAsync(dialog.Role, dialog.ExportPath);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            string file = files[0];
            if (file.EndsWith(MergeProject.Extension, StringComparison.OrdinalIgnoreCase))
                _ = _vm.LoadProjectAsync(file);
            else
                ShowAddExport(file);
        }
    }

    private void ExportRequest_Click(object sender, RoutedEventArgs e)
        => new TextReportDialog("Export request", "Objects to export",
            "Export these objects as text (.txt) from the named database — e.g. over remote desktop — and add the file to the source.",
            _vm.ExportRequestText(), "Add export…", () => ShowAddExport(null)) { Owner = this }.ShowDialog();

    private void ImportCheck_Click(object sender, RoutedEventArgs e)
        => new TextReportDialog("Import check", "Pre-import check",
            "What would fail or surprise when the result is imported on the customer system, and how to import and compile it.",
            _vm.ImportCheckText()) { Owner = this }.ShowDialog();

    private void NextDiff_Click(object sender, RoutedEventArgs e) => UpperView.NextDifference();

    private void PrevDiff_Click(object sender, RoutedEventArgs e) => UpperView.PreviousDifference();
}
