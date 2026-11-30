using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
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

    private void ApplyManual_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResultText = ResultEditor.Text;
        _vm.ApplyManualCommand.Execute(null);
    }

    private void NextDiff_Click(object sender, RoutedEventArgs e) => UpperView.NextDifference();

    private void PrevDiff_Click(object sender, RoutedEventArgs e) => UpperView.PreviousDifference();
}
