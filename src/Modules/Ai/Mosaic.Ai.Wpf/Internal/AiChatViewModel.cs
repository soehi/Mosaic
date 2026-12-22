using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;

namespace Mosaic.Ai.Wpf.Internal;

internal sealed class AiChatBubble(bool isUser, string text, string label, string meta) : ObservableObject
{
    private string _text = text;
    private string _activity = string.Empty;
    private string _meta = meta;
    public bool IsUser { get; } = isUser;
    public string Text { get => _text; set => SetProperty(ref _text, value ?? string.Empty); }
    public string Activity { get => _activity; set { if (SetProperty(ref _activity, value ?? string.Empty)) OnPropertyChanged(nameof(HasActivity)); } }
    public bool HasActivity => Activity.Length > 0;
    public string Label { get; } = label;
    public string Meta { get => _meta; set { if (SetProperty(ref _meta, value ?? string.Empty)) OnPropertyChanged(nameof(HasMeta)); } }
    public bool HasMeta => Meta.Length > 0;
    public static AiChatBubble FromUser(string text) => new(true, text, AiLocalization.Localize("Ai.Chat.Role.User", "我"), string.Empty);
    public static AiChatBubble FromAssistant(string text, string model) => new(false, text, AiLocalization.Localize("Ai.Chat.Role.Assistant", "AI"), model ?? string.Empty);
}

/// <summary>AI 聊天侧栏：对话、连接状态与内嵌 AI/MCP 设置共用一个控制器。</summary>
internal sealed class AiChatViewModel : ObservableObject, IPageController
{
    private readonly IAiChatApi _chat;
    private readonly IDiagnosticSink _diagnostics;
    private readonly CancellationTokenSource _lifetime = new();
    private string _input = string.Empty;
    private bool _isBusy;
    private bool _isConfigured;
    private bool _loaded;
    private bool _isSettingsOpen;
    private string _configurationSummary = string.Empty;
    private string _connectionEndpoint = string.Empty;
    private string _errorMessage = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _disposed;

    private readonly IMcpServerInfo? _mcp;
    private readonly Action<string>? _copy;
    private CancellationTokenSource? _generation;

    public AiChatViewModel(IAiChatApi chat, IDiagnosticSink diagnostics, IMcpServerInfo? mcp = null, Action<string>? copy = null, AiSettingsViewModel? settings = null)
    {
        _chat = chat;
        _diagnostics = diagnostics;
        _mcp = mcp;
        _copy = copy;
        Settings = settings;
        SendCommand = new AsyncRelayCommand(SendAsync, CanSend);
        ClearCommand = new RelayCommand(Clear, () => Messages.Count > 0 && !IsBusy);
        CopyMcpCommand = new RelayCommand(CopyMcp, () => McpEndpoint.Length > 0);
        StopCommand = new RelayCommand(Stop, () => IsBusy);
        OpenSettingsCommand = new AsyncRelayCommand(() => OpenSettingsAsync(showApi: true));
        OpenApiCommand = new AsyncRelayCommand(() => OpenSettingsAsync(showApi: true));
        OpenMcpCommand = new AsyncRelayCommand(() => OpenSettingsAsync(showApi: false));
        CloseSettingsCommand = new RelayCommand(() => IsSettingsOpen = false, () => Settings?.IsBusy != true);
        if (settings is not null) settings.ConfigurationSaved += OnConfigurationSaved;
    }

