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
    public ObservableCollection<AiChatAttachment> Attachments { get; } = [];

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
        RemoveAttachmentCommand = new RelayCommand<AiChatAttachment>(RemoveAttachment);
        Attachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasAttachments));
            SendCommand.NotifyCanExecuteChanged();
        };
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
    public IRelayCommand<AiChatAttachment> RemoveAttachmentCommand { get; }
    public bool HasAttachments => Attachments.Count > 0;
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

    /// <summary>把拖入的文件加入待发送附件：图片按图片输入发送，文本类文件把内容作为文本附上；超限或不支持的类型返回原因。</summary>
    public string? AddAttachments(IEnumerable<string> paths)
    {
        if (IsBusy) return AiLocalization.Localize("Ai.Chat.Attach.Busy", "AI 正在回复，请稍后再添加文件。");
        string? firstError = null;
        var added = 0;
        foreach (var path in paths)
        {
            if (Attachments.Count >= AiAttachmentLimits.MaxPerMessage)
            {
                firstError ??= string.Format(CultureInfo.InvariantCulture,
                    LocalizeFormat("Ai.Chat.Attach.TooMany", "每条消息最多添加 {0} 个文件。", AiAttachmentLimits.MaxPerMessage));
                break;
            }
            var error = TryAddAttachment(path);
            if (error is null) added++;
            else firstError ??= error;
        }
        if (added > 0) ErrorMessage = string.Empty;
        if (firstError is not null) ErrorMessage = firstError;
        return firstError;
    }

    /// <summary>
    /// 把剪贴板里的文本当作「文件地址」处理。规则：整段文本必须恰好是一个存在的本地文件路径
    /// （允许首尾空白与一对引号）；路径混在其他文字里时返回 false，按普通文本发送，避免误判。
    /// </summary>
    public bool TryAddPastedFileAddress(string? text)
    {
        if (!TryReadFileAddress(text, out var candidate)) return false;
        var error = TryAddAttachment(candidate);
        if (error is null) ErrorMessage = string.Empty;
        else ErrorMessage = error;
        return true;
    }

    /// <summary>
    /// 「文件地址」判定规则（粘贴与发送共用）：整段文本必须恰好是一个存在的本地文件路径——
    /// 去掉首尾空白与一对外层引号后不能含空白或非法路径字符，必须是文件而不是文件夹，
    /// 且扩展名属于支持的图片或文本类型。不满足时按普通文本处理，避免误判。
    /// </summary>
    private static bool TryReadFileAddress(string? text, out string candidate)
    {
        candidate = string.Empty;
        var trimmed = (text ?? string.Empty).Trim();
        var quote = trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && (trimmed[0] == (char)34 || trimmed[0] == (char)39) ? trimmed[0] : (char)0;
        var value = quote == (char)0 ? trimmed : trimmed[1..^1].Trim();
        if (value.Length == 0) return false;
        var invalid = new string(System.IO.Path.GetInvalidPathChars()) + ' ';
        if (value.IndexOfAny(invalid.ToCharArray()) >= 0) return false;
        if (System.IO.Directory.Exists(value) || !System.IO.File.Exists(value)) return false;
        var extension = System.IO.Path.GetExtension(value);
        if (!AiAttachmentLimits.ImageTypes.ContainsKey(extension) && !AiAttachmentLimits.TextTypes.ContainsKey(extension)) return false;
        candidate = value;
        return true;
    }

    /// <summary>
    /// 发送前把输入框里「整行恰好是一个本地文件地址」的行改成待发送附件：
    /// 命中的行从文字里移除，其余行原样保留；读取失败时撤销本次已添加的附件并返回错误。
    /// </summary>
    private string ExtractFileAddressLines(string text)
    {
        var lines = text.Replace(((char)13).ToString(), string.Empty).Split((char)10);
        var kept = new List<string>(lines.Length);
        var added = new List<AiChatAttachment>();
        foreach (var line in lines)
        {
            if (!TryReadFileAddress(line, out var candidate))
            {
                kept.Add(line);
                continue;
            }
            if (Attachments.Count >= AiAttachmentLimits.MaxPerMessage)
            {
                Rollback(added);
                ErrorMessage = LocalizeFormat("Ai.Chat.Attach.TooMany", "每条消息最多添加 {0} 个文件。", AiAttachmentLimits.MaxPerMessage);
                return text;
            }
            var error = TryAddAttachment(candidate);
            if (error is not null)
            {
                Rollback(added);
                ErrorMessage = error;
                return text;
            }
            added.Add(Attachments[^1]);
        }
        if (added.Count == 0) return text;
        ErrorMessage = string.Empty;
        return string.Join(System.Environment.NewLine, kept).Trim();
    }

    private void Rollback(List<AiChatAttachment> added)
    {
        foreach (var attachment in added) Attachments.Remove(attachment);
    }

    private string? TryAddAttachment(string path)
    {
        try
        {
            var name = System.IO.Path.GetFileName(path);
            var extension = System.IO.Path.GetExtension(path);
            var info = new System.IO.FileInfo(path);
            if (System.IO.Directory.Exists(path))
                return LocalizeFormat("Ai.Chat.Attach.Folder", "不能添加文件夹，请拖入文件：{0}", name);
            var isImage = AiAttachmentLimits.ImageTypes.ContainsKey(extension);
            var isText = AiAttachmentLimits.TextTypes.ContainsKey(extension);
            if (!isImage && !isText)
                return LocalizeFormat("Ai.Chat.Attach.Unsupported", "暂不支持 {0} 类型的文件，可拖入图片或 txt、md、csv、json、xml、log 文件。", name);
            var max = isImage ? AiAttachmentLimits.MaxImageBytes : AiAttachmentLimits.MaxFileBytes;
            var data = System.IO.File.ReadAllBytes(path);
            if (data.Length == 0)
                return LocalizeFormat("Ai.Chat.Attach.Empty", "{0} 是空文件。", name);
            if (data.Length > max)
                return LocalizeFormat("Ai.Chat.Attach.TooLarge", "{0} 超过大小限制（{1} MB）。", name, max / (1024 * 1024));
            Attachments.Add(new AiChatAttachment(name,
                isImage ? AiChatAttachmentKind.Image : AiChatAttachmentKind.File,
                isImage ? AiAttachmentLimits.ImageTypes[extension] : AiAttachmentLimits.TextTypes[extension], data));
            return null;
        }
        catch (Exception exception)
        {
            _diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            return LocalizeFormat("Ai.Chat.Attach.ReadFailed", "无法读取文件：{0}", System.IO.Path.GetFileName(path));
        }
    }

    private void RemoveAttachment(AiChatAttachment? attachment)
    {
        if (attachment is not null) Attachments.Remove(attachment);
    }

    private static string LocalizeFormat(string key, string fallback, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, AiLocalization.Localize(key, fallback), args);

    private void Stop()
    {
        if (!IsBusy) return;
        _generation?.Cancel();
        StatusMessage = AiLocalization.Localize("Ai.Chat.Stopped", "已停止生成，已收到的内容会保留。");
    }

    private bool CanSend() => IsConfigured && !IsBusy && (Attachments.Count > 0 || !string.IsNullOrWhiteSpace(Input));

    private async Task SendAsync()
    {
        var text = Input.Trim();
        if ((text.Length == 0 && Attachments.Count == 0) || IsBusy) return;
        if (!IsConfigured)
        {
            ErrorMessage = AiLocalization.Localize("Ai.Chat.NotConfigured", "尚未配置 AI API，请先打开右侧的「连接与设置」填写 API 地址与模型。");;
            return;
        }
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        if (text.Length > 0)
        {
            text = ExtractFileAddressLines(text);
            // 转换后只剩附件（整段输入都是文件地址）时照常发送附件。
            if (ErrorMessage.Length > 0) return;
        }
        var history = new List<AiChatMessage>(Messages.Count + 1);
        foreach (var bubble in Messages) history.Add(new AiChatMessage(bubble.IsUser ? AiChatRole.User : AiChatRole.Assistant, bubble.Text));
        var attachments = Attachments.ToArray();
        history.Add(new AiChatMessage(AiChatRole.User, text, attachments));
        var shown = text.Length == 0
            ? string.Join(" ", attachments.Select(item => item.Name))
            : attachments.Length == 0 ? text : text + " " + string.Join(" ", attachments.Select(item => "[" + item.Name + "]"));
        Messages.Add(AiChatBubble.FromUser(shown));
        Attachments.Clear();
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
