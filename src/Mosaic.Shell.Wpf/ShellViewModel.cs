using System.Windows;
using System.Windows.Threading;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Presentation.Wpf;
using Mosaic.Presentation.Contracts;

namespace Mosaic.Shell.Wpf;

internal sealed class ShellViewModel : ObservableObject, IAsyncDisposable
{
    private readonly NavigationService _navigation;
    private readonly ContributionRegistry _registry;
    private readonly IUserDialogService _dialogs;
    private const string SidePanelViewId = "ai.chat";
    private FrameworkElement? _sidePanelContent;
    private IPageController? _sidePanelController;
    private string _sidePanelTitle = string.Empty;
    private string? _sidePanelNavigationId;
    private Task _removePage = Task.CompletedTask;
    private FrameworkElement? _content;
    private string _pageTitle = "工作空间";
    private string? _pageError;
    private string? _currentNavigationId;
    private string? _currentViewId;
    private string? _currentNavigationLabel;
    private string? _currentNavigationLabelKey;
    private IDisposable? _localizationRegistration;
    private Mosaic.Settings.Contracts.ISettingsApi? _settings;
    private const string LastViewSettingId = "shell.navigation.lastView";
    private static readonly TimeSpan CloseWaitTimeout = TimeSpan.FromSeconds(5);
    private readonly ObservableCollection<NavigationItem> _navigationItems = [];
    private readonly ObservableCollection<IStatusContribution> _statusItems = [];
    // Contributions that opt into the sidebar's bottom area; the same items stay in the
    // status bar and keep their TargetViewId navigation. Modules declare placement, the shell
    // never inspects what a contribution means.
    private readonly ObservableCollection<IStatusContribution> _sidebarStatusItems = [];
    private readonly Dictionary<IStatusContribution, EventHandler> _statusActionHandlers = new(ReferenceEqualityComparer.Instance);
    internal IReadOnlyDictionary<string, object?>? InitialValues { get; private set; }
    internal ShellViewModel(ContributionRegistry registry, IUserDialogService dialogs, Mosaic.Settings.Contracts.ISettingsApi? settings)
    {
        _navigation = new(registry, dialogs); _registry = registry; _dialogs = dialogs;
        NavigateCommand = new AsyncRelayCommand<NavigationItem>(NavigateAsync);
        NavigateToViewCommand = new AsyncRelayCommand<string?>(NavigateToViewAsync);
        CloseSidePanelCommand = new AsyncRelayCommand(CloseSidePanelAsync);
        StatusActionCommand = new RelayCommand<IStatusContribution>(item => item?.RequestAction());
        registry.Changed += OnContributionsChanged;
        _settings = settings;
        _localizationRegistration = Application.Current is null ? null : MosaicLocalizationManager.Register(
            "shell",
            language => ShellLocalization.Dictionary(language == MosaicLanguage.English));
        Navigation = new ReadOnlyObservableCollection<NavigationItem>(_navigationItems);
        StatusItems = new ReadOnlyObservableCollection<IStatusContribution>(_statusItems);
        SidebarStatusItems = new ReadOnlyObservableCollection<IStatusContribution>(_sidebarStatusItems);
        RebuildNavigationItems();
        RebuildStatusItems();
        MosaicLocalizationManager.LanguageChanged += OnLanguageChanged;
    }
    public IReadOnlyList<NavigationItem> Navigation { get; }
    public IReadOnlyList<IStatusContribution> StatusItems { get; }
    public IReadOnlyList<IStatusContribution> SidebarStatusItems { get; }
    public FrameworkElement? Content { get => _content; private set => SetProperty(ref _content, value); }
    public string PageTitle { get => _pageTitle; private set => SetProperty(ref _pageTitle, value); }
    // Set when a page failed to load so the empty workspace does not claim success.
    public string? PageError
    {
        get => _pageError;
        private set
        {
            if (!SetProperty(ref _pageError, value)) return;
            OnPropertyChanged(nameof(HasPageError));
        }
    }
    public bool HasPageError => _pageError is not null;
    public string? CurrentNavigationId { get => _currentNavigationId; private set => SetProperty(ref _currentNavigationId, value); }
    public IAsyncRelayCommand<NavigationItem> NavigateCommand { get; }
    public IAsyncRelayCommand<string?> NavigateToViewCommand { get; }
    public IAsyncRelayCommand CloseSidePanelCommand { get; }
    public FrameworkElement? SidePanelContent
    {
        get => _sidePanelContent;
        private set
        {
            if (!SetProperty(ref _sidePanelContent, value)) return;
            OnPropertyChanged(nameof(IsSidePanelOpen));
        }
    }
    public bool IsSidePanelOpen => SidePanelContent is not null;
    public string SidePanelTitle { get => _sidePanelTitle; private set => SetProperty(ref _sidePanelTitle, value); }
    // Forwards a sidebar status action back to the owning contribution; the shell never learns
    // what the action means.
    public IRelayCommand<IStatusContribution> StatusActionCommand { get; }
    internal async Task InitializeAsync()
    {
        if (_settings is { } settings)
        {
            var values = await settings.GetValuesAsync().ConfigureAwait(true);
            if (values.IsSuccess && values.Value is { } current)
            {
                InitialValues = current;
                await ShellSettingsApplier.ApplyAsync(current);
            }
        }
        // 启动页优先恢复上一次点击的页面（导航项或直达页），保存的页面已不可用时才退回
        // 导航贡献显式声明的默认页（IsDefault），不依赖加载顺序或首次运行状态。
        var savedView = InitialValues is { } initial ? ReadString(initial, LastViewSettingId) : null;
        var restoredView = savedView is not null && _registry.Find(savedView) is not null ? savedView : null;
        if (restoredView is not null && string.Equals(restoredView, SidePanelViewId, StringComparison.Ordinal) &&
            Navigation.FirstOrDefault(candidate => string.Equals(candidate.ViewId, restoredView, StringComparison.Ordinal)) is { } restoredPanelItem)
        {
            await OpenSidePanelAsync(restoredPanelItem);
            if ((Navigation.FirstOrDefault(candidate => candidate.IsDefault)
                    ?? Navigation.FirstOrDefault(candidate => !string.Equals(candidate.ViewId, SidePanelViewId, StringComparison.Ordinal))) is { } mainItem)
                await NavigateAsync(mainItem);
        }
        else if (restoredView is not null &&
            Navigation.FirstOrDefault(candidate => string.Equals(candidate.ViewId, restoredView, StringComparison.Ordinal)) is { } restoredItem)
        {
            await NavigateAsync(restoredItem);
        }
        else if (restoredView is not null && !await NavigateDirectAsync(restoredView))
        {
            if ((Navigation.FirstOrDefault(candidate => candidate.IsDefault) ?? Navigation.FirstOrDefault()) is { } fallback)
                await NavigateAsync(fallback);
        }
        else if (restoredView is null && (Navigation.FirstOrDefault(candidate => candidate.IsDefault) ?? Navigation.FirstOrDefault()) is { } item)
            await NavigateAsync(item);
        else if (restoredView is null)
            PageError = ShellLocalization.Localize("Shell.Error.PageLoad", "页面加载失败，请重新启动应用。");
    }
    internal static string? ReadString(IReadOnlyDictionary<string, object?> values, string id) =>
        values.TryGetValue(id, out var raw) ? raw as string : null;
    private async Task NavigateAsync(NavigationItem? item)
    {
        if (item is null) return;
        if (string.Equals(item.ViewId, SidePanelViewId, StringComparison.Ordinal))
        {
            await OpenSidePanelAsync(item);
            return;
        }
        try
        {
            if (!await _navigation.NavigateAsync(item.ViewId)) return;
            Content = _navigation.Current!.View;
            PageError = null;
            _currentViewId = item.ViewId;
            _currentNavigationLabel = item.Label;
            _currentNavigationLabelKey = item.LabelKey;
            PageTitle = TranslateNavigationLabel(item.LabelKey, item.Label);
            CurrentNavigationId = item.Id;
        }
        catch (Exception)
        {
            PageError = ShellLocalization.Localize("Shell.Error.PageLoad", "页面加载失败，请重新启动应用。");
            await _dialogs.ShowErrorAsync(PageError);
            return;
        }
        await SaveLastViewAsync(item.ViewId);
    }

