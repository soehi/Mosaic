using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Ai.Wpf.Internal;

internal sealed record McpToolRow(string Name, string Description);

/// <summary>
/// 设置 → «AI 与 MCP» 页：AI API 入口（地址/密钥/模型/系统提示词、保存与测试连接）与
/// 本地 MCP 入口（开关/端口、运行状态、端点、客户端配置 JSON 与工具清单）。
/// </summary>
internal sealed class AiSettingsViewModel : ObservableObject, IPageController
{
    private readonly ISettingsApi _settings;
    private readonly IAiChatApi _chat;
    private readonly IMcpServerInfo? _mcp;
    private readonly IDiagnosticSink _diagnostics;
    private readonly Action<string> _copyText;
    private readonly CancellationTokenSource _lifetime = new();
    private string _baseUrl = AiDefaults.BaseUrl;
    private string _apiKey = string.Empty;
    private string _model = AiDefaults.Model;
    private string _systemPrompt = AiDefaults.SystemPrompt;
    private bool _mcpEnabled = true;
    private string _mcpPortText = AiDefaults.McpPort.ToString(CultureInfo.InvariantCulture);
    private string _mcpEndpoint = string.Empty;
    private string _mcpStatusText = string.Empty;
    private string _statusMessage = string.Empty;
    private string _errorMessage = string.Empty;
    private bool _isBusy;
    private bool _imageInput;
    private string _contextMessagesText = AiDefaults.ContextMessages.ToString(CultureInfo.InvariantCulture);
    private bool _isCompact;
    private bool _showApiSection = true;
    private bool _showMcpSection = true;
    private bool _disposed;

