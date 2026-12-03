using System.Windows;
using System.Windows.Controls;
using NavObjectViewer.Core.Customize;
using NavObjectViewer.Core.Models;

namespace NavObjectViewer.Views;

/// <summary>Type, number and name of a new object; the number defaults to the first free one.</summary>
public partial class NewObjectDialog : Window
{
    private readonly Func<NavObjectType, List<int>> _freeIds;

    public NewObjectDialog(Func<NavObjectType, List<int>> freeIds)
    {
        InitializeComponent();
        _freeIds = freeIds;
        TypeBox.ItemsSource = Templates.Types;
        TypeBox.SelectedItem = NavObjectType.Codeunit;
        SourceInitialized += (_, _) => NativeTheme.ApplyTitleBarTheme(this, ThemeManager.Current == ThemeManager.Mode.Dark);
        Loaded += (_, _) => NameBox.Focus();
    }

    public NavObjectType ObjectType => (NavObjectType)TypeBox.SelectedItem;
    public int ObjectId { get; private set; }
    public string ObjectName => NameBox.Text.Trim();

    private void TypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => IdBox.Text = _freeIds(ObjectType) is [var id, ..] ? id.ToString() : string.Empty;

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(IdBox.Text.Trim(), out int id) || id <= 0)
        {
            ErrorText.Text = "Enter the object number.";
            return;
        }
        if (ObjectName.Length == 0)
        {
            ErrorText.Text = "Enter a name.";
            return;
        }
        ObjectId = id;
        DialogResult = true;
    }
}
