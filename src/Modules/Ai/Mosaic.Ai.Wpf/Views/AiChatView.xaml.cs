using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Mosaic.Ai.Wpf.Internal;

namespace Mosaic.Ai.Wpf.Views;

public partial class AiChatView : UserControl
{
    private INotifyCollectionChanged? _messages;

    public AiChatView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_messages is not null) _messages.CollectionChanged -= OnMessagesChanged;
        _messages = (e.NewValue as AiChatViewModel)?.Messages;
        if (_messages is not null) _messages.CollectionChanged += OnMessagesChanged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => TranscriptScroll.ScrollToEnd()), DispatcherPriority.Background);

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        if (DataContext is not AiChatViewModel model || !model.SendCommand.CanExecute(null)) return;
        e.Handled = true;
        model.SendCommand.Execute(null);
    }
}