    public AiSettingsViewModel(
        ISettingsApi settings,
        IAiChatApi chat,
        IMcpServerInfo? mcp,
        IDiagnosticSink diagnostics,
        Action<string>? copyText = null)
    {
        _settings = settings;
        _chat = chat;
        _mcp = mcp;
        _diagnostics = diagnostics;
        _copyText = copyText ?? DefaultCopy;
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => IsIdle);
        TestCommand = new AsyncRelayCommand(TestAsync, () => IsIdle);
        CopyEndpointCommand = new RelayCommand(CopyEndpoint, () => McpEndpoint.Length > 0);
        CopyConfigCommand = new RelayCommand(CopyConfig);
        ShowApiCommand = new RelayCommand(() => SelectSection(api: true));
        ShowMcpCommand = new RelayCommand(() => SelectSection(api: false));
        FetchModelsCommand = new AsyncRelayCommand(FetchModelsAsync, () => !IsBusy && !IsFetchingModels);
        ToggleApiKeyCommand = new RelayCommand(() => IsApiKeyVisible = !IsApiKeyVisible);
        ClearModelsCommand = new RelayCommand(ClearModels);
    }

    public ObservableCollection<McpToolRow> Tools { get; } = [];
    /// <summary>宿主创建的视图，供聊天侧栏内嵌复用。</summary>
    public System.Windows.FrameworkElement? EmbeddedView { get; set; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand TestCommand { get; }
    public IRelayCommand CopyEndpointCommand { get; }
    public IRelayCommand CopyConfigCommand { get; }
    public IRelayCommand ShowApiCommand { get; }
    public IRelayCommand ShowMcpCommand { get; }
    public IAsyncRelayCommand FetchModelsCommand { get; }
    public IRelayCommand ToggleApiKeyCommand { get; }
    public IRelayCommand ClearModelsCommand { get; }

    /// <summary>聊天侧栏内嵌时使用紧凑布局；设置页保持完整布局。</summary>
    public bool IsCompact
    {
        get => _isCompact;
        private set
        {
            if (!SetProperty(ref _isCompact, value)) return;
            OnPropertyChanged(nameof(ShowHeader));
            OnPropertyChanged(nameof(ShowSectionPicker));
        }
    }
    public bool ShowHeader => !IsCompact;
    public bool ShowSectionPicker => IsCompact;
    public bool ShowApiSection { get => _showApiSection; private set => SetProperty(ref _showApiSection, value); }
    public bool ShowMcpSection { get => _showMcpSection; private set => SetProperty(ref _showMcpSection, value); }

    public void PrepareForEmbedded(bool showApi = true)
    {
        IsCompact = true;
        SelectSection(showApi);
    }

    private void SelectSection(bool api)
    {
        ShowApiSection = api || !IsCompact;
        ShowMcpSection = !api || !IsCompact;
    }

    /// <summary>保存成功后通知聊天侧栏重新读取连接配置。</summary>
    public event EventHandler? ConfigurationSaved;

    public string BaseUrl { get => _baseUrl; set => SetProperty(ref _baseUrl, value ?? string.Empty); }
    public string ApiKey { get => _apiKey; set { if (SetProperty(ref _apiKey, value ?? string.Empty)) OnPropertyChanged(nameof(HasApiKey)); } }

    /// <summary>API Key 是否以明文显示；默认密文，仅用户点击「显示」时临时可见。</summary>
    public bool IsApiKeyVisible
    {
        get => _isApiKeyVisible;
        set
        {
            if (!SetProperty(ref _isApiKeyVisible, value)) return;
            OnPropertyChanged(nameof(HasApiKey));
        }
    }
    private bool _isApiKeyVisible;
    public bool HasApiKey => ApiKey.Length > 0;

    /// <summary>模型是否支持图片输入；开启后拖入聊天的图片会随消息一起发送。</summary>
    public bool ImageInput { get => _imageInput; set => SetProperty(ref _imageInput, value); }

    /// <summary>随每条消息携带的历史消息条数（1–100），控制上下文长度与请求体积。</summary>
    public string ContextMessagesText
    {
        get => _contextMessagesText;
        set
        {
            if (!SetProperty(ref _contextMessagesText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(ContextMessagesValid));
        }
    }

    public bool ContextMessagesValid => int.TryParse(ContextMessagesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 100;

    /// <summary>
    /// 测试连接结束后触发：宿主用轻量弹窗显示结果（成功/失败、标题与说明）。
    /// 参数依次为：是否成功、标题、正文。
    /// </summary>
    public event Action<bool, string, string>? TestCompleted;

    /// <summary>模型名称：可直接输入，或从「获取模型」返回的列表中选择。</summary>
    public string Model { get => _model; set => SetProperty(ref _model, value ?? string.Empty); }

    public ObservableCollection<string> AvailableModels { get; } = [];

    public bool IsFetchingModels
    {
        get => _isFetchingModels;
        private set
        {
            if (!SetProperty(ref _isFetchingModels, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            FetchModelsCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
            TestCommand.NotifyCanExecuteChanged();
        }
    }
    private bool _isFetchingModels;

    public bool ShowModelList => AvailableModels.Count > 0;
    public string SystemPrompt { get => _systemPrompt; set => SetProperty(ref _systemPrompt, value ?? string.Empty); }

    public bool McpEnabled { get => _mcpEnabled; set => SetProperty(ref _mcpEnabled, value); }

    public string McpPortText
    {
        get => _mcpPortText;
        set { if (SetProperty(ref _mcpPortText, value ?? string.Empty)) OnPropertyChanged(nameof(McpClientConfig)); }
    }

    public string McpEndpoint
    {
        get => _mcpEndpoint;
        private set
        {
            if (!SetProperty(ref _mcpEndpoint, value ?? string.Empty)) return;
            CopyEndpointCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(McpClientConfig));
        }
    }

    public string McpStatusText { get => _mcpStatusText; private set => SetProperty(ref _mcpStatusText, value ?? string.Empty); }
    public string StatusMessage { get => _statusMessage; private set { if (SetProperty(ref _statusMessage, value ?? string.Empty)) OnPropertyChanged(nameof(HasStatus)); } }
    public string ErrorMessage { get => _errorMessage; private set { if (SetProperty(ref _errorMessage, value ?? string.Empty)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasStatus => StatusMessage.Length > 0;
    public bool HasError => ErrorMessage.Length > 0;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            SaveCommand.NotifyCanExecuteChanged();
            TestCommand.NotifyCanExecuteChanged();
            FetchModelsCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>没有进行中的保存、测试或模型获取；用于统一禁用会互相冲突的操作。</summary>
    public bool IsIdle => !IsBusy && !IsFetchingModels;

    private async Task FetchModelsAsync()
    {
        if (!IsIdle) return;
        var baseUrl = BaseUrl.Trim();
        if (baseUrl.Length == 0)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Settings.Models.NeedBaseUrl", "请先填写 AI API 地址，再获取模型列表。");
            return;
        }
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        IsFetchingModels = true;
        try
        {
            var result = await _chat.ListModelsAsync(baseUrl, ApiKey.Trim(), _lifetime.Token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ErrorMessage = result.Error!.Message;
                return;
            }
            AvailableModels.Clear();
            foreach (var name in result.Value.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
                AvailableModels.Add(name);
            OnPropertyChanged(nameof(ShowModelList));
            var current = Model.Trim();
            if (current.Length > 0 && !AvailableModels.Contains(current, StringComparer.Ordinal)) AvailableModels.Insert(0, current);
            if (current.Length == 0 && AvailableModels.Count > 0) Model = AvailableModels[0];
            StatusMessage = string.Format(CultureInfo.InvariantCulture,
                AiLocalization.Localize("Ai.Settings.Models.Fetched", "已获取 {0} 个模型，请选择或直接填写模型名称。"), AvailableModels.Count);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Settings.Models.Failed", "获取模型列表失败，请检查 API 地址与密钥。");
        }
        finally
        {
            IsFetchingModels = false;
        }
    }

    private void ClearModels()
    {
        AvailableModels.Clear();
        OnPropertyChanged(nameof(ShowModelList));
        OnPropertyChanged(nameof(IsFetchingModels));
    }

    /// <summary>可直接粘贴到 MCP 客户端配置里的 JSON 片段。</summary>
    public string McpClientConfig =>
        "{\n  \"mcpServers\": {\n    \"mosaic\": {\n      \"type\": \"http\",\n      \"url\": \"" + McpEndpoint + "\"\n    }\n  }\n}";

    public async Task InitializeAsync()
    {
        await LoadAsync().ConfigureAwait(true);
        // 内嵌在聊天侧栏时每次打开都保持紧凑布局与所选分区。
        if (IsCompact) SelectSection(ShowApiSection);
    }

    private async Task LoadAsync()
    {
        try
        {
            var result = await _settings.GetValuesAsync(_lifetime.Token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ErrorMessage = result.Error!.Message;
                RefreshMcp();
                return;
            }
            var values = result.Value;
            BaseUrl = ReadText(values, AiSettingIds.BaseUrl) ?? AiDefaults.BaseUrl;
            ApiKey = ReadText(values, AiSettingIds.ApiKey) ?? string.Empty;
            Model = ReadText(values, AiSettingIds.Model) ?? AiDefaults.Model;
            OnPropertyChanged(nameof(HasApiKey));
            ClearModels();
            SystemPrompt = ReadText(values, AiSettingIds.SystemPrompt) ?? AiDefaults.SystemPrompt;
            ImageInput = ReadBool(values, AiSettingIds.ImageInput) ?? AiDefaults.ImageInput;
            ContextMessagesText = (ReadInt(values, AiSettingIds.ContextMessages) ?? AiDefaults.ContextMessages).ToString(CultureInfo.InvariantCulture);
            McpEnabled = ReadBool(values, AiSettingIds.McpEnabled) ?? true;
            McpPortText = (ReadInt(values, AiSettingIds.McpPort) ?? AiDefaults.McpPort).ToString(CultureInfo.InvariantCulture);
            RefreshMcp();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Settings.LoadFailed", "读取设置失败，请稍后重试。");
            RefreshMcp();
        }
    }

    private void RefreshMcp()
    {
        var info = _mcp?.Current;
        var port = info?.Port ?? (int.TryParse(McpPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : AiDefaults.McpPort);
        McpEndpoint = info?.Endpoint ?? string.Format(CultureInfo.InvariantCulture, "http://127.0.0.1:{0}/mcp", port);
        McpStatusText = info is null
            ? AiLocalization.Localize("Ai.Mcp.Status.Unknown", "状态未知")
            : !info.Enabled
                ? AiLocalization.Localize("Ai.Mcp.Status.Disabled", "已停用（重启后生效）")
                : info.Running
                    ? AiLocalization.Localize("Ai.Mcp.Status.Running", "运行中")
                    : AiLocalization.Localize("Ai.Mcp.Status.Stopped", "已停止（重启后生效）");
        Tools.Clear();
        foreach (var tool in info?.Tools is { Count: > 0 } live ? live : AiDefaults.McpTools)
            Tools.Add(new McpToolRow(tool.Name, tool.Description));
    }

    private async Task SaveAsync()
    {
        if (IsBusy) return;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        var baseUrl = BaseUrl.Trim();
        var model = Model.Trim();
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            ErrorMessage = AiLocalization.Localize("Ai.Settings.BaseUrlInvalid", "API 地址需以 http:// 或 https:// 开头，例如 https://api.openai.com/v1。");
            return;
        }
        if (baseUrl.Length > 0 && model.Length == 0)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Settings.ModelRequired", "请填写模型名称，例如 gpt-4o-mini。");
            return;
        }
        if (!ContextMessagesValid)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Settings.ContextInvalid", "上下文长度需为 1–100 之间的整数。");
            return;
        }
        if (!int.TryParse(McpPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port < 1024 || port > 65535)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Settings.PortInvalid", "MCP 端口需为 1024–65535 之间的整数。");
            return;
        }
        IsBusy = true;
        try
        {
            var changes = new Dictionary<string, object?>
            {
                [AiSettingIds.BaseUrl] = baseUrl,
                [AiSettingIds.ApiKey] = ApiKey.Trim(),
                [AiSettingIds.Model] = model,
                [AiSettingIds.SystemPrompt] = SystemPrompt.Trim(),
                [AiSettingIds.ImageInput] = ImageInput,
                [AiSettingIds.ContextMessages] = int.Parse(ContextMessagesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture),
                [AiSettingIds.McpEnabled] = McpEnabled,
                [AiSettingIds.McpPort] = port
            };
            var session = await _settings.BeginEditSessionAsync(_lifetime.Token).ConfigureAwait(true);
            if (!session.IsSuccess)
            {
                ErrorMessage = session.Error!.Message;
                return;
            }
            await using var edit = session.Value;
            var preview = await edit.PreviewAsync(changes, 1, _lifetime.Token).ConfigureAwait(true);
            if (!preview.IsSuccess)
            {
                ErrorMessage = preview.Error!.Message;
                return;
            }
            if (preview.Value.Errors.Count > 0)
            {
                ErrorMessage = preview.Value.Errors.Values.First().Message;
                return;
            }
            var commit = await edit.CommitAsync(1, _lifetime.Token).ConfigureAwait(true);
            if (!commit.IsSuccess)
            {
                ErrorMessage = commit.Error!.Message;
                return;
            }
            StatusMessage = AiLocalization.Localize("Ai.Settings.Saved", "已保存。MCP 开关与端口的修改在重启 Mosaic 后生效。");
            RefreshMcp();
            ConfigurationSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Settings.SaveFailed", "保存失败，请稍后重试。");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 使用界面上当前填写的地址、密钥与模型测试连接，不需要先保存；结果通过轻量弹窗显示。
    /// </summary>
    private async Task TestAsync()
    {
        if (IsBusy) return;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        var baseUrl = BaseUrl.Trim();
        var model = Model.Trim();
        if (baseUrl.Length == 0 || (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            ReportTestResult(false,
                AiLocalization.Localize("Ai.Settings.Test.InvalidTitle", "还无法测试连接"),
                AiLocalization.Localize("Ai.Settings.BaseUrlInvalid", "API 地址需以 http:// 或 https:// 开头，例如 https://api.openai.com/v1。"));
            return;
        }
        if (model.Length == 0)
        {
            ReportTestResult(false,
                AiLocalization.Localize("Ai.Settings.Test.InvalidTitle", "还无法测试连接"),
                AiLocalization.Localize("Ai.Settings.ModelRequired", "请填写模型名称，例如 gpt-4o-mini。"));
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _chat.TestAsync(baseUrl, ApiKey.Trim(), model, _lifetime.Token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ReportTestResult(false,
                    AiLocalization.Localize("Ai.Settings.Test.FailedTitle", "连接失败"),
                    result.Error!.Message);
                return;
            }
            ReportTestResult(true,
                string.Format(CultureInfo.InvariantCulture,
                    AiLocalization.Localize("Ai.Settings.Test.OkTitle", "已连接到 {0}"), result.Value.Model),
                string.Format(CultureInfo.InvariantCulture,
                    AiLocalization.Localize("Ai.Settings.TestOk", "连接成功：{0} 回复“{1}”"), result.Value.Model, Shorten(result.Value.Content, 160)));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ReportTestResult(false,
                AiLocalization.Localize("Ai.Settings.Test.FailedTitle", "连接失败"),
                AiLocalization.Localize("Ai.Settings.TestFailed", "测试连接失败，请稍后重试。"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ReportTestResult(bool succeeded, string title, string message)
    {
        TestCompleted?.Invoke(succeeded, title, message);
        if (succeeded) StatusMessage = title;
        else ErrorMessage = message;
    }

    private void CopyEndpoint()
    {
        if (McpEndpoint.Length == 0) return;
        Copy(McpEndpoint, AiLocalization.Localize("Ai.Settings.CopiedEndpoint", "已复制 MCP 端点。"));
    }

    private void CopyConfig()
    {
        Copy(McpClientConfig, AiLocalization.Localize("Ai.Settings.CopiedConfig", "已复制 MCP 客户端配置。"));
    }

    private void Copy(string text, string success)
    {
        ErrorMessage = string.Empty;
        try
        {
            _copyText(text);
            StatusMessage = success;
        }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Settings.CopyFailed", "无法写入剪贴板，请手动选择文本复制。");
        }
    }

    private static string? ReadText(IReadOnlyDictionary<string, object?> values, string id) =>
        values.TryGetValue(id, out var value) && value is string text ? text.Trim() : null;

    private static bool? ReadBool(IReadOnlyDictionary<string, object?> values, string id) =>
        values.TryGetValue(id, out var value) && value is bool flag ? flag : null;

    private static int? ReadInt(IReadOnlyDictionary<string, object?> values, string id) =>
        values.TryGetValue(id, out var value) && value is int number ? number : null;

    private static string Shorten(string text, int max)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }

    private static void DefaultCopy(string text) => System.Windows.Clipboard.SetText(text);

    public Task<bool> CanLeaveAsync() => Task.FromResult(true);

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
