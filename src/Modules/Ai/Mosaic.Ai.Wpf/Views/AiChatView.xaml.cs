using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Mosaic.Ai.Wpf.Internal;

namespace Mosaic.Ai.Wpf.Views;

public partial class AiChatView : UserControl
{
    private INotifyCollectionChanged? _messages;
    private readonly List<AiChatBubble> _trackedBubbles = [];
    private double _lastScrollHeight;

    public AiChatView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UnsubscribeBubbles();
        if (_messages is not null) _messages.CollectionChanged -= OnMessagesChanged;
        _messages = (e.NewValue as AiChatViewModel)?.Messages;
        if (_messages is not null)
        {
            _messages.CollectionChanged += OnMessagesChanged;
            foreach (var bubble in ((System.Collections.IEnumerable)_messages).OfType<AiChatBubble>()) TrackBubble(bubble);
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (var item in e.NewItems.OfType<AiChatBubble>()) TrackBubble(item);
        if (e.OldItems is not null)
            foreach (var item in e.OldItems.OfType<AiChatBubble>()) UntrackBubble(item);
        Dispatcher.BeginInvoke(new Action(() => TranscriptScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    private void TrackBubble(AiChatBubble bubble)
    {
        if (_trackedBubbles.Contains(bubble)) return;
        _trackedBubbles.Add(bubble);
        bubble.PropertyChanged += OnBubblePropertyChanged;
    }

    private void UntrackBubble(AiChatBubble bubble)
    {
        if (!_trackedBubbles.Remove(bubble)) return;
        bubble.PropertyChanged -= OnBubblePropertyChanged;
    }

    private void UnsubscribeBubbles()
    {
        foreach (var bubble in _trackedBubbles) bubble.PropertyChanged -= OnBubblePropertyChanged;
        _trackedBubbles.Clear();
    }

    private void OnBubblePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AiChatBubble.Text) or nameof(AiChatBubble.Activity) or nameof(AiChatBubble.Meta))
            ScheduleScroll();
    }

    private void ScheduleScroll()
    {
        var model = DataContext as AiChatViewModel;
        if (model?.IsBusy != true) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var height = TranscriptScroll.ExtentHeight;
            var nearBottom = TranscriptScroll.VerticalOffset >= _lastScrollHeight - TranscriptScroll.ViewportHeight - 48;
            if (nearBottom) TranscriptScroll.ScrollToEnd();
            _lastScrollHeight = height;
        }), DispatcherPriority.Background);
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        if (DataContext is not AiChatViewModel model || !model.SendCommand.CanExecute(null)) return;
        e.Handled = true;
        model.SendCommand.Execute(null);
        InputBox.Focus();
    }
}
