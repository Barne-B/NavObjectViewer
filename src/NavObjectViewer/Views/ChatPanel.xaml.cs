using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NavObjectViewer.ViewModels;

namespace NavObjectViewer.Views;

/// <summary>The assistant panel of a project window; DataContext is a <see cref="ChatViewModel"/>.</summary>
public partial class ChatPanel : UserControl
{
    private ChatViewModel? _vm;

    public ChatPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ChatViewModel);
    }

    private void Attach(ChatViewModel? vm)
    {
        if (_vm is not null)
            _vm.Items.CollectionChanged -= OnItemsChanged;
        _vm = vm;
        if (_vm is not null)
            _vm.Items.CollectionChanged += OnItemsChanged;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (ChatItemViewModel item in e.NewItems)
                item.PropertyChanged += (_, _) => ChatScroll.ScrollToEnd();
        ChatScroll.ScrollToEnd();
    }

    public void FocusInput() => Dispatcher.BeginInvoke(() => InputBox.Focus(), DispatcherPriority.Input);

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            return;
        e.Handled = true;
        _vm?.SendCommand.Execute(null);
    }

    private void Example_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not FrameworkElement { DataContext: string example })
            return;
        _vm.Input = example;
        FocusInput();
    }

    private void AiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (new AiSettingsDialog(Ai.AiSettings.Load()) { Owner = Window.GetWindow(this) }.ShowDialog() == true)
            _vm?.ReloadSettings();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.IsOpen = false;
    }
}
