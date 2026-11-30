using System.Windows;

namespace NavObjectViewer.Views;

/// <summary>Shows a text (export request, pre-import check) with a copy button and an optional action.</summary>
public partial class TextReportDialog : Window
{
    private readonly Action? _extra;

    public TextReportDialog(string title, string header, string subText, string body, string? extraLabel = null, Action? extra = null)
    {
        InitializeComponent();
        Title = title;
        HeaderText.Text = header;
        SubText.Text = subText;
        Body.Text = body;
        _extra = extra;
        if (extraLabel is not null && extra is not null)
        {
            ExtraButton.Content = extraLabel;
            ExtraButton.Visibility = Visibility.Visible;
        }
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Body.Text);
            CopiedLabel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Logging.Log("Copy", ex); // the clipboard can be locked by another process
        }
    }

    private void Extra_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _extra?.Invoke();
    }
}
