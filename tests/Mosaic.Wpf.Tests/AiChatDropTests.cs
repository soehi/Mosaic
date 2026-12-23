using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Mosaic.Ai.Contracts;
using Mosaic.Ai.Wpf.Internal;
using Mosaic.Ai.Wpf.Views;
using Mosaic.Contracts;

namespace Mosaic.Wpf.Tests;

// 拖入文件与 Enter 发送的界面契约：
// 1. 整个 AI 面板接收拖放，拖动时只在输入框那一行显示轻提示，不铺覆盖层；
// 2. Enter 直接发送（TextBox 的 AcceptsReturn 会先吃掉 KeyDown，必须用 PreviewKeyDown）。
public sealed class AiChatDropTests
{
    [Fact]
    public Task Chat_accepts_drops_and_shows_a_single_line_notice_in_the_input_row() =>
        Sta.Run(() =>
        {
            UiTestApplication.EnsureTheme();
            var view = new AiChatView();
            view.Measure(new Size(420, 640));
            view.Arrange(new Rect(0, 0, 420, 640));
            view.UpdateLayout();

            var root = Assert.IsType<Grid>(view.Content);
            Assert.True(root.AllowDrop, "聊天区仍需接受文件拖放");

            var notice = Assert.IsType<TextBlock>(Descendants(view)
                .OfType<TextBlock>()
                .Single(element => AutomationProperties.GetAutomationId(element) == "AiChatDropNotice"));
            Assert.Equal(Visibility.Collapsed, notice.Visibility);

            // 轻提示与输入框同属输入区那一层 Border：它不是盖住聊天区的覆盖层。
            var input = Descendants(view)
                .OfType<TextBox>()
                .Single(element => AutomationProperties.GetAutomationId(element) == "AiChatInput");
            var inputRow = Ancestors(input).OfType<Border>().First();
            Assert.Contains(inputRow, Ancestors(notice).OfType<Border>());

            Assert.True(AiLocalizationDictionaries.Dictionary(english: false).Contains("Ai.Chat.DropNotice"));
            Assert.True(AiLocalizationDictionaries.Dictionary(english: true).Contains("Ai.Chat.DropNotice"));

            return Task.CompletedTask;
        });

    [Fact]
    public Task Drop_host_is_the_enclosing_panel_and_allow_drop_is_restored_on_unload() =>
        Sta.Run(() =>
        {
            UiTestApplication.EnsureTheme();
            var view = new AiChatView();
            var panel = new Border { Child = view };
            panel.Measure(new Size(420, 640));
            panel.Arrange(new Rect(0, 0, 420, 640));
            panel.UpdateLayout();

            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert.True(panel.AllowDrop, "整个 AI 面板都应接收文件拖放");

            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            Assert.False(panel.AllowDrop, "离开面板后应恢复原来的拖放状态");
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_sends_the_message_and_clears_the_input() =>
        Sta.Run(async () =>
        {
            UiTestApplication.EnsureTheme();
            var chat = new FakeChat();
            var model = new AiChatViewModel(chat, new Diagnostics());
            await model.InitializeAsync();
            var view = new AiChatView { DataContext = model };
            view.Measure(new Size(420, 640));
            view.Arrange(new Rect(0, 0, 420, 640));
            view.UpdateLayout();

            model.Input = "你好";
            var input = Descendants(view)
                .OfType<TextBox>()
                .Single(element => AutomationProperties.GetAutomationId(element) == "AiChatInput");
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, new FakePresentationSource(), 0, Key.Enter)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
                Source = input,
            };

            input.RaiseEvent(args);
            for (var i = 0; i < 8; i++) await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.True(args.Handled, "Enter 应被聊天输入框接管");
            Assert.Empty(model.Input);
            var sent = Assert.Single(chat.Sent);
            Assert.Equal("你好", Assert.IsType<AiChatMessage>(sent[^1]).Content);
        });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject node)
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }

    private sealed class FakeChat : IAiChatApi
    {
        public AiChatConfiguration Configuration { get; set; } = new("https://api.example.com/v1", "sk-test", "gpt-test", "系统提示");
        public List<IReadOnlyList<AiChatMessage>> Sent { get; } = [];

        public Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatConfiguration>.Success(Configuration));

        public Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default)
        {
            Sent.Add(messages);
            return Task.FromResult(OperationResult<AiChatReply>.Success(new AiChatReply("好的", "gpt-test")));
        }

        public Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatReply>.Success(new AiChatReply("OK", "gpt-test")));
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public List<Exception> Reports { get; } = [];
        public void Report(string correlationId, Exception exception) => Reports.Add(exception);
    }

    private sealed class FakePresentationSource : PresentationSource
    {
        public override Visual RootVisual { get => null!; set { } }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }
}