    public ObservableCollection<AiChatBubble> Messages { get; } = [];
    public IAsyncRelayCommand SendCommand { get; }
    public IRelayCommand ClearCommand { get; }
    public IRelayCommand CopyMcpCommand { get; }
    public AiSettingsViewModel? Settings { get; }
    public IRelayCommand StopCommand { get; }
    public IAsyncRelayCommand OpenSettingsCommand { get; }
    public IAsyncRelayCommand OpenApiCommand { get; }
    public IAsyncRelayCommand OpenMcpCommand { get; }
    public IRelayCommand CloseSettingsCommand { get; }
    public bool IsSettingsOpen { get => _isSettingsOpen; private set { if (SetProperty(ref _isSettingsOpen, value)) OnPropertyChanged(nameof(ShowConversation)); } }
    public bool ShowConversation => !IsSettingsOpen;
    public string ConnectionLabel => IsConfigured ? AiLocalization.Localize("Ai.Chat.Connected", "已连接") : AiLocalization.Localize("Ai.Chat.Disconnected", "未连接");
    public string ConnectionDetail => IsConfigured ? _connectionEndpoint : AiLocalization.Localize("Ai.Chat.ConnectHint", "配置 AI API 后开始对话");

    public string McpEndpoint => _mcp?.Current.Endpoint ?? string.Empty;
    public bool HasMcpEndpoint => McpEndpoint.Length > 0;
    public string McpClientConfig =>
        "{\n  \"mcpServers\": {\n    \"mosaic\": {\n      \"type\": \"http\",\n      \"url\": \"" + McpEndpoint + "\"\n    }\n  }\n}";

    private void CopyMcp()
    {
        if (McpEndpoint.Length == 0) return;
        _copy?.Invoke(McpClientConfig);
        StatusMessage = AiLocalization.Localize("Ai.Chat.McpCopied", "已复制 MCP 配置，可粘贴到支持 MCP 的 AI 客户端。");
    }

