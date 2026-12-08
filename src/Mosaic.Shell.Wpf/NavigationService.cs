using System.Windows;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;

namespace Mosaic.Shell.Wpf;

internal sealed class NavigationService(ContributionRegistry registry, IUserDialogService dialogs) : IAsyncDisposable
{
    // 导航自身的提示文案随 ui.language 切换。Shell 已把「shell」字典交给
    // MosaicLocalizationManager 管，但导航错误不属于任何模块的贡献字典，所以在这里用同一套
    // 机制（Register + 语言工厂）挂一个 Shell 自己的字典，参考 FloatingWindows/Presence 的做法。
    // 每个实例用独立 owner，避免互相注册时把对方的字典移除。
    private static int _ownerSeed;
    private readonly IDisposable _localization =
        MosaicLocalizationManager.Register(
            $"shell-navigation-{Interlocked.Increment(ref _ownerSeed)}",
            NavigationLocalization.Dictionary);

    internal ViewPage? Current { get; private set; }
    internal string? CurrentViewId { get; private set; }
    internal async Task<bool> NavigateAsync(string viewId)
    {
        if (CurrentViewId == viewId) return true;
        var factory = registry.Find(viewId);
        if (factory is null)
        {
            await dialogs.ShowErrorAsync(
                ShellLocalization.Localize(NavigationLocalization.PageUnavailableKey, "该页面暂不可用。"));
            return false;
        }
        if (Current is not null && !await Current.Controller.CanLeaveAsync()) return false;
        var next = factory.Create();
        try { await next.Controller.InitializeAsync(); }
        catch { await next.Controller.DisposeAsync(); throw; }
        try { await ReleaseCurrentAsync(); }
        catch { await next.Controller.DisposeAsync(); throw; }
        Current = next;
        CurrentViewId = viewId;
        return true;
    }
    internal ValueTask ReleaseCurrentAsync()
    {
        var current = Current;
        Current = null;
        CurrentViewId = null;
        return current is null ? ValueTask.CompletedTask : current.Controller.DisposeAsync();
    }
    public async ValueTask DisposeAsync()
    {
        _localization.Dispose();
        await ReleaseCurrentAsync();
    }
}

internal static class NavigationLocalization
{
    internal const string PageUnavailableKey = "Shell.Error.PageUnavailable";

    internal static ResourceDictionary Dictionary(MosaicLanguage language)
    {
        var english = language == MosaicLanguage.English;
        return new ResourceDictionary
        {
            [PageUnavailableKey] = english ? "This page isn't available right now." : "该页面暂不可用。"
        };
    }
}
