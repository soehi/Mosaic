using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Mosaic.Ai.Wpf.Internal;
using Mosaic.Ai.Wpf.Views;

namespace Mosaic.Wpf.Tests;

// 回归：拖入文件全程静默。此前拖入会铺一层覆盖整个聊天区的提示，且 DragLeave 判定不严（子元素切换时
// OriginalSource 不是根网格）导致提示常驻不消失；现在只保留接受拖放的行为，不再显示任何提示层。
public sealed class AiChatDropTests
{
    [Fact]
    public Task Chat_accepts_file_drops_without_a_drop_overlay() =>
        Sta.Run(() =>
        {
            // AiChatView 在解析 BAML 时就会查主题里的 StaticResource，Application.Resources 必须已含 Theme.xaml。
            UiTestApplication.EnsureTheme();
            var view = new AiChatView();
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative)
            });
            view.Measure(new Size(420, 640));
            view.Arrange(new Rect(0, 0, 420, 640));
            view.UpdateLayout();

            var root = Assert.IsType<Grid>(view.Content);
            Assert.True(root.AllowDrop, "聊天区仍需接受文件拖放");

            var overlays = Descendants(view)
                .OfType<FrameworkElement>()
                .Where(element => AutomationProperties.GetAutomationId(element) == "AiChatDropHint")
                .ToList();
            Assert.Empty(overlays);

            // 覆盖层文案也一并移除，避免只删控件却留下资源键。
            Assert.False(AiLocalizationDictionaries.Dictionary(english: false).Contains("Ai.Chat.DropHint"));
            Assert.False(AiLocalizationDictionaries.Dictionary(english: true).Contains("Ai.Chat.DropHint"));
            return Task.CompletedTask;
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
}
