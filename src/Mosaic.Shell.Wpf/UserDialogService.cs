using System.Windows;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;

namespace Mosaic.Shell.Wpf;

/// <summary>
/// 用户确认与提示：全部使用应用内轻量弹窗（<see cref="LightDialogWindow"/>），
/// 不再调用系统 MessageBox，因此「测试连接」「删除任务」等提示与主窗口风格一致。
/// </summary>
public sealed class UserDialogService : IUserDialogService
{
    private static Window? ActiveWindow() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsVisible && window.IsActive)
        ?? (Application.Current?.MainWindow is { IsVisible: true } main ? main : null);

    public Task<bool> ConfirmAsync(string title, string message) =>
        Task.FromResult(LightDialogWindow.ShowConfirm(ActiveWindow(), title, message,
            ShellLocalization.Localize("Shell.Dialog.Confirm", "确定"),
            ShellLocalization.Localize("Shell.Dialog.Cancel", "取消")) == true);

    public Task<bool> ConfirmDeleteAsync(string title) =>
        Task.FromResult(LightDialogWindow.ShowConfirm(ActiveWindow(),
            ShellLocalization.Localize("Shell.Dialog.Delete.Title", "删除任务"),
            string.Format(ShellLocalization.Localize("Shell.Dialog.Delete.Message", "确定永久删除「{0}」？此操作无法撤销。"), title),
            ShellLocalization.Localize("Shell.Dialog.Delete.Confirm", "删除"),
            ShellLocalization.Localize("Shell.Dialog.Cancel", "取消"),
            danger: true) == true);

    public Task<UnsavedChoice> AskUnsavedChangesAsync() =>
        Task.FromResult(LightDialogWindow.ShowUnsaved(ActiveWindow(),
            ShellLocalization.Localize("Shell.Dialog.Unsaved.Title", "未保存的更改"),
            ShellLocalization.Localize("Shell.Dialog.Unsaved.Message", "当前编辑尚未保存，离开前要保存吗？"),
            ShellLocalization.Localize("Shell.Dialog.Save", "保存"),
            ShellLocalization.Localize("Shell.Dialog.Discard", "放弃更改"),
            ShellLocalization.Localize("Shell.Dialog.Cancel", "取消")) switch
        {
            1 => UnsavedChoice.Discard,
            2 => UnsavedChoice.Save,
            _ => UnsavedChoice.Cancel
        });

    public Task ShowErrorAsync(string message)
    {
        LightDialogWindow.ShowMessage(ActiveWindow(), ShellLocalization.Localize("Shell.Dialog.ErrorTitle", "操作未完成"), message, ShellLocalization.Localize("Shell.Dialog.Ok", "知道了"), success: false);
        return Task.CompletedTask;
    }
}
