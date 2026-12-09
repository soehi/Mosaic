using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;

namespace Mosaic.Shell.Wpf;

internal sealed class NavigationService(ContributionRegistry registry, IUserDialogService dialogs) : IAsyncDisposable
{
    // 导航提示文案由 ShellViewModel 以稳定的「shell」owner 注册的 Localization/{zh,en}.xaml
    // 提供，导航服务不再自行注册 owner：模块标识必须稳定且唯一（ui-spec.md:220），
    // 每实例递增的 owner 会让同一个 Shell 累积多份字典。
    private const string PageUnavailableKey = "Shell.Error.PageUnavailable";

    internal ViewPage? Current { get; private set; }
    internal string? CurrentViewId { get; private set; }
    internal async Task<bool> NavigateAsync(string viewId)
    {
        if (CurrentViewId == viewId) return true;
        var factory = registry.Find(viewId);
        if (factory is null)
        {
            await dialogs.ShowErrorAsync(
                ShellLocalization.Localize(PageUnavailableKey, "该页面暂不可用。"));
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
    public ValueTask DisposeAsync() => ReleaseCurrentAsync();
}