    // 记住最近一次成功显示的页面（本机偏好，不进入设置页）；写入失败不影响页面导航。
    private async Task SaveLastViewAsync(string viewId)
    {
        if (_settings is not Mosaic.Settings.Contracts.ISettingsCore core) return;
        if (InitialValues is { } values && string.Equals(ReadString(values, LastViewSettingId), viewId, StringComparison.Ordinal)) return;
        try
        {
            // 导航本身已经完成；本机偏好写入只做有界等待，设置管线繁忙或卡死时不得拖住后续导航与关闭。
            var result = await core.SaveModulePreferenceAsync("shell", LastViewSettingId, viewId)
                .WaitAsync(TimeSpan.FromSeconds(3));
            if (!result.IsSuccess) return;
            InitialValues = new Dictionary<string, object?>(InitialValues ?? new Dictionary<string, object?>(StringComparer.Ordinal), StringComparer.Ordinal)
            {
                [LastViewSettingId] = viewId
            };
        }
        catch (Exception)
        {
            // 本机偏好属于体验增强，读写异常不得打断导航。
        }
    }
    private async Task OpenSidePanelAsync(NavigationItem item)
    {
        CurrentNavigationId = item.Id;
        _sidePanelNavigationId = item.Id;
        if (SidePanelContent is not null) return;
        try
        {
            var factory = _registry.Find(item.ViewId);
            if (factory is null)
            {
                PageError = ShellLocalization.Localize("Shell.Error.PageLoad", "页面加载失败，请重新启动应用。");
                await _dialogs.ShowErrorAsync(PageError);
                return;
            }
            var page = factory.Create();
            _sidePanelController = page.Controller;
            await page.Controller.InitializeAsync();
            SidePanelTitle = TranslateNavigationLabel(item.LabelKey, item.Label);
            SidePanelContent = page.View;
        }
        catch (Exception)
        {
            PageError = ShellLocalization.Localize("Shell.Error.PageLoad", "页面加载失败，请重新启动应用。");
            await _dialogs.ShowErrorAsync(PageError);
        }
    }

