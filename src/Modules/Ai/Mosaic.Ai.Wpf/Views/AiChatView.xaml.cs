using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        Loaded += (_, _) => AttachDropHost();
        Unloaded += (_, _) => DetachDropHost();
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

    // 拖入文件：整个 AI 面板（含侧栏标题栏与内边距）都接收；拖动时只在输入框下方显示一行轻提示，
    // 不铺覆盖层，既不会挡住聊天内容，也不影响系统自带的文件拖动图标。
    private FrameworkElement? _dropHost;
    private bool _dropHostHadAllowDrop;
    private DispatcherTimer? _dropNoticeTimer;

    private void AttachDropHost()
    {
        if (_dropHost is not null) return;
        if (FindDropHost() is not { } host) return;
        _dropHost = host;
        _dropHostHadAllowDrop = host.AllowDrop;
        host.AllowDrop = true;
        host.DragEnter += OnDropHostDragOver;
        host.DragOver += OnDropHostDragOver;
        host.DragLeave += OnDropHostDragLeave;
        host.Drop += OnDropHostDrop;
    }

    private void DetachDropHost()
    {
        HideDropNotice();
        if (_dropHost is null) return;
        _dropHost.DragEnter -= OnDropHostDragOver;
        _dropHost.DragOver -= OnDropHostDragOver;
        _dropHost.DragLeave -= OnDropHostDragLeave;
        _dropHost.Drop -= OnDropHostDrop;
        _dropHost.AllowDrop = _dropHostHadAllowDrop;
        _dropHost = null;
    }

    // 最近的 Border 祖先就是侧栏或页面宿主；模板自带的 Border（TemplatedParent 非空）不算，
    // 免得把整个窗口变成拖放区。
    private FrameworkElement? FindDropHost()
    {
        for (var node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Border { TemplatedParent: null } border) return border;
        }
        return null;
    }

    private void OnDropHostDragOver(object sender, DragEventArgs e)
    {
        if (!IsFileDrop(e))
        {
            HideDropNotice();
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        ShowDropNotice();
    }

    private void OnDropHostDragLeave(object sender, DragEventArgs e)
    {
        // 在子元素之间移动也会触发 DragLeave：指针真正离开宿主范围时立刻收起，其余情况交给计时器兜底。
        if (_dropHost is not { } host) return;
        var position = e.GetPosition(host);
        if (position.X < 0 || position.Y < 0 || position.X >= host.ActualWidth || position.Y >= host.ActualHeight)
            HideDropNotice();
    }

    private void OnDropHostDrop(object sender, DragEventArgs e)
    {
        HideDropNotice();
        if (!IsFileDrop(e) || DataContext is not AiChatViewModel model) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        var paths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        InputBox.Focus();
        model.AddAttachments(paths);
    }

    private void ShowDropNotice()
    {
        DropNotice.Visibility = Visibility.Visible;
        if (_dropNoticeTimer is null)
        {
            _dropNoticeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _dropNoticeTimer.Tick += (_, _) => HideDropNotice();
        }
        _dropNoticeTimer.Stop();
        _dropNoticeTimer.Start();
    }

    // 拖动期间每次 DragOver 都会续期；拖动离开或结束后计时器收起提示，不会像覆盖层那样卡住不消失。
    private void HideDropNotice()
    {
        _dropNoticeTimer?.Stop();
        DropNotice.Visibility = Visibility.Collapsed;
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
        // 输入法正在组词时 Enter 只是确认候选，不能当成发送。
        if (e.Key == Key.ImeProcessed || e.ImeProcessedKey != Key.None) return;
        if (e.Key is not (Key.Enter or Key.Return)) return;
        // Enter 发送；Shift+Enter 换行。发送不可用时（未连接或正在生成）保留默认的换行行为。
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (DataContext is not AiChatViewModel model || !model.SendCommand.CanExecute(null)) return;
        e.Handled = true;
        model.SendCommand.Execute(null);
        InputBox.Focus();
    }
}