    public string Input
    {
        get => _input;
        set { if (SetProperty(ref _input, value ?? string.Empty)) SendCommand.NotifyCanExecuteChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            SendCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            ClearCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(ShowWelcome));
        }
    }

    public bool IsConfigured
    {
        get => _isConfigured;
        private set
        {
            if (!SetProperty(ref _isConfigured, value)) return;
            OnPropertyChanged(nameof(ConnectionLabel));
            OnPropertyChanged(nameof(ConnectionDetail));
            OnPropertyChanged(nameof(ShowConfigurationHint));
            OnPropertyChanged(nameof(ShowWelcome));
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    public string ConfigurationSummary { get => _configurationSummary; private set => SetProperty(ref _configurationSummary, value); }
    public string ErrorMessage { get => _errorMessage; private set { if (SetProperty(ref _errorMessage, value ?? string.Empty)) OnPropertyChanged(nameof(HasError)); } }
    public string StatusMessage { get => _statusMessage; private set { if (SetProperty(ref _statusMessage, value ?? string.Empty)) OnPropertyChanged(nameof(HasStatus)); } }
    public bool HasError => ErrorMessage.Length > 0;
    public bool HasStatus => StatusMessage.Length > 0;
    public bool ShowConfigurationHint => _loaded && !IsConfigured;
    public bool ShowWelcome => _loaded && IsConfigured && Messages.Count == 0 && !IsBusy;

    public async Task InitializeAsync()
    {
        try
        {
            var result = await _chat.GetConfigurationAsync(_lifetime.Token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ErrorMessage = result.Error!.Message;
                _loaded = true;
                NotifyState();
                return;
            }
            var config = result.Value;
            IsConfigured = config.IsConfigured;
            ConfigurationSummary = config.IsConfigured ? config.Model : string.Empty;
            _connectionEndpoint = config.IsConfigured ? config.BaseUrl : string.Empty;
            OnPropertyChanged(nameof(ConnectionDetail));
            _loaded = true;
            NotifyState();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Chat.LoadFailed", "读取 AI 配置失败，请稍后重试。");
            _loaded = true;
            NotifyState();
        }
    }

    private async Task OpenSettingsAsync(bool showApi)
    {
        if (Settings is null) return;
        await Settings.InitializeAsync();
        Settings.PrepareForEmbedded(showApi);
        IsSettingsOpen = true;
    }

    private async void OnConfigurationSaved(object? sender, EventArgs e)
    {
        if (_disposed) return;
        await InitializeAsync();
        if (!IsConfigured || _disposed) return;
        IsSettingsOpen = false;
        StatusMessage = string.Format(CultureInfo.InvariantCulture,
            AiLocalization.Localize("Ai.Chat.ConnectedTo", "已连接：{0}"), ConfigurationSummary);
    }

    private void Stop()
    {
        if (!IsBusy) return;
        _generation?.Cancel();
        StatusMessage = AiLocalization.Localize("Ai.Chat.Stopped", "已停止生成，已收到的内容会保留。");
    }

    private bool CanSend() => IsConfigured && !IsBusy && !string.IsNullOrWhiteSpace(Input);

    private async Task SendAsync()
    {
        var text = Input.Trim();
        if (text.Length == 0 || IsBusy) return;
        if (!IsConfigured)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Chat.NotConfigured", "尚未配置 AI API，请先到 设置 → AI 与 MCP 填写 API 地址与模型。");
            return;
        }
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        var history = new List<AiChatMessage>(Messages.Count + 1);
        foreach (var bubble in Messages) history.Add(new AiChatMessage(bubble.IsUser ? AiChatRole.User : AiChatRole.Assistant, bubble.Text));
        history.Add(new AiChatMessage(AiChatRole.User, text));
        Messages.Add(AiChatBubble.FromUser(text));
        var assistant = AiChatBubble.FromAssistant(string.Empty, string.Empty);
        Messages.Add(assistant);
        Input = string.Empty;
        OnPropertyChanged(nameof(ShowWelcome));
        IsBusy = true;
        using var generation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _generation = generation;
        var sync = SynchronizationContext.Current;
        void Post(Action action)
        {
            if (_disposed) return;
        if (sync is null) { action(); return; }
            if (sync == SynchronizationContext.Current) action();
            else sync.Post(_ => action(), null);
        }
        try
        {
            var result = await _chat.SendStreamingAsync(history,
                delta => Post(() => assistant.Text += delta),
                activity => Post(() => assistant.Activity = assistant.Activity.Length == 0 ? activity : assistant.Activity + "\n" + activity),
                generation.Token).ConfigureAwait(true);
            if (generation.IsCancellationRequested || result.Error?.Code == ErrorCodes.Canceled)
            {
                StatusMessage = AiLocalization.Localize("Ai.Chat.Stopped", "已停止生成，已收到的内容会保留。");
                return;
            }
            if (!result.IsSuccess)
            {
                if (assistant.Text.Length == 0 && assistant.Activity.Length == 0) Messages.Remove(assistant);
                ErrorMessage = result.Error!.Message;
                if (Input.Length == 0) Input = text;
                return;
            }
            if (assistant.Text.Length == 0) assistant.Text = result.Value.Content;
            assistant.Meta = result.Value.Model;
            StatusMessage = string.Format(CultureInfo.InvariantCulture,
                AiLocalization.Localize("Ai.Chat.ReplyFrom", "回复来自 {0}"), result.Value.Model);
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            StatusMessage = AiLocalization.Localize("Ai.Chat.Stopped", "已停止生成，已收到的内容会保留。");
        }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            ErrorMessage = AiLocalization.Localize("Ai.Chat.SendFailed", "发送失败，请稍后重试。");
            if (Input.Length == 0) Input = text;
        }
        finally
        {
            _generation = null;
            IsBusy = false;
            NotifyState();
        }
    }

    private void Clear()
    {
        if (IsBusy) return;
        Messages.Clear();
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(ShowConfigurationHint));
        OnPropertyChanged(nameof(ShowWelcome));
        SendCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }

    public Task<bool> CanLeaveAsync() => Task.FromResult(true);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _generation?.Cancel();
        _lifetime.Cancel();
        if (Settings is not null)
        {
            Settings.ConfigurationSaved -= OnConfigurationSaved;
            await Settings.DisposeAsync();
        }
        _lifetime.Dispose();
    }
}