    private async Task CloseSidePanelAsync()
    {
        var controller = _sidePanelController;
        _sidePanelController = null;
        SidePanelContent = null;
        if (controller is IAsyncDisposable disposable)
        {
            try { await disposable.DisposeAsync(); } catch { }
        }
        if (string.Equals(CurrentNavigationId, _sidePanelNavigationId, StringComparison.Ordinal))
            CurrentNavigationId = null;
        _sidePanelNavigationId = null;
    }

    private async Task NavigateToViewAsync(string? viewId)
    {
        if (string.IsNullOrWhiteSpace(viewId)) return;
        var item = Navigation.FirstOrDefault(candidate => string.Equals(candidate.ViewId, viewId, StringComparison.Ordinal));
        if (item is not null) await NavigateAsync(item);
        else await NavigateDirectAsync(viewId);
    }

    // Opens a view that has no navigation entry (e.g. the account page). The page content swaps
    // in without a navigation highlight; the title falls back to the shell default.
    private async Task<bool> NavigateDirectAsync(string viewId)
    {
        try
        {
            if (!await _navigation.NavigateAsync(viewId)) return false;
            Content = _navigation.Current!.View;
            PageError = null;
            _currentViewId = viewId;
            _currentNavigationLabel = null;
            _currentNavigationLabelKey = null;
            PageTitle = ShellLocalization.Localize("Shell.PageTitle", "工作空间");
            CurrentNavigationId = null;
        }
        catch (Exception)
        {
            PageError = ShellLocalization.Localize("Shell.Error.PageLoad", "页面加载失败，请重新启动应用。");
            await _dialogs.ShowErrorAsync(PageError);
            return false;
        }
        await SaveLastViewAsync(viewId);
        return true;
    }
    private void OnContributionsChanged(object? sender, EventArgs e)
    {
        RebuildNavigationItems();
        RebuildStatusItems();
        if (_navigation.CurrentViewId is { } currentViewId && _registry.Find(currentViewId) is null)
        {
            Content = null;
            PageTitle = ShellLocalization.Localize("Shell.PageTitle", "工作空间");
            CurrentNavigationId = null;
            var release = _navigation.ReleaseCurrentAsync();
            _removePage = ReleaseRemovedPageAsync(_removePage, release);
        }
        if (_navigation.Current is null && (Navigation.FirstOrDefault(candidate => candidate.IsDefault) ?? Navigation.FirstOrDefault()) is { } fallback)
            NavigateCommand.Execute(fallback);
    }
    private async Task ReleaseRemovedPageAsync(Task previous, ValueTask release)
    {
        await previous;
        try { await release; }
        catch (Exception)
        {
            await _dialogs.ShowErrorAsync(ShellLocalization.Localize(
                "Shell.Error.PageClose", "页面关闭未完成，请重新启动应用。"));
        }
    }
    internal async Task<bool> CanCloseAsync()
    {
        try { await _removePage.WaitAsync(CloseWaitTimeout); } catch (TimeoutException) { }
        if (NavigateCommand.ExecutionTask is { IsCompleted: false } pending)
        {
            try { await pending.WaitAsync(CloseWaitTimeout); } catch (TimeoutException) { }
        }
        return _navigation.Current is null || await _navigation.Current.Controller.CanLeaveAsync();
    }
    public async ValueTask DisposeAsync()
    {
        _registry.Changed -= OnContributionsChanged;
        MosaicLocalizationManager.LanguageChanged -= OnLanguageChanged;
        foreach (var (item, handler) in _statusActionHandlers)
            item.ActionRequested -= handler;
        _statusActionHandlers.Clear();
        _localizationRegistration?.Dispose();
        try { await _removePage.WaitAsync(CloseWaitTimeout); } catch (TimeoutException) { }
        await CloseSidePanelAsync();
        await _navigation.DisposeAsync();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RebuildNavigationItems();
        if (_currentNavigationLabel is { } label)
            PageTitle = TranslateNavigationLabel(_currentNavigationLabelKey, label);
    }

