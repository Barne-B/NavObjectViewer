using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Projects;

namespace NavObjectViewer.Views;

/// <summary>Edits a customize project: name, goal, the database export, rules and the optional finsql target.</summary>
public partial class CustomizeSettingsDialog : Window
{
    private readonly MergeProject _project;
    private readonly List<string> _additional;

    public CustomizeSettingsDialog(MergeProject project)
    {
        InitializeComponent();
        _project = project;
        FileText.Text = project.FilePath ?? string.Empty;
        NameBox.Text = project.Name;
        GoalBox.Text = project.Goal;
        AiEnabledBox.IsChecked = project.AiEnabled;

        ProjectSource? db = project.Source(SourceRole.B);
        DbLabelBox.Text = db?.Label ?? string.Empty;
        DbPathBox.Text = db?.Path ?? string.Empty;
        CompleteBox.IsChecked = db?.Complete ?? false;
        _additional = db?.AdditionalPaths.ToList() ?? [];
        AdditionalText.Text = _additional.Count == 0 ? string.Empty : $"+ {_additional.Count} supplementary export(s)";

        ProjectRules r = project.Rules;
        RangesBox.Text = string.Join(", ", r.IdRangesB);
        MarkerBox.Text = r.ModificationMarker;
        VersionTagBox.Text = r.VersionTag;
        ProtectedBox.Text = string.Join(", ", r.ProtectedObjects);

        FinSqlTarget f = project.FinSql ?? new FinSqlTarget();
        ServerBox.Text = f.Server;
        DatabaseBox.Text = f.Database;
        FinSqlBox.Text = f.FinSqlPath;
        NtAuthBox.IsChecked = f.NtAuthentication;
        SyncBox.SelectedIndex = f.SynchronizeSchemaChanges.Trim().ToLowerInvariant() switch { "yes" => 1, "force" => 2, _ => 0 };
        FinSqlBox.TextChanged += (_, _) => ShowFinSql();
        ShowFinSql();

        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
    }

    private void ShowFinSql()
        => FinSqlFound.Text = FinSql.Locate(FinSqlBox.Text) is { } exe ? $"✓ {exe}" : "finsql.exe not found — compiling is off; export the changes and import them by hand.";

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Database export", Filter = "Text exports (*.txt)|*.txt|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true)
            DbPathBox.Text = dlg.FileName;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Folder of exports" };
        if (dlg.ShowDialog(this) == true)
            DbPathBox.Text = dlg.FolderName;
    }

    private void BrowseFinSql_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "finsql.exe", Filter = "finsql.exe|finsql.exe" };
        if (dlg.ShowDialog(this) == true)
            FinSqlBox.Text = dlg.FileName;
    }

    private FinSqlTarget Target() => new()
    {
        FinSqlPath = FinSqlBox.Text.Trim().Trim('"'),
        Server = ServerBox.Text.Trim(),
        Database = DatabaseBox.Text.Trim(),
        NtAuthentication = NtAuthBox.IsChecked == true,
        SynchronizeSchemaChanges = (SyncBox.SelectedItem as ComboBoxItem)?.Content as string ?? "No",
        NavServerName = _project.FinSql?.NavServerName ?? string.Empty,
        NavServerInstance = _project.FinSql?.NavServerInstance ?? string.Empty,
        NavServerManagementPort = _project.FinSql?.NavServerManagementPort,
    };

    /// <summary>Export one small standard object: proves finsql, server, database and rights without changing anything.</summary>
    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        FinSqlTarget target = Target();
        if (!target.IsConfigured || FinSql.Locate(target.FinSqlPath) is not { } exe)
        {
            TestResult.Text = "Enter server and database, and make sure finsql.exe is found.";
            return;
        }
        TestButton.IsEnabled = false;
        TestResult.Text = "Exporting Table 3 Payment Terms…";
        string file = Path.Combine(Path.GetTempPath(), $"nov-test-{Guid.NewGuid():N}.txt");
        try
        {
            FinSqlResult r = await new FinSql(exe, target).ExportAsync("Type=Table;ID=3", file);
            TestResult.Text = r.Success && File.Exists(file) ? "✓ Connected: finsql exported Table 3." : $"✗ {FirstLine(r.Log)}";
        }
        catch (Exception ex)
        {
            Logging.Log("Customize.TestFinSql", ex);
            TestResult.Text = $"✗ {ex.Message}";
        }
        finally
        {
            TestButton.IsEnabled = true;
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private static string FirstLine(string log)
    {
        string line = log.Replace("\r", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "finsql failed without a message.";
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(DbPathBox.Text))
        {
            MessageBox.Show(this, "Choose the export of the database you customize.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _project.Kind = ProjectKind.Customize;
        _project.Name = NameBox.Text.Trim();
        _project.Goal = GoalBox.Text.Trim();
        _project.AiEnabled = AiEnabledBox.IsChecked == true;
        _project.Rules.IdRangesB = Split(RangesBox.Text);
        _project.Rules.ModificationMarker = MarkerBox.Text.Trim();
        _project.Rules.VersionTag = VersionTagBox.Text.Trim();
        _project.Rules.ProtectedObjects = Split(ProtectedBox.Text);
        _project.Sources =
        [
            new ProjectSource
            {
                Role = SourceRole.B,
                Label = DbLabelBox.Text.Trim(),
                Path = DbPathBox.Text.Trim().Trim('"'),
                Complete = CompleteBox.IsChecked == true,
                AdditionalPaths = _additional,
            },
        ];
        FinSqlTarget target = Target();
        _project.FinSql = target.IsConfigured || target.FinSqlPath.Length > 0 ? target : null;
        DialogResult = true;
    }

    private static List<string> Split(string text)
        => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
