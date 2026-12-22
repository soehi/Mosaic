using System.Windows;
using System.Windows.Input;

namespace Mosaic.Presentation.Wpf;

/// <summary>
/// 应用内的轻量提示弹窗：圆角卡片、半透明背景，取代系统 MessageBox。
/// 用于「测试连接」结果、删除确认等操作，视觉上与主窗口保持一致。
/// </summary>
public partial class LightDialogWindow : Window
{
    private LightDialogWindow(string heading, string message, string icon)
    {
        InitializeComponent();
        Heading.Text = heading;
        Body.Text = message;
        Body.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        IconText.Text = icon;
        IconText.Visibility = icon.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>显示「确定 / 取消」风格的提示并返回用户是否点击了主操作。</summary>
    public static bool ShowConfirm(Window? owner, string heading, string message, string confirmText, string cancelText, bool danger = false)
    {
        var dialog = new LightDialogWindow(heading, message, danger ? "\uE7BA" : "\uE946");
        var confirmed = false;
        dialog.AddButton(cancelText, "LightDialogCancel", isPrimary: false, isDanger: false, dialog.Close, isCancel: true);
        dialog.AddButton(confirmText, "LightDialogConfirm", isPrimary: true, isDanger: danger, () => { confirmed = true; dialog.Close(); }, isDefault: true);
        ShowCore(dialog, owner);
        return confirmed;
    }

    /// <summary>显示只有「知道了」的信息提示。</summary>
    public static void ShowMessage(Window? owner, string heading, string message, string closeText, bool success = true)
    {
        var dialog = new LightDialogWindow(heading, message, success ? "\uE73E" : "\uE7BA");
        dialog.AddButton(closeText, "LightDialogClose", isPrimary: true, isDanger: false, dialog.Close, isDefault: true, isCancel: true);
        ShowCore(dialog, owner);
    }

    /// <summary>显示「保存 / 放弃 / 取消」三选一，用于离开前未保存的更改。</summary>
    public static int ShowUnsaved(Window? owner, string heading, string message, string saveText, string discardText, string cancelText)
    {
        var dialog = new LightDialogWindow(heading, message, "\uE74E");
        var choice = 0;
        dialog.AddButton(cancelText, "LightDialogCancel", false, false, () => { choice = 0; dialog.Close(); }, isCancel: true);
        dialog.AddButton(discardText, "LightDialogDiscard", false, false, () => { choice = 1; dialog.Close(); });
        dialog.AddButton(saveText, "LightDialogSave", true, false, () => { choice = 2; dialog.Close(); }, isDefault: true);
        ShowCore(dialog, owner);
        return choice;
    }

    private void AddButton(string text, string automationId, bool isPrimary, bool isDanger, Action action, bool isDefault = false, bool isCancel = false)
    {
        var button = new System.Windows.Controls.Button
        {
            Content = text,
            MinWidth = 84,
            MinHeight = 36,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 0, 14, 0),
            IsDefault = isDefault,
            IsCancel = isCancel
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, automationId);
        var styleKey = isDanger ? MosaicTheme.DangerButtonKey : isPrimary ? MosaicTheme.AccentButtonKey : MosaicTheme.QuietButtonKey;
        button.SetResourceReference(StyleProperty, styleKey);
        button.Click += (_, _) => action();
        Buttons.Children.Add(button);
    }

    private static void ShowCore(LightDialogWindow dialog, Window? owner)
    {
        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsVisible && window.IsActive)
            ?? (Application.Current?.MainWindow is { IsVisible: true } main ? main : null);
        if (owner is { } parent)
        {
            dialog.Owner = parent;
            // 独立的圆角窗口不使用主窗口的自定义标题栏。
        }
        dialog.ShowDialog();
    }
}
