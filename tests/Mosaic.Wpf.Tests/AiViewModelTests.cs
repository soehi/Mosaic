using Mosaic.Ai.Contracts;
using Mosaic.Ai.Wpf.Internal;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class AiViewModelTests
{
    private static Dictionary<string, object?> ConfiguredValues() => new()
    {
        [AiSettingIds.BaseUrl] = "https://api.example.com/v1",
        [AiSettingIds.ApiKey] = "sk-test",
        [AiSettingIds.Model] = "gpt-test",
        [AiSettingIds.SystemPrompt] = "系统提示",
        [AiSettingIds.McpEnabled] = true,
        [AiSettingIds.McpPort] = 39217
    };

    private static McpServerInfo RunningMcp() => new(true, true, 39217, "http://127.0.0.1:39217/mcp",
        [new("list_tasks", "列出任务"), new("import_tasks", "导入任务")]);

    [Fact]
    public async Task Chat_initialize_when_configured_shows_summary_and_welcome()
    {
        var chat = new FakeChat { Configuration = new("https://api.example.com/v1", "sk-test", "gpt-test", "系统提示") };
        var viewModel = new AiChatViewModel(chat, new Diagnostics());

        await viewModel.InitializeAsync();

        Assert.True(viewModel.IsConfigured);
        Assert.False(viewModel.ShowConfigurationHint);
        Assert.True(viewModel.ShowWelcome);
        Assert.Contains("gpt-test", viewModel.ConfigurationSummary);
        Assert.False(viewModel.SendCommand.CanExecute(null));
        viewModel.Input = "你好";
        Assert.True(viewModel.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task Chat_initialize_when_unconfigured_shows_hint()
    {
        var chat = new FakeChat { Configuration = new(string.Empty, string.Empty, string.Empty, string.Empty) };
        var viewModel = new AiChatViewModel(chat, new Diagnostics());

        await viewModel.InitializeAsync();

        Assert.False(viewModel.IsConfigured);
        Assert.True(viewModel.ShowConfigurationHint);
        Assert.False(viewModel.ShowWelcome);
        viewModel.Input = "你好";
        Assert.False(viewModel.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task Chat_send_appends_user_and_assistant_bubbles()
    {
        var chat = new FakeChat();
        var viewModel = new AiChatViewModel(chat, new Diagnostics());
        await viewModel.InitializeAsync();
        viewModel.Input = "帮我整理任务";

        await viewModel.SendCommand.ExecuteAsync(null);

        Assert.Equal(2, viewModel.Messages.Count);
        Assert.True(viewModel.Messages[0].IsUser);
        Assert.Equal("帮我整理任务", viewModel.Messages[0].Text);
        Assert.False(viewModel.Messages[1].IsUser);
        Assert.Equal("好的", viewModel.Messages[1].Text);
        Assert.Equal("gpt-test", viewModel.Messages[1].Meta);
        Assert.Equal(string.Empty, viewModel.Input);
        Assert.Contains("gpt-test", viewModel.StatusMessage);
        Assert.False(viewModel.HasError);
        Assert.Single(chat.Sent);
        Assert.Equal("帮我整理任务", chat.Sent[0][^1].Content);
    }

    [Fact]
    public async Task Chat_send_failure_restores_input_and_shows_error()
    {
        var chat = new FakeChat { SendError = new(ErrorCodes.ValidationFailed, "API Key 无效") };
        var viewModel = new AiChatViewModel(chat, new Diagnostics());
        await viewModel.InitializeAsync();
        viewModel.Input = "你好";

        await viewModel.SendCommand.ExecuteAsync(null);

        Assert.Equal("你好", viewModel.Input);
        Assert.Equal("API Key 无效", viewModel.ErrorMessage);
        Assert.True(viewModel.HasError);
        Assert.Single(viewModel.Messages);
        Assert.True(viewModel.Messages[0].IsUser);
    }

    [Fact]
    public async Task Chat_clear_removes_messages_and_errors()
    {
        var viewModel = new AiChatViewModel(new FakeChat(), new Diagnostics());
        await viewModel.InitializeAsync();
        viewModel.Input = "你好";
        await viewModel.SendCommand.ExecuteAsync(null);

        viewModel.ClearCommand.Execute(null);

        Assert.Empty(viewModel.Messages);
        Assert.True(viewModel.ShowWelcome);
        Assert.False(viewModel.ClearCommand.CanExecute(null));
    }

    [Fact]
    public async Task Settings_initialize_loads_values_and_running_mcp()
    {
        var settings = new FakeSettings { Values = ConfiguredValues() };
        var mcp = new FakeMcp { Current = RunningMcp() };
        var viewModel = new AiSettingsViewModel(settings, new FakeChat(), mcp, new Diagnostics(), _ => { });

        await viewModel.InitializeAsync();

        Assert.Equal("https://api.example.com/v1", viewModel.BaseUrl);
        Assert.Equal("sk-test", viewModel.ApiKey);
        Assert.Equal("gpt-test", viewModel.Model);
        Assert.Equal("系统提示", viewModel.SystemPrompt);
        Assert.True(viewModel.McpEnabled);
        Assert.Equal("39217", viewModel.McpPortText);
        Assert.Equal("http://127.0.0.1:39217/mcp", viewModel.McpEndpoint);
        Assert.Equal("运行中", viewModel.McpStatusText);
        Assert.Equal(2, viewModel.Tools.Count);
        Assert.Contains("http://127.0.0.1:39217/mcp", viewModel.McpClientConfig);
        Assert.Contains("\"type\": \"http\"", viewModel.McpClientConfig);
        Assert.True(viewModel.CopyEndpointCommand.CanExecute(null));
    }

    [Fact]
    public async Task Settings_without_mcp_info_uses_configured_port_and_fallback_tools()
    {
        var values = ConfiguredValues();
        values[AiSettingIds.McpPort] = 40000;
        var settings = new FakeSettings { Values = values };
        var viewModel = new AiSettingsViewModel(settings, new FakeChat(), null, new Diagnostics(), _ => { });

        await viewModel.InitializeAsync();

        Assert.Equal("40000", viewModel.McpPortText);
        Assert.Equal("http://127.0.0.1:40000/mcp", viewModel.McpEndpoint);
        Assert.Equal("状态未知", viewModel.McpStatusText);
        Assert.Equal(AiDefaults.McpTools.Count, viewModel.Tools.Count);
    }

    [Fact]
    public async Task Settings_save_commits_ai_and_mcp_values()
    {
        var settings = new FakeSettings { Values = ConfiguredValues() };
        var viewModel = new AiSettingsViewModel(settings, new FakeChat(), new FakeMcp { Current = RunningMcp() }, new Diagnostics(), _ => { });
        await viewModel.InitializeAsync();
        viewModel.BaseUrl = "https://api.deepseek.com/v1";
        viewModel.ApiKey = "sk-new";
        viewModel.Model = "deepseek-chat";
        viewModel.SystemPrompt = "新的提示词";
        viewModel.McpEnabled = false;
        viewModel.McpPortText = "41234";

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.False(viewModel.HasError, viewModel.ErrorMessage);
        Assert.True(viewModel.HasStatus);
        var commit = Assert.Single(settings.Commits);
        Assert.Equal("https://api.deepseek.com/v1", commit[AiSettingIds.BaseUrl]);
        Assert.Equal("sk-new", commit[AiSettingIds.ApiKey]);
        Assert.Equal("deepseek-chat", commit[AiSettingIds.Model]);
        Assert.Equal("新的提示词", commit[AiSettingIds.SystemPrompt]);
        Assert.Equal(false, commit[AiSettingIds.McpEnabled]);
        Assert.Equal(41234, commit[AiSettingIds.McpPort]);
    }

    [Fact]
    public async Task Settings_save_rejects_invalid_base_url_model_and_port()
    {
        var settings = new FakeSettings { Values = ConfiguredValues() };
        var viewModel = new AiSettingsViewModel(settings, new FakeChat(), null, new Diagnostics(), _ => { });
        await viewModel.InitializeAsync();

        viewModel.BaseUrl = "ftp://example.com";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasError);
        Assert.Empty(settings.Commits);

        viewModel.BaseUrl = "https://api.example.com/v1";
        viewModel.Model = "  ";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasError);
        Assert.Empty(settings.Commits);

        viewModel.Model = "gpt-test";
        viewModel.McpPortText = "70000";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(viewModel.HasError);
        Assert.Empty(settings.Commits);
    }

    [Fact]
    public async Task Settings_test_connection_reports_success_then_failure()
    {
        var chat = new FakeChat();
        var viewModel = new AiSettingsViewModel(new FakeSettings { Values = ConfiguredValues() }, chat, null, new Diagnostics(), _ => { });
        await viewModel.InitializeAsync();

        await viewModel.TestCommand.ExecuteAsync(null);

        Assert.Equal(1, chat.Tests);
        Assert.Contains("gpt-test", viewModel.StatusMessage);
        Assert.Contains("OK", viewModel.StatusMessage);
        Assert.False(viewModel.HasError);

        chat.TestError = new(ErrorCodes.ValidationFailed, "AI API 拒绝访问（HTTP 401）");
        await viewModel.TestCommand.ExecuteAsync(null);

        Assert.Equal(2, chat.Tests);
        Assert.Contains("HTTP 401", viewModel.ErrorMessage);
        Assert.True(viewModel.HasError);
    }

    [Fact]
    public async Task Settings_copy_commands_use_clipboard_delegate()
    {
        var copied = new List<string>();
        var viewModel = new AiSettingsViewModel(new FakeSettings { Values = ConfiguredValues() }, new FakeChat(),
            new FakeMcp { Current = RunningMcp() }, new Diagnostics(), copied.Add);
        await viewModel.InitializeAsync();

        viewModel.CopyEndpointCommand.Execute(null);
        viewModel.CopyConfigCommand.Execute(null);

        Assert.Equal(2, copied.Count);
        Assert.Equal("http://127.0.0.1:39217/mcp", copied[0]);
        Assert.Contains("\"url\": \"http://127.0.0.1:39217/mcp\"", copied[1]);
        Assert.True(viewModel.HasStatus);
    }

    [Fact]
    public async Task Settings_copy_failure_shows_error()
    {
        var viewModel = new AiSettingsViewModel(new FakeSettings { Values = ConfiguredValues() }, new FakeChat(),
            new FakeMcp { Current = RunningMcp() }, new Diagnostics(), _ => throw new InvalidOperationException("clipboard busy"));
        await viewModel.InitializeAsync();

        viewModel.CopyEndpointCommand.Execute(null);

        Assert.True(viewModel.HasError);
        Assert.Contains("剪贴板", viewModel.ErrorMessage);
    }

    [Fact]
    public async Task Chat_embedded_settings_save_refreshes_connection_and_returns_to_conversation()
    {
        var chat = new FakeChat { Configuration = new(string.Empty, string.Empty, string.Empty, string.Empty) };
        var settingsApi = new FakeSettings();
        var settings = new AiSettingsViewModel(settingsApi, chat, new FakeMcp { Current = RunningMcp() }, new Diagnostics(), _ => { });
        var viewModel = new AiChatViewModel(chat, new Diagnostics(), settings: settings);
        await viewModel.InitializeAsync();
        Assert.False(viewModel.IsConfigured);

        await viewModel.OpenApiCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsSettingsOpen);
        Assert.False(viewModel.ShowConversation);
        Assert.True(settings.IsCompact);
        Assert.True(settings.ShowApiSection);
        Assert.False(settings.ShowMcpSection);
        settings.BaseUrl = "https://api.deepseek.com/v1";
        settings.ApiKey = "sk-new";
        settings.Model = "deepseek-chat";
        chat.Configuration = new(settings.BaseUrl, settings.ApiKey, settings.Model, settings.SystemPrompt);

        await settings.SaveCommand.ExecuteAsync(null);

        Assert.False(settings.HasError, settings.ErrorMessage);
        Assert.True(viewModel.IsConfigured);
        Assert.False(viewModel.IsSettingsOpen);
        Assert.True(viewModel.ShowConversation);
        Assert.Equal("deepseek-chat", viewModel.ConfigurationSummary);
        Assert.Equal("https://api.deepseek.com/v1", viewModel.ConnectionDetail);
        Assert.Contains("deepseek-chat", viewModel.StatusMessage);
    }

    [Fact]
    public async Task Chat_embedded_settings_can_switch_to_mcp_and_back()
    {
        var settings = new AiSettingsViewModel(new FakeSettings { Values = ConfiguredValues() }, new FakeChat(),
            new FakeMcp { Current = RunningMcp() }, new Diagnostics(), _ => { });
        var viewModel = new AiChatViewModel(new FakeChat(), new Diagnostics(), settings: settings);
        await viewModel.InitializeAsync();

        await viewModel.OpenMcpCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsSettingsOpen);
        Assert.True(settings.ShowMcpSection);
        Assert.False(settings.ShowApiSection);

        viewModel.CloseSettingsCommand.Execute(null);
        Assert.False(viewModel.IsSettingsOpen);
        Assert.True(viewModel.ShowConversation);
    }

    [Fact]
    public async Task Chat_stop_cancels_generation_and_keeps_partial_text()
    {
        var viewModel = new AiChatViewModel(new ControlledChat(), new Diagnostics());
        await viewModel.InitializeAsync();
        viewModel.Input = "写一段很长的话";

        var sending = viewModel.SendCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsBusy);
        Assert.True(viewModel.StopCommand.CanExecute(null));

        viewModel.StopCommand.Execute(null);
        await sending;

        Assert.False(viewModel.IsBusy);
        Assert.Contains("已收到", viewModel.Messages[1].Text);
        Assert.Contains("已停止生成", viewModel.StatusMessage);
        Assert.False(viewModel.SendCommand.CanExecute(null));
    }

    private sealed class ControlledChat : IAiChatApi
    {
        public Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatConfiguration>.Success(new("https://api.example.com/v1", "sk", "gpt-test", "")));
        public Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("streaming expected");
        public Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatReply>.Success(new("ok", "gpt-test")));
        public Task<OperationResult<AiChatReply>> SendStreamingAsync(IReadOnlyList<AiChatMessage> messages, Action<string> onDelta,
            Action<string>? onActivity = null, CancellationToken cancellationToken = default)
        {
            onDelta("已收到");
            var completion = new TaskCompletionSource<OperationResult<AiChatReply>>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            return completion.Task;
        }
    }

    private sealed class FakeChat : IAiChatApi
    {
        public AiChatConfiguration Configuration { get; set; } = new("https://api.example.com/v1", "sk-test", "gpt-test", "系统提示");
        public OperationError? SendError { get; set; }
        public OperationError? TestError { get; set; }
        public List<IReadOnlyList<AiChatMessage>> Sent { get; } = [];
        public int Tests { get; private set; }

        public Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatConfiguration>.Success(Configuration));

        public Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default)
        {
            Sent.Add(messages);
            return Task.FromResult(SendError is { } error
                ? OperationResult<AiChatReply>.Failure(error)
                : OperationResult<AiChatReply>.Success(new AiChatReply("好的", "gpt-test")));
        }

        public Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default)
        {
            Tests++;
            return Task.FromResult(TestError is { } error
                ? OperationResult<AiChatReply>.Failure(error)
                : OperationResult<AiChatReply>.Success(new AiChatReply("OK", "gpt-test")));
        }
    }

    private sealed class FakeMcp : IMcpServerInfo
    {
        public McpServerInfo Current { get; set; } = new(false, false, 39217, null, []);
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public List<Exception> Reports { get; } = [];
        public void Report(string correlationId, Exception exception) => Reports.Add(exception);
    }

    private sealed class FakeSettings : ISettingsApi
    {
        public Dictionary<string, object?> Values { get; set; } = [];
        public List<IReadOnlyDictionary<string, object?>> Commits { get; } = [];
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success([]));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?>(Values)));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<ISettingsEditSession>.Success(new Session(this)));

        private sealed class Session(FakeSettings owner) : ISettingsEditSession
        {
            private IReadOnlyDictionary<string, object?> _draft = new Dictionary<string, object?>();
            public IReadOnlyDictionary<string, object?> SavedValues => new Dictionary<string, object?>(owner.Values);
            public Task<OperationResult<SettingPreviewResult>> PreviewAsync(IReadOnlyDictionary<string, object?> changes, long revision, CancellationToken cancellationToken = default)
            {
                _draft = new Dictionary<string, object?>(changes);
                return Task.FromResult(OperationResult<SettingPreviewResult>.Success(new(revision,
                    new Dictionary<string, OperationError>(), new Dictionary<string, OperationError>(), changes.Keys.ToArray(), [])));
            }
            public Task<OperationResult<SettingsCommitResult>> CommitAsync(long expectedRevision, CancellationToken cancellationToken = default)
            {
                owner.Commits.Add(_draft);
                foreach (var item in _draft) owner.Values[item.Key] = item.Value;
                return Task.FromResult(OperationResult<SettingsCommitResult>.Success(new(new Dictionary<string, OperationError>())));
            }
            public Task<OperationResult> DiscardAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    [Fact]
    public async Task Chat_streams_reply_into_bubble_and_exposes_mcp_prompt()
    {
        var chat = new StreamingChat();
        var mcp = new FakeMcp { Current = RunningMcp() };
        var copied = new List<string>();
        var viewModel = new AiChatViewModel(chat, new Diagnostics(), mcp, copied.Add);
        await viewModel.InitializeAsync();
        viewModel.Input = "帮我建任务";

        await viewModel.SendCommand.ExecuteAsync(null);

        Assert.Equal(2, viewModel.Messages.Count);
        Assert.Equal("你好世界", viewModel.Messages[1].Text);
        Assert.Equal("已创建任务：写周报", viewModel.Messages[1].Activity);
        Assert.True(viewModel.HasMcpEndpoint);
        viewModel.CopyMcpCommand.Execute(null);
        Assert.Single(copied);
    }

    private sealed class StreamingChat : IAiChatApi
    {
        public Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatConfiguration>.Success(new("https://api.example.com/v1", "sk", "gpt-stream", "")));
        public Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("streaming expected");
        public Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AiChatReply>.Success(new("ok", "gpt-stream")));
        public Task<OperationResult<AiChatReply>> SendStreamingAsync(IReadOnlyList<AiChatMessage> messages, Action<string> onDelta, Action<string>? onActivity = null, CancellationToken cancellationToken = default)
        {
            onDelta("你好");
            onDelta("世界");
            onActivity?.Invoke("已创建任务：写周报");
            return Task.FromResult(OperationResult<AiChatReply>.Success(new("你好世界", "gpt-stream")));
        }
    }
}
