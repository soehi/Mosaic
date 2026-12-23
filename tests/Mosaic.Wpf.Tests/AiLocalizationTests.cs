using System.Windows;
using Mosaic.Ai.Wpf.Internal;

namespace Mosaic.Wpf.Tests;

// AI 界面的中英文资源必须一一对应；旧的常驻快捷键提示不再出现（快捷键不再教学）。
public sealed class AiLocalizationTests
{
    [Fact]
    public Task Chinese_and_english_dictionaries_have_the_same_keys() =>
        Sta.Run(() =>
        {
            UiTestApplication.EnsureTheme();
            var zh = Keys(english: false);
            var en = Keys(english: true);

            Assert.Empty(zh.Except(en).Order());
            Assert.Empty(en.Except(zh).Order());
            Assert.DoesNotContain("Ai.Chat.InputHint", zh);
            Assert.DoesNotContain("Ai.Chat.InputHint", en);
            return Task.CompletedTask;
        });

    private static HashSet<string> Keys(bool english) =>
        AiLocalizationDictionaries.Dictionary(english).Keys.Cast<object>().Select(key => (string)key).ToHashSet(StringComparer.Ordinal);
}
