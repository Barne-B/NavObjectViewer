using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.AvalonEdit.Document;
using Microsoft.Win32;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Projects;
using NavObjectViewer.ViewModels;

namespace NavObjectViewer.Views;

public partial class CustomizeWindow : Window
{
    private readonly CustomizeViewModel _vm = new();
    private bool _loadingEditor;

    public CustomizeWindow(string? projectPath = null)
    {
        InitializeComponent();
        DataContext = _vm;
        Editor.SyntaxHighlighting = CalHighlighting.Current;
        Editor.TextChanged += (_, _) =>
        {
            if (!_loadingEditor)
                _vm.EditorChanged(Editor.Text);
        };
        _vm.ConfirmDiscard = () => Confirm("The editor has unsaved edits. Open the other object and lose them?");
        _vm.EditorReloaded += () =>
        {
            _loadingEditor = true;
            int line = Editor.TextArea.Caret.Line;
            Editor.Text = _vm.EditorText;
            Editor.TextArea.Caret.Line = Math.Min(line, Editor.Document.LineCount);
            Editor.ScrollTo(Editor.TextArea.Caret.Line, 1);
            _loadingEditor = false;
        };

        InputBindings.Add(new KeyBinding(new RelayCommand(Save), Key.S, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(BeginInline), Key.K, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => _vm.IsDiffMode = !_vm.IsDiffMode), Key.D, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() =>
        {
            _vm.Chat.IsOpen = true;
            ChatPanel.FocusInput();
        }), Key.I, ModifierKeys.Control));

        LiveMcp.Register(this, _vm.Workspace);
        LiveMcp.Changed += UpdateLiveChip;
        UpdateLiveChip();

        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) =>
        {
            ThemeManager.Changed -= OnThemeChanged;
            LiveMcp.Changed -= UpdateLiveChip;
        };
        Closing += OnClosing;

        if (!string.IsNullOrEmpty(projectPath))
            Loaded += async (_, _) => await _vm.LoadProjectAsync(projectPath);
    }

    private void OnThemeChanged()
    {
        NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        Editor.SyntaxHighlighting = CalHighlighting.Current;
    }

    private void UpdateLiveChip()
    {
        bool attached = LiveMcp.Clients > 0 && LiveMcp.Active == _vm.Workspace;
        LiveChip.Visibility = attached ? Visibility.Visible : Visibility.Collapsed;
        LiveText.Text = LiveMcp.Clients == 1 ? "MCP client attached" : $"{LiveMcp.Clients} MCP clients";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsEditorDirty && !Confirm("The editor has unsaved edits. Close anyway and lose them?"))
            e.Cancel = true;
    }

    private bool Confirm(string question)
        => MessageBox.Show(this, question, "Customize", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    // ---- project -----------------------------------------------------------------------

    private async void NewProject_Click(object sender, RoutedEventArgs e)
    {
        var save = new SaveFileDialog
        {
            Title = "Create customize project",
            Filter = $"Projects (*{MergeProject.Extension})|*{MergeProject.Extension}",
            FileName = "Customize" + MergeProject.Extension,
        };
        if (save.ShowDialog(this) != true)
            return;
        var project = new MergeProject { Kind = ProjectKind.Customize, Name = Path.GetFileNameWithoutExtension(save.FileName) };
        if (new CustomizeSettingsDialog(project) { Owner = this }.ShowDialog() == true)
            await _vm.SaveAndReloadProjectAsync(project, save.FileName);
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Title = "Open customize project", Filter = $"Projects (*{MergeProject.Extension})|*{MergeProject.Extension}" };
        if (open.ShowDialog(this) == true)
            await _vm.LoadProjectAsync(open.FileName);
    }

    private async void ProjectSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project?.FilePath is not { } path)
        {
            NewProject_Click(sender, e);
            return;
        }
        MergeProject copy = MergeProject.Load(path); // edit a copy; the open one stays intact on cancel
        if (new CustomizeSettingsDialog(copy) { Owner = this }.ShowDialog() == true)
            await _vm.SaveAndReloadProjectAsync(copy, path);
    }

    private async void AddExport_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project is null)
            return;
        var open = new OpenFileDialog { Title = "Add exported objects", Filter = "Text exports (*.txt)|*.txt|All files (*.*)|*.*" };
        if (open.ShowDialog(this) == true)
            await _vm.AddExportAsync(open.FileName);
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
            return;
        string file = files[0];
        if (file.EndsWith(MergeProject.Extension, StringComparison.OrdinalIgnoreCase))
            await _vm.LoadProjectAsync(file);
        else if (_vm.Project is not null)
            await _vm.AddExportAsync(file);
    }

    // ---- objects ------------------------------------------------------------------------

    private void NewObject_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project is null)
            return;
        var dialog = new NewObjectDialog(_vm.FreeIds) { Owner = this };
        if (dialog.ShowDialog() == true)
            _vm.CreateObject(dialog.ObjectType, dialog.ObjectId, dialog.ObjectName);
    }

    private void Save()
    {
        if (_vm.IsEditorDirty)
            _vm.SaveEditor(Editor.Text);
    }

    private void SaveEditor_Click(object sender, RoutedEventArgs e) => Save();

    private void RevertEditor_Click(object sender, RoutedEventArgs e) => _vm.RevertEditor();

    private void AcceptAnyway_Click(object sender, RoutedEventArgs e)
    {
        if (Confirm($"Accept {_vm.CurrentTitle.Trim()} although its checks report:\n\n{_vm.CurrentChecks}\n\nOnly do this when you know the checks cannot see the reason (e.g. a field in an object that is in no export)."))
            _vm.AcceptAnyway();
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        if (Confirm($"Drop the whole change of {_vm.CurrentTitle.Trim()}, including accepted edits? The object goes back to the export."))
            _vm.Revert();
    }

    // ---- inline AI edit --------------------------------------------------------------------

    private void InlineEdit_Click(object sender, RoutedEventArgs e) => BeginInline();

    private void BeginInline()
    {
        if (!_vm.HasCurrent)
            return;
        if (_vm.IsEditorDirty)
        {
            _vm.StatusText = "Save or undo your edits first (Ctrl+S): the inline edit works on the stored text.";
            return;
        }
        TextDocument doc = Editor.Document;
        int first = doc.GetLineByOffset(Editor.SelectionStart).LineNumber - 1;
        int end = Editor.SelectionStart + Editor.SelectionLength;
        DocumentLine lastLine = doc.GetLineByOffset(Math.Min(end, doc.TextLength));
        int last = lastLine.LineNumber - 1;
        if (Editor.SelectionLength > 0 && end == lastLine.Offset && last > first)
            last--; // a selection that ends at the start of a line does not include that line
        _vm.IsDiffMode = false;
        _vm.BeginInline(first, last);
        Dispatcher.BeginInvoke(() => InlineBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void InlineBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.RunInlineCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _vm.DiscardInlineCommand.Execute(null);
            Editor.Focus();
        }
    }

    // ---- export, compile ---------------------------------------------------------------------

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project is null)
            return;
        if (_vm.AcceptedCount == 0)
        {
            MessageBox.Show(this, _vm.PendingCount > 0
                    ? $"{_vm.PendingCount} change(s) wait for review. Accept them first: only accepted changes are exported."
                    : "There are no changes to export yet.",
                "Export changes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var save = new SaveFileDialog
        {
            Title = "Export accepted changes",
            Filter = "Text export (*.txt)|*.txt",
            FileName = $"{_vm.Project.Name} {DateTime.Now:yyyy-MM-dd}.txt",
        };
        if (save.ShowDialog(this) == true)
            _vm.ExportTo(save.FileName, perObject: false);
    }

    private void ImportSteps_Click(object sender, RoutedEventArgs e)
        => new TextReportDialog("Import steps", "Import and compile in C/SIDE",
            "Import the exported .txt on the customer system (e.g. over remote desktop) and compile exactly these objects. Paste compile errors back here.",
            _vm.ImportInstructions()) { Owner = this }.ShowDialog();

    private void PasteError_Click(object sender, RoutedEventArgs e)
    {
        string text = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
        if (text.Trim().Length == 0)
        {
            MessageBox.Show(this, "Copy the error in the C/SIDE error dialog with Ctrl+C first, then click again.", "Paste C/SIDE error",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _vm.AddPastedErrors(text);
    }

    private void GoToError_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CompileErrorRow row })
            _vm.GoToError(row);
    }
}
