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

    private static bool IsFileDrop(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 };

    private void OnChatDragEnter(object sender, DragEventArgs e)
    {
        if (!IsFileDrop(e)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropHint.Visibility = Visibility.Visible;
    }

    private void OnChatDragOver(object sender, DragEventArgs e)
    {
        if (!IsFileDrop(e)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnChatDragLeave(object sender, DragEventArgs e)
    {
        // 进入子元素时也会触发 DragLeave，只在指针真正离开整个聊天区域时收起提示。
        if (ReferenceEquals(e.OriginalSource, sender)) DropHint.Visibility = Visibility.Collapsed;
    }

    private void OnChatDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (!IsFileDrop(e) || DataContext is not AiChatViewModel model) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        var paths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        InputBox.Focus();
        model.AddAttachments(paths);
    }

    // 粘贴的内容恰好是一个本地文件地址时，直接作为附件加入，不把路径文字留在输入框里。
    private void OnInputPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (DataContext is not AiChatViewModel model) return;
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) && !e.DataObject.GetDataPresent(DataFormats.Text)) return;
        var text = e.DataObject.GetData(DataFormats.UnicodeText) as string ?? e.DataObject.GetData(DataFormats.Text) as string;
        if (!model.TryAddPastedFileAddress(text)) return;
        e.CancelCommand();
        e.Handled = true;
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        // Enter 发送；Shift+Enter 换行。发送不可用时（未连接或正在生成）保留默认的换行行为。
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (DataContext is not AiChatViewModel model || !model.SendCommand.CanExecute(null)) return;
        e.Handled = true;
        model.SendCommand.Execute(null);
        InputBox.Focus();
    }
}
