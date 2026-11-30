using System.IO;
using System.Windows;
using Microsoft.Win32;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Views;

public partial class AddExportDialog : Window
{
    public sealed record RoleOption(SourceRole Role, string Label);

    public AddExportDialog(IEnumerable<RoleOption> roles, SourceRole? preselect = null, string? path = null)
    {
        InitializeComponent();
        var list = roles.ToList();
        RoleBox.ItemsSource = list;
        RoleBox.SelectedItem = list.FirstOrDefault(r => r.Role == preselect) ?? list.FirstOrDefault();
        PathBox.Text = path ?? string.Empty;
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
    }

    public SourceRole Role => ((RoleOption)RoleBox.SelectedItem).Role;
    public string ExportPath => PathBox.Text.Trim().Trim('"');

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose the exported objects", Filter = "Text exports (*.txt)|*.txt|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true)
            PathBox.Text = dlg.FileName;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (RoleBox.SelectedItem is null || !File.Exists(ExportPath))
        {
            MessageBox.Show(this, "Choose a source and an existing export file.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