    private void RebuildNavigationItems()
    {
        _navigationItems.Clear();
        foreach (var item in _registry.Navigation)
            _navigationItems.Add(new NavigationItem(
                item.Id,
                TranslateNavigationLabel(item.LabelKey, item.Label),
                item.IconKey,
                item.ViewId,
                item.Order,
                item.LabelKey,
                item.IsDefault));
    }

    private void RebuildStatusItems()
    {
        foreach (var (item, handler) in _statusActionHandlers)
            item.ActionRequested -= handler;
        _statusActionHandlers.Clear();
        _statusItems.Clear();
        _sidebarStatusItems.Clear();
        foreach (var item in _registry.Status)
        {
            _statusItems.Add(item);
            if (item.SidebarPlacement == StatusPlacement.Bottom)
            {
                _sidebarStatusItems.Add(item);
                // A completed action (e.g. sign-out finished) may want the sidebar's target
                // page on screen; the contribution only signals, the shell navigates generically.
                EventHandler handler = (_, _) =>
                {
                    if (item.TargetViewId is { } target && !string.Equals(_navigation.CurrentViewId, target, StringComparison.Ordinal))
                        _ = NavigateToViewAsync(target);
                };
                _statusActionHandlers[item] = handler;
                item.ActionRequested += handler;
            }
        }
    }

    private static string TranslateNavigationLabel(string? labelKey, string label) =>
        labelKey is null ? label : ShellLocalization.Localize(labelKey, label);
}
