using System.Windows;
using System.Windows.Threading;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;

namespace Mosaic.Shell.Wpf;

public sealed class ShellSettingSource : ISettingSource
{
    public string ModuleId => "shell";

    public IReadOnlyList<SettingDefinition> Definitions { get; } = Localize(
    [
        new("appearance.theme", "shell", "主题", "界面配色跟随系统或固定主题", SettingValueKind.Enum, "FollowSystem", null, null, ["FollowSystem", "Light", "Dark", "HighContrast"], SettingsGroup.Appearance, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        new("ui.language", "shell", "界面语言", "选择中文或英文界面", SettingValueKind.Enum, "FollowSystem", null, null, ["FollowSystem", "Chinese", "English"], SettingsGroup.Appearance, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        new("shell.page.marginLeft", "shell", "页面左边距", "任务等内容页左侧边距", SettingValueKind.Integer, 24, 8, 64, null, SettingsGroup.Appearance, SettingCategory.Advanced, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        new("shell.page.marginTop", "shell", "页面上边距", "任务等内容页顶部边距", SettingValueKind.Integer, 18, 8, 64, null, SettingsGroup.Appearance, SettingCategory.Advanced, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        new("shell.page.marginRight", "shell", "页面右边距", "任务等内容页右侧边距", SettingValueKind.Integer, 20, 8, 64, null, SettingsGroup.Appearance, SettingCategory.Advanced, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        new("shell.page.marginBottom", "shell", "页面下边距", "任务等内容页底部边距", SettingValueKind.Integer, 20, 8, 64, null, SettingsGroup.Appearance, SettingCategory.Advanced, SettingApplyMode.Immediate, SettingPersistence.UserSettings, PreviewMode: SettingPreviewMode.Reversible),
        // 本机偏好：只用于启动时恢复上次所在页面，不在设置页生成输入项。
        new("shell.navigation.lastView", "shell", "上次所在页面", "启动时恢复上一次点击的导航页面或直达页", SettingValueKind.String, "", null, null, null, SettingsGroup.Appearance, SettingCategory.Advanced, SettingApplyMode.Immediate, SettingPersistence.UserSettings, ShowInSettings: false)
    ]);

    private static IReadOnlyList<SettingDefinition> Localize(IEnumerable<SettingDefinition> definitions)
    {
        return definitions.Select(definition => definition with
        {
            DisplayNameKey = DisplayNames.GetValueOrDefault(definition.Id, "Settings.Setting." + definition.Id),
            DescriptionKey = Descriptions.GetValueOrDefault(definition.Id, "Settings.Setting." + definition.Id + ".Description"),
            Options = definition.Kind == SettingValueKind.Enum ? OptionsFor(definition.Id) : null
        }).ToArray();
    }

    private static readonly IReadOnlyDictionary<string, string> DisplayNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["appearance.theme"] = "Settings.Setting.Appearance.Theme",
        ["ui.language"] = "Settings.Setting.Language",
        ["shell.page.marginLeft"] = "Settings.Setting.PageMarginLeft",
        ["shell.page.marginTop"] = "Settings.Setting.PageMarginTop",
        ["shell.page.marginRight"] = "Settings.Setting.PageMarginRight",
        ["shell.page.marginBottom"] = "Settings.Setting.PageMarginBottom"
    };

    private static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["appearance.theme"] = "Settings.Setting.Appearance.Theme.Description",
        ["ui.language"] = "Settings.Setting.Language.Description",
        ["shell.page.marginLeft"] = "Settings.Setting.PageMarginLeft.Description",
        ["shell.page.marginTop"] = "Settings.Setting.PageMarginTop.Description",
        ["shell.page.marginRight"] = "Settings.Setting.PageMarginRight.Description",
        ["shell.page.marginBottom"] = "Settings.Setting.PageMarginBottom.Description"
    };

    private static IReadOnlyList<SettingOption> OptionsFor(string id) => id switch
    {
        "appearance.theme" =>
        [
            new("FollowSystem", "Setting.Value.FollowSystem"),
            new("Light", "Setting.Value.Light"),
            new("Dark", "Setting.Value.Dark"),
            new("HighContrast", "Setting.Value.HighContrast")
        ],
        "ui.language" =>
        [
            new("FollowSystem", "Setting.Value.FollowSystemLanguage"),
            new("Chinese", "Setting.Value.Chinese"),
            new("English", "Setting.Value.English")
        ],
        _ => []
    };

    public Task<Mosaic.Contracts.OperationResult> ValidateAsync(IReadOnlyDictionary<string, object?> effectiveValues, CancellationToken cancellationToken = default) =>
        Task.FromResult(Mosaic.Contracts.OperationResult.Success());

    public Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ShellSettingsApplier.ApplyAsync(values);
    }
}

internal static class ShellSettingsApplier
{
    private static ShellWindow? _current;
    private static IReadOnlyDictionary<string, object?>? _latest;

    internal static void Attach(ShellWindow window)
    {
        _current = window;
        if (_latest is not null && Application.Current is not null) window.ApplyLayoutSettings(_latest);
    }

    internal static void Detach(ShellWindow window)
    {
        if (!ReferenceEquals(_current, window)) return;
        _current = null;
        // The cached snapshot belongs to the window that applied it; keeping it would push one
        // window's layout onto the next one created in the same process.
        _latest = null;
    }

    public static Task ApplyAsync(IReadOnlyDictionary<string, object?> values)
    {
        var dispatcher = _current?.Dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (!dispatcher.CheckAccess())
        {
            return dispatcher.InvokeAsync(() => ApplyCore(values)).Task;
        }
        ApplyCore(values);
        return Task.CompletedTask;
    }
    private static void ApplyCore(IReadOnlyDictionary<string, object?> values)
    {
        _latest = Application.Current is null ? null : new Dictionary<string, object?>(values);

        if (Application.Current?.Resources is { } resources)
        {
            var theme = values.TryGetValue("appearance.theme", out var setting) ? setting as string : null;
            var variant = theme switch
            {
                "Light" => MosaicThemeVariant.Light,
                "Dark" => MosaicThemeVariant.Dark,
                "HighContrast" => MosaicThemeVariant.HighContrast,
                _ => (MosaicThemeVariant?)null
            };

            if (variant is { } fixedVariant) MosaicThemeManager.Apply(resources, fixedVariant);
            else MosaicThemeManager.Attach(resources);

            var language = values.TryGetValue("ui.language", out var languageSetting) ? languageSetting as string : null;
            var resolvedLanguage = language switch
            {
                "Chinese" => MosaicLanguage.Chinese,
                "English" => MosaicLanguage.English,
                _ => MosaicLanguage.FollowSystem
            };
            MosaicLocalizationManager.SetLanguage(resolvedLanguage);
        }

        _current?.ApplyLayoutSettings(values);
    }
}
