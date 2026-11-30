using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using NavObjectViewer.ViewModels;

namespace NavObjectViewer.Views;

public partial class CompareWindow : Window
{
    private readonly CompareViewModel _vm = new();

    public CompareWindow(string? leftPath = null, string? projectPath = null, string? rightPath = null)
    {
        InitializeComponent();
        DataContext = _vm;
        InputBindings.Add(new KeyBinding(new RelayCommand(() => DiffView.NextDifference()), Key.F7, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => DiffView.PreviousDifference()), Key.F7, ModifierKeys.Shift));

        DiffView.HunkChanged += (i, n) => HunkLabel.Text = n == 0 ? "no diff" : $"{i} / {n}";
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= OnThemeChanged;

        if (!string.IsNullOrEmpty(leftPath))
            _vm.LeftPath = leftPath;
        if (!string.IsNullOrEmpty(projectPath))
            Loaded += async (_, _) => await _vm.LoadProjectAsync(projectPath);
        else if (!string.IsNullOrEmpty(leftPath) && !string.IsNullOrEmpty(rightPath))
        {
            _vm.RightPath = rightPath;
            Loaded += async (_, _) =>
            {
                await _vm.CompareCommand.ExecuteAsync(null);
                _vm.SelectedRow = _vm.RowsView?.Cast<ComparisonRowViewModel>().FirstOrDefault();
            };
        }
    }

    private void OnThemeChanged() => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CompareViewModel.SelectedRow) && _vm.SelectedRow is not null)
            ComparisonsGrid.ScrollIntoView(_vm.SelectedRow);
    }

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Project?.FilePath is { } path)
            new MergeWindow(path) { Owner = Owner ?? this }.Show();
    }

    private void NextDiff_Click(object sender, RoutedEventArgs e) => DiffView.NextDifference();

    private void PrevDiff_Click(object sender, RoutedEventArgs e) => DiffView.PreviousDifference();
}
