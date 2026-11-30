using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NavObjectViewer.Ai;

namespace NavObjectViewer.Views;

/// <summary>Provider, model, effort and the API key (stored in the Windows Credential Manager).</summary>
public partial class AiSettingsDialog : Window
{
    private readonly AiSettings _settings;
    private bool _loading = true;
    private AiProvider _shown;

    public AiSettingsDialog(AiSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        LogPath.Text = AiCallLog.DefaultDirectory;
        EffortBox.SelectedItem = EffortBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Content == settings.Effort) ?? EffortBox.Items[2];
        (settings.Provider == AiProvider.Grok ? GrokRadio : ClaudeRadio).IsChecked = true;
        _loading = false;
        ShowProvider();
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
    }

    private AiProvider Provider => GrokRadio.IsChecked == true ? AiProvider.Grok : AiProvider.Claude;

    private void Provider_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        KeepModel(_shown);
        ShowProvider();
    }

    /// <summary>Keep the model typed for the provider shown so far before switching.</summary>
    private void KeepModel(AiProvider provider)
    {
        string model = ModelBox.Text.Trim();
        if (model.Length == 0)
            return;
        if (provider == AiProvider.Claude)
            _settings.ClaudeModel = model;
        else
            _settings.GrokModel = model;
    }

    private void ShowProvider()
    {
        _shown = Provider;
        ModelBox.Text = Provider == AiProvider.Claude ? _settings.ClaudeModel : _settings.GrokModel;
        EffortPanel.Visibility = Provider == AiProvider.Claude ? Visibility.Visible : Visibility.Hidden;
        KeyBox.Clear();
        bool stored = SecretStore.Read(Provider) is { Length: > 0 };
        KeyState.Text = stored
            ? $"A key for {Provider} is stored. Leave the field empty to keep it."
            : $"No key for {Provider} stored yet. {(Provider == AiProvider.Claude ? "Create one at console.anthropic.com." : "Create one at console.x.ai.")}";
        RemoveKeyButton.IsEnabled = stored;
    }

    private void RemoveKey_Click(object sender, RoutedEventArgs e)
    {
        SecretStore.Delete(Provider);
        ShowProvider();
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AiCallLog.DefaultDirectory);
        Process.Start(new ProcessStartInfo(AiCallLog.DefaultDirectory) { UseShellExecute = true });
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _settings.Provider = Provider;
        KeepModel(Provider);
        _settings.Effort = (string)((ComboBoxItem)EffortBox.SelectedItem).Content;

        try
        {
            if (KeyBox.Password.Trim().Length > 0)
                SecretStore.Write(Provider, KeyBox.Password.Trim());
            _settings.Save();
        }
        catch (Exception ex)
        {
            Logging.Log("AiSettings.Save", ex);
            MessageBox.Show(this, $"Could not save: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
