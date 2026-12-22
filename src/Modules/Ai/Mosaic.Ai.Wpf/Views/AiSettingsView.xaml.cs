using System.Windows.Controls;
using Mosaic.Ai.Wpf.Internal;

namespace Mosaic.Ai.Wpf.Views;

public partial class AiSettingsView : UserControl
{
    private bool _syncingKey;

    public AiSettingsView() => InitializeComponent();

    // PasswordBox.Password 不是依赖属性，无法直接绑定：在这里把输入同步到视图模型。
    private void OnApiKeyPasswordChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_syncingKey || DataContext is not AiSettingsViewModel model) return;
        _syncingKey = true;
        try { model.ApiKey = ApiKeyBox.Password; }
        finally { _syncingKey = false; }
    }

    protected override void OnPropertyChanged(System.Windows.DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != System.Windows.FrameworkElement.DataContextProperty && e.Property != IsVisibleProperty) return;
        SyncKey();
    }

    private void SyncKey()
    {
        if (DataContext is not AiSettingsViewModel model) return;
        if (string.Equals(ApiKeyBox.Password, model.ApiKey, System.StringComparison.Ordinal)) return;
        _syncingKey = true;
        try { ApiKeyBox.Password = model.ApiKey; }
        finally { _syncingKey = false; }
    }
}
