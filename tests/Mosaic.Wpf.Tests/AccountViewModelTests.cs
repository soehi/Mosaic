using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Auth.Contracts;
using Mosaic.Auth.Wpf;
using Mosaic.Auth.Wpf.Internal;
using Mosaic.Auth.Wpf.Views;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Sync.Contracts;

namespace Mosaic.Wpf.Tests;

// The account page is the only place that knows about authentication. These tests pin the
// behaviour the shell relies on: offline by default, no network without a server, the four
// browser-first entries (no desktop registration/password/reset forms), the browser code
// format, and confirmation before a destructive restore.
[Collection(UiLocalizationCollection.Name)]
public sealed class AccountViewModelTests
{
    private static readonly Uri Server = new("https://sync.example.com/");
    private static readonly AuthAccountDto Account = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "user@example.com", "用户");
    private static readonly AuthAccountDto OtherAccount = new(Guid.Parse("33333333-3333-3333-3333-333333333333"), "other@example.com", "另一个用户");

    private sealed class FakeAuth : IAuthApi
    {
        public AuthState State { get; set; } = AuthState.SignedOut();
        public Guid DeviceId { get; } = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private EventHandler? _stateChanged;
        public event EventHandler? StateChanged { add => _stateChanged += value; remove => _stateChanged -= value; }
        public void RaiseStateChanged() => _stateChanged?.Invoke(this, EventArgs.Empty);
        public int LoginCalls, RegisterCalls, SendCodeCalls, StartDeviceCalls, CancelDeviceCalls, LogoutCalls;
        public int ListSessionsCalls, DeleteAccountCalls, RevokeSessionCalls;
        public string? LastRevokedSession;
        public string? LastEmail, LastCode, LastPassword, LastServerInput;
        public string? LastDeletePassword, LastDeleteCode;
        public OperationResult LoginResult = OperationResult.Success();
        public OperationResult RegisterResult = OperationResult.Success();
        public OperationResult SendCodeResult = OperationResult.Success();
        public OperationResult DeleteResult = OperationResult.Success();
        public List<AuthSessionInfoDto> SessionsResult { get; set; } = [];
        public Task<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>? PendingSessions { get; set; }
        // 按调用顺序交付待定结果：手动刷新和随后的自动刷新可以各自挂起，互不串结果。
        public Queue<Task<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>> PendingSessionRequests { get; } = [];
        public DeviceAuthorizationDto DeviceAuthorization { get; set; } = new(
            "device-code", "BAADC832", new Uri("https://sync.example.com/device"), new Uri("https://sync.example.com/device?code=BAADC832"), 600, 5);
        public Task<OperationResult<AuthPolicyDto>> GetPolicyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<AuthPolicyDto>.Success(new(true, true, "Mosaic")));
        public Task<OperationResult> SetServerAsync(string serverUrl, CancellationToken cancellationToken = default)
        { LastServerInput = serverUrl; State = AuthState.SignedOut(new Uri(serverUrl)); return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> RequestEmailCodeAsync(string email, AuthEmailCodePurpose purpose, CancellationToken cancellationToken = default)
        { SendCodeCalls++; LastEmail = email; return Task.FromResult(SendCodeResult); }
        public Task<OperationResult> RegisterAsync(string email, string code, string password, CancellationToken cancellationToken = default)
        { RegisterCalls++; LastEmail = email; LastCode = code; LastPassword = password; return Task.FromResult(RegisterResult); }
        public Task<OperationResult> LoginAsync(string email, string password, CancellationToken cancellationToken = default)
        { LoginCalls++; LastEmail = email; LastPassword = password; return Task.FromResult(LoginResult); }
        public Task<OperationResult> LoginWithCodeAsync(string email, string code, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetPasswordAsync(string email, string code, string newPassword, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<DeviceAuthorizationDto>> StartDeviceAuthorizationAsync(CancellationToken cancellationToken = default)
        { StartDeviceCalls++; return Task.FromResult(OperationResult<DeviceAuthorizationDto>.Success(DeviceAuthorization)); }
        public DeviceAuthorizationStatus PollStatus { get; set; } = DeviceAuthorizationStatus.Pending;
        public Task<OperationResult<DevicePollDto>> PollDeviceAuthorizationAsync(CancellationToken cancellationToken = default)
        {
            // 真实 AuthCore 在轮询到 approved 时写入登录态并通知订阅者；替身必须做同样的事，
            // 否则账户页只能看到“轮询结束”而永远等不到 IsSignedIn。
            if (PollStatus == DeviceAuthorizationStatus.Approved)
            {
                State = new AuthState(AuthStatus.SignedIn, Account, State.Server);
                RaiseStateChanged();
            }
            return Task.FromResult(OperationResult<DevicePollDto>.Success(new(
                PollStatus,
                PollStatus == DeviceAuthorizationStatus.Approved ? new AuthSessionDto("access", "refresh", 3600, Account) : null)));
        }
        public Task<OperationResult> CancelDeviceAuthorizationAsync() { CancelDeviceCalls++; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> LogoutAsync(CancellationToken cancellationToken = default)
        { LogoutCalls++; State = AuthState.SignedOut(State.Server); return Task.FromResult(OperationResult.Success()); }
        public Func<OperationResult<string>> AccessToken { get; set; } = () => OperationResult<string>.Success("access");
        public Task<OperationResult<string>> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessToken());
        public Task<OperationResult<IReadOnlyList<AuthSessionInfoDto>>> ListSessionsAsync(CancellationToken cancellationToken = default)
        {
            ListSessionsCalls++;
            if (PendingSessionRequests.Count > 0) return PendingSessionRequests.Dequeue();
            return PendingSessions ?? Task.FromResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success(SessionsResult));
        }
        public Task<OperationResult> RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            RevokeSessionCalls++;
            LastRevokedSession = sessionId;
            if (PendingRevokes.Count > 0) return PendingRevokes.Dequeue();
            if (RevokeException is { } exception) return Task.FromException<OperationResult>(exception);
            SessionsResult = SessionsResult.Where(session => session.Id != sessionId).ToList();
            return Task.FromResult(OperationResult.Success());
        }
        public Queue<Task<OperationResult>> PendingRevokes { get; } = [];
        public Exception? RevokeException { get; set; }
        public Task<OperationResult> RevokeAllSessionsAsync(bool keepCurrent, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public Task<OperationResult> DeleteAccountAsync(string? password, string? code, CancellationToken cancellationToken = default)
        { DeleteAccountCalls++; LastDeletePassword = password; LastDeleteCode = code; return Task.FromResult(DeleteResult); }
        public Task<OperationResult<ClientUpdateDto?>> CheckForUpdateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(OperationResult<ClientUpdateDto?>.Success(null));
    }

    private sealed class FakeSync : ISyncApi
    {
        public SyncState State { get; set; } = new(false, null, null);
        public event EventHandler? StateChanged { add { } remove { } }
        public int UploadCalls, DownloadCalls, RefreshCalls;
        public bool? LastIncludeSettings;
        public Task<OperationResult<BackupSnapshotDto?>>? PendingSnapshot { get; set; }
        public Task<OperationResult<BackupSnapshotDto?>> RefreshLatestAsync(CancellationToken cancellationToken = default)
        { RefreshCalls++; return PendingSnapshot ?? Task.FromResult(OperationResult<BackupSnapshotDto?>.Success(State.LatestSnapshot)); }
        public Task<OperationResult<BackupUploadResult>> UploadAsync(bool includeSettings, CancellationToken cancellationToken = default)
        { UploadCalls++; LastIncludeSettings = includeSettings; return Task.FromResult(OperationResult<BackupUploadResult>.Success(new(2, 1, 0))); }
        public Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync(CancellationToken cancellationToken = default)
        { DownloadCalls++; State = State with { LastRestore = new(3, 2, 0) }; return Task.FromResult(OperationResult<RestoreSummary>.Success(new(3, 2, 0))); }
        public Task<OperationResult<SyncRunSummary>> SynchronizeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<SyncRunSummary>.Success(new(0, 0, 0, false)));
        public Task<OperationResult<SyncStatus>> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<SyncStatus>.Success(new(State.IsBusy, State.PendingOperations, State.ConflictCount, 0, null, null, null, null)));
        public Task<OperationResult<SyncRunSummary>> UploadTasksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<SyncRunSummary>.Success(new(0, 0, 0, false)));
    }

    private sealed class FakeSettings : ISettingsApi
    {
        public Dictionary<string, object?> Values { get; } = [];
        public List<IReadOnlyDictionary<string, object?>> Commits { get; } = [];
        public IReadOnlyList<SettingDefinition> Definitions { get; set; } = [];
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success(Definitions));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?>(Values)));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
            IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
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
            { _draft = new Dictionary<string, object?>(changes); return Task.FromResult(OperationResult<SettingPreviewResult>.Success(new(revision, new Dictionary<string, OperationError>(), new Dictionary<string, OperationError>(), changes.Keys.ToArray(), []))); }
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

    private sealed class Dialogs : IUserDialogService
    {
        public bool ConfirmResult { get; set; } = true;
        public int Confirms;
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(ConfirmResult);
        public Task<bool> ConfirmAsync(string title, string message) { Confirms++; return Task.FromResult(ConfirmResult); }
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Dispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public List<Exception> Reports { get; } = [];
        public void Report(string correlationId, Exception exception) => Reports.Add(exception);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public FakeAuth Auth { get; } = new();
        public FakeSync Sync { get; } = new();
        public FakeSettings Settings { get; } = new();
        public Dialogs Dialogs { get; } = new();
        public Diagnostics Diagnostics { get; } = new();
        public List<Uri> Opened { get; } = [];
        public List<string> Copied { get; } = [];
        public AccountViewModel ViewModel { get; private set; } = null!;

        public Task<Fixture> StartAsync(bool signedIn = false)
        {
            Auth.State = signedIn ? new AuthState(AuthStatus.SignedIn, Account, Server) : AuthState.SignedOut(Server);
            Sync.State = new(signedIn, null, null);
            ViewModel = new AccountViewModel(Auth, new TestPairing(), Sync, Settings, Dialogs, new Dispatcher(), Diagnostics,
                Opened.Add, Copied.Add);
            return Task.FromResult(this);
        }

        public ValueTask DisposeAsync() => ViewModel.DisposeAsync();
    }

    private static Task Run(Func<Task> test) => Sta.Run(test);

    private static Task Initialize(object model) => (Task)model.GetType().GetMethod("InitializeAsync")!.Invoke(model, null)!;

    private static T Get<T>(object model, string property) => (T)model.GetType().GetProperty(property)!.GetValue(model)!;

    // 分区命令是 AsyncRelayCommand<T>，T 为内部枚举；经非泛型接口传参数会丢失，按参数类型找具体重载。
    private static Task ExecuteAsync(object command, object parameter) =>
        (Task)command.GetType().GetMethods()
            .First(method => method.Name == "ExecuteAsync"
                && method.GetParameters() is [{ ParameterType: var type }]
                && type == parameter.GetType()
                && typeof(Task).IsAssignableFrom(method.ReturnType))
            .Invoke(command, [parameter])!;

    private static Task RunFixture(Func<Fixture, Task> test) => Sta.Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync();
        await test(fixture);
    });

    [Fact]
    public Task A_fresh_install_stays_offline_and_sends_no_requests() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        Assert.True(fixture.ViewModel.IsSignedOut);
        Assert.True(fixture.ViewModel.ShowLoginCard);
        Assert.False(fixture.ViewModel.CanSync);
        Assert.Equal(0, fixture.Sync.RefreshCalls);
        Assert.Equal(0, fixture.Auth.LoginCalls);
    });

    [Fact]
    public Task Choosing_offline_hides_the_login_card_until_the_user_connects_again() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        fixture.ViewModel.UseOfflineCommand.Execute(null);
        Assert.True(fixture.ViewModel.ShowOfflineNote);
        Assert.False(fixture.ViewModel.ShowLoginCard);

        fixture.ViewModel.ConnectCommand.Execute(null);
        Assert.False(fixture.ViewModel.ShowOfflineNote);
        Assert.True(fixture.ViewModel.ShowLoginCard);
    });

    [Fact]
    public Task The_account_choice_exposes_exactly_four_entries_and_no_desktop_forms() => Run(async () =>
    {
        // The desktop keeps no registration, email+password or reset form of its own: those
        // live in the browser. This pins the ViewModel surface so one cannot creep back in.
        var forbidden = new[] { "LoginCommand", "RegisterCommand", "SendCodeCommand", "ForgotCommand", "ResetCommand",
            "ShowRegisterCommand", "BackToLoginCommand", "Email", "Password", "ConfirmPassword", "NewPassword",
            "ConfirmNewPassword", "Code", "IsRegisterMode", "IsForgotMode", "IsResetMode", "IsFormMode" };
        foreach (var name in forbidden)
            Assert.Null(typeof(AccountViewModel).GetProperty(name));

        Assert.Equal(new[] { "Login", "Device" }, Enum.GetNames<AccountMode>());
        await Task.CompletedTask;
    });

    [Fact]
    public Task Forgot_password_opens_the_configured_servers_device_page_in_reset_mode() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        fixture.ViewModel.ShowForgotCommand.Execute(null);

        var opened = Assert.Single(fixture.Opened);
        Assert.Equal("https://sync.example.com/device?mode=reset", opened.ToString());
        Assert.True(fixture.ViewModel.IsLoginMode); // no desktop reset form: the page stays on the four entries
        Assert.False(fixture.ViewModel.IsError);
    });

    [Fact]
    public Task Forgot_password_falls_back_to_the_shipped_instance_without_a_server() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync();
        fixture.Auth.State = AuthState.SignedOut();
        var viewModel = new AccountViewModel(fixture.Auth, new TestPairing(), fixture.Sync, fixture.Settings, fixture.Dialogs,
            new Dispatcher(), fixture.Diagnostics, fixture.Opened.Add, fixture.Copied.Add);
        await using var scope = viewModel;
        await viewModel.InitializeAsync();

        viewModel.ShowForgotCommand.Execute(null);

        var opened = Assert.Single(fixture.Opened);
        Assert.Equal("https://mosaic.bansonic.top/device?mode=reset", opened.ToString());
    });

    [Fact]
    public Task Saving_a_self_hosted_server_returns_to_the_four_entries() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();
        fixture.ViewModel.ToggleServerPanelCommand.Execute(null);
        Assert.True(fixture.ViewModel.ShowServerPanel);
        fixture.ViewModel.ServerInput = "https://self.example.com";

        await fixture.ViewModel.SaveServerCommand.ExecuteAsync(null);

        Assert.False(fixture.ViewModel.ShowServerPanel);
        Assert.True(fixture.ViewModel.IsLoginMode);
        Assert.True(fixture.ViewModel.ShowLoginCard); // saving an address is not an account choice
        Assert.False(fixture.ViewModel.IsError);
    });


    [Fact]
    public Task Signing_out_asks_for_confirmation_before_clearing_credentials() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        signedIn.Dialogs.ConfirmResult = false;
        await signedIn.ViewModel.InitializeAsync();

        await signedIn.ViewModel.LogoutCommand.ExecuteAsync(null);
        Assert.Equal(0, signedIn.Auth.LogoutCalls);

        signedIn.Dialogs.ConfirmResult = true;
        await signedIn.ViewModel.LogoutCommand.ExecuteAsync(null);
        Assert.Equal(1, signedIn.Auth.LogoutCalls);
    });

    [Fact]
    public Task Device_sign_in_shows_the_hyphenated_code_and_opens_the_browser() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        await fixture.ViewModel.StartDeviceCommand.ExecuteAsync(null);

        Assert.True(fixture.ViewModel.IsDeviceMode);
        Assert.Equal("BAAD-C832", fixture.ViewModel.DeviceCode);
        Assert.Equal("https://sync.example.com/device?code=BAADC832", fixture.ViewModel.DeviceUri);
        Assert.Equal("https://sync.example.com/device?code=BAADC832", Assert.Single(fixture.Opened).ToString());
        Assert.Null(fixture.Auth.LastServerInput);
        Assert.True(fixture.ViewModel.IsDeviceRunning);
        Assert.True(fixture.ViewModel.OpenDeviceUriCommand.CanExecute(null));
    });

    [Fact]
    public Task Cancelling_device_sign_in_clears_the_code_and_tells_the_service() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();
        await fixture.ViewModel.StartDeviceCommand.ExecuteAsync(null);

        await fixture.ViewModel.CancelDeviceCommand.ExecuteAsync(null);

        Assert.Equal(1, fixture.Auth.CancelDeviceCalls);
        Assert.Equal("", fixture.ViewModel.DeviceCode);
        Assert.False(fixture.ViewModel.IsDeviceMode);
    });

    [Fact]
    public Task Server_box_suggests_the_shipped_instance_when_none_is_configured() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync();
        fixture.Auth.State = AuthState.SignedOut();
        var viewModel = new AccountViewModel(fixture.Auth, new TestPairing(), fixture.Sync, fixture.Settings, fixture.Dialogs,
            new Dispatcher(), fixture.Diagnostics, fixture.Opened.Add, fixture.Copied.Add);
        await using var scope = viewModel;

        Assert.False(viewModel.IsServerConfigured);
        Assert.Equal("", viewModel.ServerText);
        Assert.Equal(AuthValidation.DefaultServerUrl, viewModel.ServerInput);
        Assert.Equal("https://mosaic.bansonic.top", AuthValidation.DefaultServerUrl);

        await viewModel.SaveServerCommand.ExecuteAsync(null);

        Assert.Equal("https://mosaic.bansonic.top", fixture.Auth.LastServerInput);
    });

    [Fact]
    public Task Server_box_keeps_a_configured_server_instead_of_the_default() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        Assert.True(fixture.ViewModel.IsServerConfigured);
        Assert.Equal("https://sync.example.com", fixture.ViewModel.ServerInput);
        Assert.NotEqual(AuthValidation.DefaultServerUrl, fixture.ViewModel.ServerInput);
    });

    [Fact]
    public Task Saving_a_server_address_normalizes_the_entered_value() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();
        fixture.ViewModel.ServerInput = "https://sync.example.com";

        await fixture.ViewModel.SaveServerCommand.ExecuteAsync(null);

        Assert.Equal("https://sync.example.com", fixture.Auth.LastServerInput);
        Assert.False(fixture.ViewModel.ShowServerPanel);
    });

    [Fact]
    public Task Downloading_a_backup_never_touches_local_tasks_without_confirmation() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();
        signedIn.Dialogs.ConfirmResult = false;

        await signedIn.ViewModel.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(1, signedIn.Dialogs.Confirms);
        Assert.Equal(0, signedIn.Sync.DownloadCalls);

        signedIn.Dialogs.ConfirmResult = true;
        await signedIn.ViewModel.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(1, signedIn.Sync.DownloadCalls);
        Assert.True(signedIn.ViewModel.HasRestore);
    });

    [Fact]
    public Task Uploading_passes_the_include_settings_toggle() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();
        signedIn.ViewModel.IncludeOnUpload = false;

        await signedIn.ViewModel.UploadCommand.ExecuteAsync(null);

        Assert.Equal(1, signedIn.Sync.UploadCalls);
        Assert.False(signedIn.Sync.LastIncludeSettings);
        Assert.False(signedIn.ViewModel.IsError);
    });

    [Fact]
    public Task Upload_and_download_are_disabled_while_signed_out() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        Assert.False(fixture.ViewModel.CanSync);
        Assert.False(fixture.ViewModel.UploadCommand.CanExecute(null));
        Assert.False(fixture.ViewModel.DownloadCommand.CanExecute(null));
    });

    [Fact]
    public Task Toggling_sync_options_persists_them_through_the_settings_session() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        fixture.ViewModel.SyncEnabled = false;
        fixture.ViewModel.IncludeSettings = false;

        for (var attempt = 0; attempt < 50 && fixture.Settings.Commits.Count < 2; attempt++) await Task.Delay(20);
        Assert.Contains(fixture.Settings.Commits, commit => commit.TryGetValue("sync.enabled", out var value) && value is false);
        Assert.Contains(fixture.Settings.Commits, commit => commit.TryGetValue("sync.includeSettings", out var value) && value is false);
    });

    [Fact]
    public Task Local_account_is_ready_while_automatic_refresh_is_pending() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var model = fixture.ViewModel;
        var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
        fixture.Sync.PendingSnapshot = snapshot.Task;
        var now = DateTimeOffset.UtcNow;
        fixture.Auth.SessionsResult = [new("desktop", null, null, now, now, now.AddDays(1), true)];

        Assert.True(model.InitializeAsync().IsCompletedSuccessfully);
        Assert.Equal(Account.Email, model.AccountEmail);
        Assert.Equal(Account.DisplayName, model.AccountName);
        Assert.False(model.IsBusy);
        Assert.True(model.LogoutCommand.CanExecute(null));
        fixture.Auth.RaiseStateChanged();
        Assert.Equal(1, fixture.Sync.RefreshCalls);

        snapshot.SetResult(OperationResult<BackupSnapshotDto?>.Failure(new(AuthErrorCodes.NetworkUnavailable, "offline")));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Single(model.Sessions);
        Assert.False(model.HasMessage);
        await model.RefreshLatestCommand.ExecuteAsync(null);
        Assert.True(model.IsError);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Late_session_list_is_ignored_after_sign_out_or_close(bool close) => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        fixture.Settings.Values["sync.enabled"] = false;
        var sessions = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessions = sessions.Task;
        var model = fixture.ViewModel;
        Assert.True(model.InitializeAsync().IsCompletedSuccessfully);
        Assert.Equal(0, fixture.Sync.RefreshCalls);
        Assert.Equal(1, fixture.Auth.ListSessionsCalls);
        if (close) await model.DisposeAsync();
        else
        {
            fixture.Auth.State = AuthState.SignedOut(Server);
            fixture.Auth.RaiseStateChanged();
        }
        var now = DateTimeOffset.UtcNow;
        sessions.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success([new("old", null, null, now, now, now, true)]));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Empty(model.Sessions);
        Assert.Empty(fixture.Diagnostics.Reports);
    });

    [Fact]
    public Task Settings_sidebar_stays_usable_while_the_account_page_syncs() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
        var sessions = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Sync.PendingSnapshot = snapshot.Task;
        fixture.Auth.PendingSessions = sessions.Task;
        fixture.Settings.Definitions = new ShellSettingSource().Definitions.ToArray();
        foreach (var definition in fixture.Settings.Definitions)
            fixture.Settings.Values[definition.Id] = definition.DefaultValue;
        UiTestApplication.EnsureTheme();

        var registry = new SettingsPageRegistry();
        await using var auth = new AuthUiModule(new(fixture.Auth, new TestPairing(), fixture.Sync, fixture.Settings,
            new Dispatcher(), fixture.Dialogs, fixture.Diagnostics, registry));
        await auth.ActivateAsync();
        var model = Activator.CreateInstance(
            typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!,
            fixture.Settings, fixture.Dialogs, registry)!;
        await Initialize(model);
        var command = Get<IAsyncRelayCommand>(model, "SelectSectionCommand");
        var sectionType = Get<object>(model, "SelectedSection").GetType();
        var account = Enum.Parse(sectionType, "AccountsAndBackup");
        var appearance = Enum.Parse(sectionType, "Appearance");

        var sections = Get<System.Collections.IEnumerable>(model, "Sections").Cast<object>().Select(section => section.ToString()).ToArray();
        Assert.Contains("AccountsAndBackup", sections);

        // 账户页只等本地设置；服务器刷新仍挂在后台，所以命令必须马上返回。
        await ExecuteAsync(command, account).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("AccountsAndBackup", Get<object>(model, "SelectedSection").ToString());
        var page = Assert.IsType<ViewPage>(Get<ViewPage?>(model, "SelectedPageView"));
        Assert.Equal(Account.Email, Get<string>(page.View.DataContext, "AccountEmail"));
        Assert.Equal(Account.DisplayName, Get<string>(page.View.DataContext, "AccountName"));
        Assert.False(Get<bool>(page.View.DataContext, "IsBusy"));
        Assert.Equal(1, fixture.Sync.RefreshCalls);
        Assert.Equal(0, fixture.Auth.ListSessionsCalls);

        // 侧栏不能被这次后台往返锁住：可以切走、再切回。
        Assert.True(command.CanExecute(appearance));
        await ExecuteAsync(command, appearance);
        Assert.False(Get<bool>(model, "HasSelectedPage"));
        await ExecuteAsync(command, account).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Get<bool>(model, "HasSelectedPage"));
        Assert.False(snapshot.Task.IsCompleted);
        Assert.False(sessions.Task.IsCompleted);

        // 后台往返完成后，摘要与会话静默填充，不影响已经可用的界面。
        var now = DateTimeOffset.UtcNow;
        snapshot.SetResult(OperationResult<BackupSnapshotDto?>.Success(null));
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(1, fixture.Auth.ListSessionsCalls);
        sessions.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success(
            [new("desktop", null, null, now, now, now.AddDays(1), true)]));
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Single(Get<System.Collections.IEnumerable>(page.View.DataContext, "Sessions").Cast<object>());
        Assert.False(Get<bool>(page.View.DataContext, "HasMessage"));

        await ((IPageController)model).DisposeAsync();
        Assert.Empty(fixture.Diagnostics.Reports);
    });

    [Fact]
    public Task Sessions_are_loaded_when_the_page_opens_signed_in() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        signedIn.Auth.SessionsResult =
        [
            new("s-1", "Mosaic 桌面客户端", "windows", DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(10), true),
            new("s-2", "Mosaic 手机", "android", DateTimeOffset.UtcNow.AddDays(-5), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(5), false)
        ];

        await signedIn.ViewModel.InitializeAsync();

        Assert.Equal(1, signedIn.Auth.ListSessionsCalls);
        Assert.Equal(2, signedIn.ViewModel.Sessions.Count);
        Assert.True(signedIn.ViewModel.HasSessions);
    });

    [Fact]
    public Task Manual_session_refresh_discards_a_list_that_returns_after_sign_out() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        fixture.Settings.Values["sync.enabled"] = false;
        await fixture.ViewModel.InitializeAsync();
        Assert.Empty(fixture.ViewModel.Sessions);

        var pending = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessions = pending.Task;
        var refresh = fixture.ViewModel.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.True(fixture.ViewModel.SessionsBusy);

        // 请求尚未返回时外部签出：旧账号的会话列表不允许回填到已登出的页面。
        fixture.Auth.State = AuthState.SignedOut(Server);
        fixture.Auth.RaiseStateChanged();
        var now = DateTimeOffset.UtcNow;
        pending.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success(
            [new("stale", "旧会话", "windows", now, now, now.AddDays(1), true)]));
        await refresh;

        Assert.Empty(fixture.ViewModel.Sessions);
        Assert.False(fixture.ViewModel.HasMessage);
        Assert.False(fixture.ViewModel.SessionsBusy);
    });

    [Fact]
    public Task Manual_session_refresh_never_overwrites_the_new_account_after_a_switch() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        fixture.Settings.Values["sync.enabled"] = false;
        var now = DateTimeOffset.UtcNow;
        fixture.Auth.SessionsResult = [new("a-1", "A 的桌面", "windows", now, now, now.AddDays(1), true)];
        await fixture.ViewModel.InitializeAsync();
        Assert.Equal("a-1", Assert.Single(fixture.ViewModel.Sessions).Id);

        // A 的手动刷新挂起；随后切换到 B，B 的自动刷新同步返回自己的列表。
        var stale = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessionRequests.Enqueue(stale.Task);
        var refresh = fixture.ViewModel.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.True(fixture.ViewModel.SessionsBusy);

        fixture.Auth.SessionsResult = [new("b-1", "B 的手机", "android", now, now, now.AddDays(2), false)];
        fixture.Auth.State = new AuthState(AuthStatus.SignedIn, OtherAccount, Server);
        fixture.Auth.RaiseStateChanged();
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        Assert.Equal(OtherAccount.Email, fixture.ViewModel.AccountEmail);
        Assert.Equal("b-1", Assert.Single(fixture.ViewModel.Sessions).Id);

        stale.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success(
            [new("a-1", "A 的桌面", "windows", now, now, now.AddDays(1), true)]));
        await refresh;

        // A 的旧响应被丢弃，B 的列表保持原样，页面不出现旧账号的错误提示。
        Assert.Equal("b-1", Assert.Single(fixture.ViewModel.Sessions).Id);
        Assert.False(fixture.ViewModel.HasMessage);
        Assert.False(fixture.ViewModel.SessionsBusy);
    });

    [Fact]
    public Task Manual_session_refresh_failure_still_shows_the_error() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        fixture.Settings.Values["sync.enabled"] = false;
        await fixture.ViewModel.InitializeAsync();

        var pending = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessions = pending.Task;
        var refresh = fixture.ViewModel.RefreshSessionsCommand.ExecuteAsync(null);
        pending.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Failure(
            new(AuthErrorCodes.NetworkUnavailable, "offline")));
        await refresh;

        Assert.True(fixture.ViewModel.IsError);
        Assert.True(fixture.ViewModel.HasMessage);
        Assert.False(fixture.ViewModel.SessionsBusy);
    });

    [Theory]
    [InlineData(false, 600, MosaicThemeVariant.Light)]
    [InlineData(true, 320, MosaicThemeVariant.Dark)]
    public Task Account_cards_show_session_states_and_fit_the_available_width(bool english, int width, MosaicThemeVariant theme) => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var model = fixture.ViewModel;
        await model.InitializeAsync();
        UiTestApplication.EnsureTheme();
        var view = new AccountView { DataContext = model };
        view.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative)
        });
        view.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{theme}.xaml", UriKind.Relative)
        });
        var strings = AuthLocalizationDictionaries.Dictionary(english);
        view.Resources.MergedDictionaries.Add(strings);
        const int height = 600;
        void Arrange()
        {
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
        }
        static IEnumerable<FrameworkElement> Descendants(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement element) yield return element;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
        T Find<T>(string id) where T : FrameworkElement =>
            Assert.Single(Descendants(view).OfType<T>(), element => AutomationProperties.GetAutomationId(element) == id);

        Arrange();
        const int captureHeight = 600;
        PreviewCaptureTests.Render(view, width, captureHeight, System.IO.Path.Combine(PreviewCaptureTests.EvidenceDirectory(),
            $"account-{theme.ToString().ToLowerInvariant()}.png"));
        var sessions = Find<StackPanel>("AccountSessionsSection");
        var deletion = Find<StackPanel>("AccountDeleteSection");
        var empty = Assert.Single(sessions.Children.OfType<TextBlock>(), text => text.Text == (string)strings["Auth.Sessions.Empty"]);
        var loading = Assert.Single(sessions.Children.OfType<TextBlock>(), text => text.Text == (string)strings["Auth.Sessions.Loading"]);
        var rows = Assert.Single(sessions.Children.OfType<ItemsControl>());
        var refresh = Find<Button>("RefreshSessionsButton");
        var revoke = Find<Button>("RevokeOtherSessionsButton");
        var delete = Find<Button>("DeleteAccountButton");
        var uploadBackup = Find<Button>("UploadBackupButton");
        var downloadBackup = Find<Button>("DownloadBackupButton");
        var refreshBackup = Find<Button>("RefreshBackupButton");
        Assert.Equal(uploadBackup.ActualHeight, downloadBackup.ActualHeight);
        Assert.Equal(uploadBackup.ActualHeight, refreshBackup.ActualHeight);
        Assert.Same(view.FindResource(MosaicTheme.QuietButtonKey), refreshBackup.Style);
        var refreshOrigin = refresh.TranslatePoint(new Point(), sessions);
        var revokeOrigin = revoke.TranslatePoint(new Point(), sessions);
        Assert.Equal(Visibility.Visible, empty.Visibility);
        Assert.Equal(Visibility.Collapsed, loading.Visibility);
        Assert.Equal(Visibility.Collapsed, rows.Visibility);
        Assert.Equal(refresh.ActualHeight, revoke.ActualHeight);
        Assert.Equal(refresh.ActualHeight, delete.ActualHeight);
        if (english)
        {
            Assert.Equal(refreshOrigin.X, revokeOrigin.X);
            Assert.True(revokeOrigin.Y >= refreshOrigin.Y + refresh.ActualHeight);
        }
        else
        {
            Assert.Equal(refreshOrigin.Y, revokeOrigin.Y);
            Assert.True(revokeOrigin.X > refreshOrigin.X + refresh.ActualWidth);
        }
        Assert.InRange(revokeOrigin.X + revoke.ActualWidth, 1, sessions.ActualWidth);
        Assert.Equal(0, delete.TranslatePoint(new Point(), deletion).X);

        var output = Path.Combine(PreviewCaptureTests.FindRepositoryRoot(), "artifacts", "ui-preview");
        Directory.CreateDirectory(output);
        Assert.IsType<ScrollViewer>(view.Content).ScrollToBottom();
        view.UpdateLayout();
        PreviewCaptureTests.Render(view, width, height, Path.Combine(output, $"account-sessions-{theme.ToString().ToLowerInvariant()}.png"));

        var initial = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessions = initial.Task;
        var load = model.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.Equal(Visibility.Collapsed, empty.Visibility);
        Assert.Equal(Visibility.Visible, loading.Visibility);
        var now = DateTimeOffset.UtcNow;
        initial.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success([
            new("s-1", "Mosaic Desktop", "windows", now, now, now.AddDays(10), true)
        ]));
        await load;
        Assert.Equal(Visibility.Visible, rows.Visibility);
        Assert.Single(rows.Items);

        var pendingRefresh = new TaskCompletionSource<OperationResult<IReadOnlyList<AuthSessionInfoDto>>>();
        fixture.Auth.PendingSessions = pendingRefresh.Task;
        var reload = model.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.Equal(Visibility.Visible, rows.Visibility);
        Assert.Equal(Visibility.Collapsed, loading.Visibility);
        pendingRefresh.SetResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success([]));
        await reload;
        Assert.Equal(Visibility.Visible, empty.Visibility);

        delete.Command.Execute(null);
        Arrange();
        var confirm = Find<Button>("ConfirmDeleteAccountButton");
        Assert.True(model.DeleteDialogVisible);
        Assert.Equal(Visibility.Visible, confirm.Visibility);
        Assert.True(confirm.ActualHeight >= 36);
        Assert.Same(view.FindResource(MosaicTheme.DangerButtonKey), confirm.Style);
        Assert.Equal(0, fixture.Auth.DeleteAccountCalls);
    });

    [Theory]
    [InlineData("AUTH_REAUTH_REQUIRED", "重新登录")]
    [InlineData(ErrorCodes.NotFound, "还未上线")]
    [InlineData("mobile.unavailable", "发布清单尚未就绪")]
    [InlineData("mobile.https_required", "反向代理")]
    [InlineData("AUTH_NETWORK_UNAVAILABLE", "无法连接配对服务")]
    public Task Mobile_pairing_window_explains_the_service_error(string code, string expected) => Run(async () =>
    {
        var auth = new FakeAuth { State = new(AuthStatus.SignedIn, Account, Server) };
        var pairing = new TestPairing { StartResult = OperationResult<MobilePairingStart>.Failure(new(code, "pairing failed")) };
        var window = new MobilePairingWindow(auth, pairing);
        try
        {
            window.Show();
            await window.StartAsync();
            var controls = (StackPanel)window.Content;
            await WaitForPairingWindowAsync(() => ((TextBlock)controls.Children[0]).Text.Contains(expected, StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, ((Image)controls.Children[1]).Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Mobile_pairing_window_stays_open_when_refresh_signs_out() => Run(async () =>
    {
        var auth = new FakeAuth { State = new(AuthStatus.SignedIn, Account, Server) };
        var pairing = new TestPairing { StartResult = OperationResult<MobilePairingStart>.Failure(new(AuthErrorCodes.TokenExpired, "expired")) };
        var window = new MobilePairingWindow(auth, pairing);
        try
        {
            window.Show();
            await window.StartAsync();
            await WaitForPairingWindowAsync(() => ((TextBlock)((StackPanel)window.Content).Children[0]).Text.Contains("重新登录", StringComparison.Ordinal));
            Assert.True(window.IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Mobile_pairing_window_explains_download_then_rescan() => Run(async () =>
    {
        var auth = new FakeAuth { State = new(AuthStatus.SignedIn, Account, Server) };
        var pairing = new TestPairing();
        var window = new MobilePairingWindow(auth, pairing);
        try
        {
            window.Show();
            await window.StartAsync();
            var controls = (StackPanel)window.Content;
            var hint = (TextBlock)controls.Children[3];
            Assert.Contains("未安装", hint.Text, StringComparison.Ordinal);
            Assert.Contains("再次扫码", hint.Text, StringComparison.Ordinal);
            Assert.Contains("打开组件", hint.Text, StringComparison.Ordinal);
            var qr = (Image)controls.Children[1];
            await WaitForPairingWindowAsync(() => qr.Visibility == Visibility.Visible);
            Assert.NotNull(qr.Source);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Mobile_pairing_window_renders_the_qr_and_approves_the_phone() => Run(async () =>
    {
        var auth = new FakeAuth { State = new(AuthStatus.SignedIn, Account, Server) };
        var pairing = new TestPairing();
        pairing.OnApprove = () => pairing.StatusResult = OperationResult<MobilePairingStatusDto>.Success(new(MobilePairingState.Consumed, "Android Test", null));
        var window = new MobilePairingWindow(auth, pairing);
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative),
        });
        try
        {
            window.Show();
            await window.StartAsync();
            var controls = (StackPanel)window.Content;
            var qr = (Image)controls.Children[1];
            await WaitForPairingWindowAsync(() => qr.Visibility == Visibility.Visible);
            Assert.NotNull(qr.Source);
            var confirmation = (StackPanel)controls.Children[2];
            await WaitForPairingWindowAsync(() => confirmation.Visibility == Visibility.Visible);
            var approve = (Button)confirmation.Children[1];
            var code = (TextBox)confirmation.Children[0];
            Assert.True(code.IsEnabled);
            Assert.True(code.Focusable);
            window.UpdateLayout();
            var contentHost = Assert.IsType<ScrollViewer>(code.Template.FindName("PART_ContentHost", code));
            Assert.True(contentHost.ActualHeight >= code.FontSize);
            code.Text = "0";
            window.UpdateLayout();
            var firstDigit = code.GetRectFromCharacterIndex(0);
            for (var length = 2; length <= code.MaxLength; length++)
            {
                code.Text = "012345"[..length];
                window.UpdateLayout();
                var first = code.GetRectFromCharacterIndex(0);
                var last = code.GetRectFromCharacterIndex(length - 1, trailingEdge: true);
                var viewport = contentHost.TransformToAncestor(code).TransformBounds(new Rect(contentHost.RenderSize));
                Assert.Equal(firstDigit.X, first.X, precision: 1);
                Assert.True(first.X > viewport.Left && last.X < viewport.Right);
            }
            Assert.False(approve.IsEnabled);
            pairing.StatusResult = OperationResult<MobilePairingStatusDto>.Success(new(MobilePairingState.Pending, "Android Test", null));
            await WaitForPairingWindowAsync(() => approve.IsEnabled);
            code.Text = "１２３４５６";
            Assert.False(approve.IsEnabled);
            code.Text = "012345";
            Assert.True(approve.IsEnabled);
            approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("012345", pairing.ApprovedCode);
            await WaitForPairingWindowAsync(() => window.IsBound);
            Assert.Contains("已绑定", ((TextBlock)controls.Children[0]).Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Collapsed, qr.Visibility);
            Assert.Equal(Visibility.Collapsed, controls.Children[3].Visibility);
        }
        finally { window.Close(); }
    });

    private static async Task WaitForPairingWindowAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        while (!ready())
        {
            timeout.Token.ThrowIfCancellationRequested();
            await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            await Task.Delay(25, timeout.Token);
        }
    }

    [Fact]
    public Task Session_rows_follow_the_ui_language_for_missing_device_and_platform() => Run(async () =>
    {
        // 会话行绑定的是普通 DTO，语言切换不会重新跑行级 converter：行里缺失的设备/平台占位与
        // "最近活跃"前缀必须显式重建行才会变成另一种语言，同时不能丢掉本地化资源。
        var previous = MosaicLocalizationManager.Current;
        using var registration = MosaicLocalizationManager.Register(
            "auth-ui-tests", language => AuthLocalizationDictionaries.Dictionary(language == MosaicLanguage.English));
        try
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var now = DateTimeOffset.UtcNow;
            fixture.Auth.SessionsResult = [new("s-1", null, null, now, now, now.AddDays(10), false)];
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            UiTestApplication.EnsureTheme();
            var view = new AccountView { DataContext = model };
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative)
            });
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Palettes/Light.xaml", UriKind.Relative)
            });
            const int width = 600, height = 600;
            void Arrange()
            {
                view.Measure(new Size(width, height));
                view.Arrange(new Rect(0, 0, width, height));
                view.UpdateLayout();
            }
            static IEnumerable<FrameworkElement> Descendants(DependencyObject parent)
            {
                for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
                {
                    var child = VisualTreeHelper.GetChild(parent, index);
                    if (child is FrameworkElement element) yield return element;
                    foreach (var descendant in Descendants(child)) yield return descendant;
                }
            }
            string[] Texts() => Descendants(view).OfType<TextBlock>()
                .Select(text => text.Inlines.Count > 0
                    ? string.Concat(text.Inlines.OfType<Run>().Select(run => run.Text))
                    : text.Text)
                .Where(text => text.Length > 0)
                .ToArray();

            Arrange();
            Assert.Contains(Texts(), text => text.StartsWith("未知设备", StringComparison.Ordinal));
            Assert.Contains(Texts(), text => text.StartsWith("未知平台 · 最近活跃：", StringComparison.Ordinal));

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);
            Arrange();

            Assert.Contains(Texts(), text => text.StartsWith("Unknown device", StringComparison.Ordinal));
            Assert.Contains(Texts(), text => text.StartsWith("Unknown platform · Last active:", StringComparison.Ordinal));
            Assert.DoesNotContain(Texts(), text => text.Contains("未知", StringComparison.Ordinal));
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previous);
        }
    });

    [Fact]
    public Task Revoking_a_session_removes_it_from_the_list() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        signedIn.Auth.SessionsResult =
        [
            new("s-1", "Mosaic 桌面客户端", "windows", DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(10), true),
            new("s-2", "Mosaic 手机", "android", DateTimeOffset.UtcNow.AddDays(-5), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(5), false)
        ];
        await signedIn.ViewModel.InitializeAsync();
        Assert.True(signedIn.ViewModel.HasBoundMobile);

        UiTestApplication.EnsureTheme();
        var view = new AccountView { DataContext = signedIn.ViewModel };
        var badge = Assert.Single(LogicalDescendants(view).OfType<TextBlock>(),
            text => AutomationProperties.GetAutomationId(text) == "MobileBindingStatus");
        Assert.Equal(Visibility.Visible, badge.Visibility);

        await signedIn.ViewModel.RevokeSessionCommand.ExecuteAsync("s-2");

        Assert.False(signedIn.ViewModel.HasBoundMobile);
        await badge.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal(Visibility.Collapsed, badge.Visibility);
        var remaining = Assert.Single(signedIn.ViewModel.Sessions);
        Assert.Equal("s-1", remaining.Id);
        Assert.False(signedIn.ViewModel.IsError);

        static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var descendant in LogicalDescendants(child)) yield return descendant;
            }
        }
    });

    [Fact]
    public async Task Revoking_a_session_never_writes_an_old_account_response()
        => await Sta.Run(() =>
        {
            var revoke = new TaskCompletionSource<OperationResult>();
            var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
            return RunStaleSessionResponseAfterRevoke(revoke, snapshot,
                signal: fixture => { fixture.Auth.State = AuthState.SignedOut(Server); fixture.Auth.RaiseStateChanged(); },
                expectedSessionIds: []);
        });

    [Fact]
    public async Task Revoking_a_session_never_writes_a_previous_account_response()
        => await Sta.Run(() =>
        {
            var revoke = new TaskCompletionSource<OperationResult>();
            var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
            return RunStaleSessionResponseAfterRevoke(revoke, snapshot,
                signal: fixture =>
                {
                    fixture.Auth.State = new AuthState(AuthStatus.SignedIn, OtherAccount, Server);
                    fixture.Auth.RaiseStateChanged();
                },
                expectedSessionIds: ["fresh-b-1"]);
        });

    private static async Task RunStaleSessionResponseAfterRevoke(
        TaskCompletionSource<OperationResult> revoke,
        TaskCompletionSource<OperationResult<BackupSnapshotDto?>> snapshot,
        Action<Fixture> signal,
        params string[] expectedSessionIds)
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var now = DateTimeOffset.UtcNow;
        fixture.Auth.SessionsResult = [new("s-1", "桌面", "windows", now, now, now.AddDays(1), true)];
        fixture.Sync.PendingSnapshot = snapshot.Task;
        var model = fixture.ViewModel;
        await model.InitializeAsync();
        Assert.True(model.InitializeAsync().IsCompletedSuccessfully);
        fixture.Auth.PendingRevokes.Enqueue(revoke.Task);

        var revoking = model.RevokeSessionCommand.ExecuteAsync("s-1");
        Assert.True(model.IsBusy);
        Assert.False(model.RevokeSessionCommand.CanExecute("s-1"));
        Assert.Equal(1, fixture.Auth.RevokeSessionCalls);

        signal(fixture);
        revoke.SetResult(OperationResult.Success());
        await revoking;
        snapshot.SetResult(OperationResult<BackupSnapshotDto?>.Success(null));
        fixture.Auth.SessionsResult = [new("fresh-b-1", "新账号设备", "windows", now, now, now.AddDays(1), true)];
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        Assert.False(model.HasMessage);
        Assert.False(model.IsError);
        Assert.Equal(expectedSessionIds, model.Sessions.Select(session => session.Id));
    }

    [Fact]
    public async Task Manual_backup_refresh_discards_the_previous_account_snapshot()
        => await Sta.Run(async () =>
        {
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
            fixture.Sync.PendingSnapshot = snapshot.Task;
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            Assert.True(model.InitializeAsync().IsCompletedSuccessfully);

            var refreshing = model.RefreshLatestCommand.ExecuteAsync(null);
            Assert.True(model.IsBusy);
            fixture.Auth.State = new AuthState(AuthStatus.SignedIn, OtherAccount, Server);
            fixture.Auth.RaiseStateChanged();
            snapshot.SetResult(OperationResult<BackupSnapshotDto?>.Success(
                new BackupSnapshotDto("old-account-snapshot", DateTimeOffset.UtcNow, 1, 10, 2)));
            await refreshing;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.Empty(model.Sessions);
            Assert.False(model.HasMessage);
            Assert.False(model.IsError);
            Assert.False(model.HasRestore);
            Assert.False(model.HasSnapshot);
        });

    // C2 的另一半：陈旧的失败响应同样不能落到新账号页面。删掉 RefreshLatestAsync
    // 里 await 之后的 IsStaleSessionResponse 判定，本用例必须失败（错误提示会显示出来）。
    [Fact]
    public async Task Manual_backup_refresh_does_not_show_errors_from_the_previous_account()
        => await Sta.Run(async () =>
        {
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var snapshot = new TaskCompletionSource<OperationResult<BackupSnapshotDto?>>();
            fixture.Sync.PendingSnapshot = snapshot.Task;
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            Assert.True(model.InitializeAsync().IsCompletedSuccessfully);

            var refreshing = model.RefreshLatestCommand.ExecuteAsync(null);
            Assert.True(model.IsBusy);
            fixture.Auth.State = new AuthState(AuthStatus.SignedIn, OtherAccount, Server);
            fixture.Auth.RaiseStateChanged();
            snapshot.SetResult(OperationResult<BackupSnapshotDto?>.Failure(
                new OperationError("INTERNAL_ERROR", "旧账号的刷新失败")));
            await refreshing;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.False(model.HasMessage);
            Assert.False(model.IsError);
        });

    [Fact]
    public async Task Switching_accounts_clears_the_previous_account_message()
        => await Sta.Run(async () =>
        {
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var model = fixture.ViewModel;
            fixture.Auth.SessionsResult =
            [
                new("s-1", "桌面", "windows", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), true)
            ];
            await model.InitializeAsync();
            await model.RevokeSessionCommand.ExecuteAsync("s-1");
            Assert.Equal("会话已撤销。", model.Message);

            fixture.Auth.State = new AuthState(AuthStatus.SignedIn, OtherAccount, Server);
            fixture.Auth.RaiseStateChanged();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.False(model.HasMessage);
            Assert.Null(model.Message);
            Assert.False(model.IsError);
        });

    [Fact]
    public async Task Revoke_session_command_guards_busy_reports_exceptions_and_clears_the_message()
        => await Sta.Run(async () =>
        {
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            fixture.Auth.SessionsResult =
            [
                new("s-1", "桌面", "windows", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), true)
            ];
            Assert.True(model.RevokeSessionCommand.CanExecute("s-1"));
            Assert.False(model.RevokeSessionCommand.CanExecute(" "));

            var pending = new TaskCompletionSource<OperationResult>();
            fixture.Auth.PendingRevokes.Enqueue(pending.Task);
            var revoking = model.RevokeSessionCommand.ExecuteAsync("s-1");
            Assert.True(model.IsBusy);
            Assert.False(model.RevokeSessionCommand.CanExecute("s-1"));
            Assert.Equal(1, fixture.Auth.RevokeSessionCalls);

            // 忙碌时重复的 ExecuteAsync 必须被 GuardAsync 挡下，不能再打后端。
            await model.RevokeSessionCommand.ExecuteAsync("s-1");
            Assert.Equal(1, fixture.Auth.RevokeSessionCalls);

            pending.SetResult(OperationResult.Success());
            await revoking;
            Assert.False(model.IsBusy);
            Assert.True(model.RevokeSessionCommand.CanExecute("s-1"));

            fixture.Auth.PendingRevokes.Enqueue(Task.FromException<OperationResult>(new InvalidOperationException("revoke failed")));
            await model.RevokeSessionCommand.ExecuteAsync("s-1");

            Assert.False(model.IsBusy);
            Assert.True(model.RevokeSessionCommand.CanExecute("s-1"));
            Assert.Equal(2, fixture.Auth.RevokeSessionCalls);
            Assert.Single(fixture.Diagnostics.Reports);
            Assert.Equal("revoke failed", fixture.Diagnostics.Reports[0].Message);
            Assert.True(model.IsError);
            Assert.Equal(AuthLocalization.Error(null), model.Message);
        });

    [Fact]
    public Task Sessions_show_three_by_default_with_the_current_device_first_and_expand_on_demand() => Run(async () =>
    {
        // 会话卡默认只显示当前设备与最近活跃的两台设备；展开状态只是展示选择，Sessions 始终保留全部。
        var previous = MosaicLocalizationManager.Current;
        using var registration = MosaicLocalizationManager.Register(
            "n33-session-collapse", language => AuthLocalizationDictionaries.Dictionary(language == MosaicLanguage.English));
        try
        {
            await using var fixture = await new Fixture().StartAsync(signedIn: true);
            var now = DateTimeOffset.UtcNow;
            fixture.Auth.SessionsResult = Enumerable.Range(1, 8)
                .Select(index => new AuthSessionInfoDto(
                    $"s-{index}", $"Device {index}", "windows", now, now.AddMinutes(-index), now.AddDays(10), index == 5))
                .ToList();
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            var strings = AuthLocalizationDictionaries.Dictionary(
                MosaicLocalizationManager.Current == MosaicLanguage.English);

            Assert.Equal(8, model.Sessions.Count);
            Assert.Equal(3, model.VisibleSessions.Count);
            Assert.True(model.HasMoreSessions);
            Assert.False(model.ShowAllSessions);
            // 当前设备 s-5 排第一，其余按最近活跃倒序取前两条。
            Assert.Equal(new[] { "s-5", "s-1", "s-2" }, model.VisibleSessions.Select(session => session.Id));
            Assert.Equal(string.Format((string)strings["Auth.Sessions.ShowAll"], 8), model.SessionsToggleLabel);

            model.ToggleSessionsCommand.Execute(null);

            Assert.True(model.ShowAllSessions);
            Assert.Equal(8, model.VisibleSessions.Count);
            Assert.True(model.VisibleSessions[0].Current);
            Assert.Equal((string)strings["Auth.Sessions.Collapse"], model.SessionsToggleLabel);

            // 刷新完整列表后保持展开状态。
            await model.RefreshSessionsCommand.ExecuteAsync(null);
            Assert.True(model.ShowAllSessions);
            Assert.Equal(8, model.VisibleSessions.Count);
            Assert.True(model.VisibleSessions[0].Current);

            model.ToggleSessionsCommand.Execute(null);

            Assert.False(model.ShowAllSessions);
            Assert.Equal(3, model.VisibleSessions.Count);
            Assert.Equal(string.Format((string)strings["Auth.Sessions.ShowAll"], 8), model.SessionsToggleLabel);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previous);
        }
    });

    [Fact]
    public Task Revoking_a_session_refills_the_visible_rows_and_collapses_below_four() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var now = DateTimeOffset.UtcNow;
        fixture.Auth.SessionsResult = Enumerable.Range(1, 8)
            .Select(index => new AuthSessionInfoDto(
                $"s-{index}", $"Device {index}", "windows", now, now.AddMinutes(-index), now.AddDays(10), index == 5))
            .ToList();
        var model = fixture.ViewModel;
        await model.InitializeAsync();

        // 折叠状态下撤销一条：若还有更多会话，可见区自动补足为 3 条，按钮计数同步。
        await model.RevokeSessionCommand.ExecuteAsync("s-1");

        Assert.Equal(7, model.Sessions.Count);
        Assert.Equal(3, model.VisibleSessions.Count);
        Assert.Equal(new[] { "s-5", "s-2", "s-3" }, model.VisibleSessions.Select(session => session.Id));
        Assert.True(model.HasMoreSessions);
        Assert.Contains("7", model.SessionsToggleLabel, StringComparison.Ordinal);

        // 展开状态撤销保持展开。
        model.ToggleSessionsCommand.Execute(null);
        await model.RevokeSessionCommand.ExecuteAsync("s-2");
        Assert.True(model.ShowAllSessions);
        Assert.Equal(6, model.Sessions.Count);
        Assert.Equal(6, model.VisibleSessions.Count);

        foreach (var id in new[] { "s-3", "s-4", "s-6" })
            await model.RevokeSessionCommand.ExecuteAsync(id);

        // 降到 3 条时自动收起并隐藏按钮。
        Assert.Equal(3, model.Sessions.Count);
        Assert.False(model.ShowAllSessions);
        Assert.False(model.HasMoreSessions);
        Assert.Equal(3, model.VisibleSessions.Count);
        Assert.Equal(new[] { "s-5", "s-7", "s-8" }, model.VisibleSessions.Select(session => session.Id));
    });

    [Fact]
    public Task Switching_accounts_or_signing_out_reset_the_session_list_to_collapsed() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        var now = DateTimeOffset.UtcNow;
        fixture.Auth.SessionsResult = Enumerable.Range(1, 8)
            .Select(index => new AuthSessionInfoDto(
                $"s-{index}", $"Device {index}", "windows", now, now.AddMinutes(-index), now.AddDays(10), index == 5))
            .ToList();
        var model = fixture.ViewModel;
        await model.InitializeAsync();
        model.ToggleSessionsCommand.Execute(null);
        Assert.Equal(8, model.VisibleSessions.Count);

        fixture.Auth.State = new AuthState(
            AuthStatus.SignedIn,
            new AuthAccountDto(Guid.Parse("33333333-3333-3333-3333-333333333333"), "other@example.com", "另一位用户"),
            Server);
        fixture.Auth.RaiseStateChanged();

        Assert.False(model.ShowAllSessions);
        Assert.Equal(3, model.VisibleSessions.Count);
        Assert.Equal(8, model.Sessions.Count);
        Assert.Equal("s-5", model.VisibleSessions[0].Id);

        await model.LogoutCommand.ExecuteAsync(null);

        Assert.False(model.ShowAllSessions);
        Assert.Empty(model.Sessions);
        Assert.Empty(model.VisibleSessions);
        Assert.False(model.HasMoreSessions);
    });

    [Fact]
    public Task Deleting_the_account_asks_for_confirmation_and_never_deletes_silently() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();

        signedIn.ViewModel.ShowDeleteDialogCommand.Execute(null);
        Assert.True(signedIn.ViewModel.DeleteDialogVisible);
        Assert.True(signedIn.ViewModel.DeleteUsePassword);

        signedIn.Dialogs.ConfirmResult = false;
        signedIn.ViewModel.DeleteCredential = "correct horse battery";
        await signedIn.ViewModel.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal(0, signedIn.Auth.DeleteAccountCalls);

        signedIn.Dialogs.ConfirmResult = true;
        await signedIn.ViewModel.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal(1, signedIn.Auth.DeleteAccountCalls);
        Assert.Equal("correct horse battery", signedIn.Auth.LastDeletePassword);
        Assert.Null(signedIn.Auth.LastDeleteCode);
        Assert.False(signedIn.ViewModel.DeleteDialogVisible);
        Assert.False(signedIn.ViewModel.IsError);
    });

    [Fact]
    public Task Deleting_with_an_email_code_validates_the_code_format() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();

        signedIn.ViewModel.ShowDeleteDialogCommand.Execute(null);
        signedIn.ViewModel.DeleteUseCode = true;
        signedIn.ViewModel.DeleteCredential = "12ab";

        await signedIn.ViewModel.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Equal(0, signedIn.Auth.DeleteAccountCalls);
        Assert.True(signedIn.ViewModel.IsError);

        signedIn.ViewModel.DeleteCredential = "123456";
        await signedIn.ViewModel.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal(1, signedIn.Auth.DeleteAccountCalls);
        Assert.Equal("123456", signedIn.Auth.LastDeleteCode);
        Assert.Null(signedIn.Auth.LastDeletePassword);
    });

    [Fact]
    public Task Sending_the_delete_code_uses_the_delete_account_purpose() => RunFixture(async fixture =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();

        signedIn.ViewModel.ShowDeleteDialogCommand.Execute(null);
        signedIn.ViewModel.DeleteUseCode = true;
        await signedIn.ViewModel.SendDeleteCodeCommand.ExecuteAsync(null);

        Assert.Equal(1, signedIn.Auth.SendCodeCalls);
        Assert.Equal("user@example.com", signedIn.Auth.LastEmail);
        Assert.False(signedIn.ViewModel.IsError);
    });

    [Fact]
    public Task A_fresh_install_stays_offline_until_the_user_chooses() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        Assert.True(fixture.ViewModel.IsSignedOut);
        Assert.True(fixture.ViewModel.IsLoginMode);
        Assert.True(fixture.ViewModel.ShowLoginCard);
        Assert.Equal(0, fixture.Auth.LoginCalls);
        Assert.Equal(0, fixture.Sync.RefreshCalls);
    });

    [Fact]
    public Task Choosing_offline_shows_the_note_without_writing_state() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        fixture.ViewModel.UseOfflineCommand.Execute(null);

        Assert.True(fixture.ViewModel.ShowOfflineNote);
        Assert.False(fixture.ViewModel.ShowLoginCard);
        Assert.Empty(fixture.Settings.Commits);
    });

    [Fact]
    public Task The_factory_restores_the_offline_choice_on_the_next_visit() => Run(async () =>
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var saved = false;
        await using var model = new AccountViewModel(
            fixture.Auth, new TestPairing(), fixture.Sync, fixture.Settings, fixture.Dialogs, new Dispatcher(), fixture.Diagnostics,
            fixture.Opened.Add, fixture.Copied.Add, offlineChosenChanged: value => saved = value);

        await model.InitializeAsync();
        model.UseOfflineCommand.Execute(null);
        Assert.True(saved);

        await using var restored = new AccountViewModel(
            fixture.Auth, new TestPairing(), fixture.Sync, fixture.Settings, fixture.Dialogs, new Dispatcher(), fixture.Diagnostics,
            fixture.Opened.Add, fixture.Copied.Add, offlineChosen: saved);
        await restored.InitializeAsync();
        Assert.True(restored.ShowOfflineNote);
        Assert.False(restored.ShowLoginCard);
    });

    [Fact]
    public Task A_signed_in_install_never_shows_the_login_card() => RunFixture(async _ =>
    {
        await using var signedIn = await new Fixture().StartAsync(signedIn: true);
        await signedIn.ViewModel.InitializeAsync();

        Assert.True(signedIn.ViewModel.IsSignedIn);
        Assert.False(signedIn.ViewModel.ShowLoginCard);
        Assert.True(signedIn.ViewModel.ShowAccountSettings);
    });

    [Fact]
    public Task Configuring_a_server_alone_writes_no_first_run_choice() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.SaveServerCommand.ExecuteAsync(null);
        Assert.True(fixture.ViewModel.IsServerConfigured);
        Assert.True(fixture.ViewModel.ShowLoginCard);
        Assert.DoesNotContain(fixture.Settings.Commits, draft => draft.ContainsKey("auth.accountChoiceMade"));
    });

    [Fact]
    public Task Offline_exit_opens_start_without_calling_logout() => RunFixture(async fixture =>
    {
        await fixture.ViewModel.InitializeAsync();

        await fixture.ViewModel.LogoutCommand.ExecuteAsync(null);

        Assert.Equal(0, fixture.Auth.LogoutCalls);
        Assert.Equal(0, fixture.Dialogs.Confirms);
        Assert.True(fixture.ViewModel.ShowStartPage);
    });

    [Fact]
    public Task Signing_out_clears_sessions_restore_summary_and_snapshot() => Run(async () =>
    {
        await using var fixture = new Fixture();
        var now = DateTimeOffset.UtcNow;
        await fixture.StartAsync(signedIn: true);
        // StartAsync 会重置服务替身的初始状态，备份/恢复摘要必须在启动之后再布置。
        fixture.Auth.SessionsResult =
        [
            new AuthSessionInfoDto("session-1", "Windows", "Windows 11", now.AddDays(-1), now, now.AddDays(30), true)
        ];
        fixture.Sync.State = new(true,
            new BackupSnapshotDto("snap-1", now, 3, 100, 7), new RestoreSummary(3, 2, 0));
        await fixture.ViewModel.InitializeAsync();
        Assert.True(fixture.ViewModel.HasRestore);

        await fixture.ViewModel.LogoutCommand.ExecuteAsync(null);

        Assert.Equal(1, fixture.Auth.LogoutCalls);
        Assert.True(fixture.ViewModel.IsSignedOut);
        Assert.True(fixture.ViewModel.ShowStartPage);
        Assert.Empty(fixture.ViewModel.Sessions);
        // SnapshotSummary 在无备份时回退为本地化提示文本，摘要是否清空由 RestoreSummary 判定。
        Assert.Null(fixture.ViewModel.RestoreSummary);
        Assert.False(fixture.ViewModel.HasRestore);
    });

    [Fact]
    public Task A_signed_out_account_page_shows_the_login_card() => Run(async () =>
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        await fixture.ViewModel.InitializeAsync();

        // 启动页固定为任务页后，用户从设置进入账户页也必须看到登录入口，而不是空白设置页。
        Assert.True(fixture.ViewModel.ShowStartPage);
        Assert.False(fixture.ViewModel.ShowAccountSettings);
        Assert.True(fixture.ViewModel.ShowLoginCard);
    });

    [Fact]
    public Task A_signed_in_account_page_switches_from_the_start_page_to_settings() => Run(async () =>
    {
        await using var fixture = await new Fixture().StartAsync(signedIn: true);
        await fixture.ViewModel.InitializeAsync();

        Assert.True(fixture.ViewModel.ShowAccountSettings);
        Assert.False(fixture.ViewModel.ShowStartPage);
    });

    [Fact]
    public Task Device_sign_in_without_a_server_is_refused_instead_of_using_the_default() => Run(async () =>
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.Auth.State = AuthState.SignedOut();
        await fixture.ViewModel.InitializeAsync();

        await fixture.ViewModel.StartDeviceCommand.ExecuteAsync(null);

        Assert.Equal(0, fixture.Auth.StartDeviceCalls);
        Assert.True(fixture.ViewModel.ShowServerPanel);
        Assert.True(fixture.ViewModel.IsError);
    });

    [Fact]
    public Task Browser_approval_of_the_device_code_signs_in_and_stops_polling() => Run(async () =>
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.Auth.PollStatus = DeviceAuthorizationStatus.Approved;
        fixture.Auth.DeviceAuthorization = new("device-code", "BAADC832", new Uri("https://sync.example.com/device"),
            new Uri("https://sync.example.com/device?code=BAADC832"), 60, 2);
        await fixture.ViewModel.InitializeAsync();

        await fixture.ViewModel.StartDeviceCommand.ExecuteAsync(null);
        for (var attempt = 0; attempt < 200 && fixture.ViewModel.IsDeviceRunning; attempt++) await Task.Delay(25);

        Assert.Equal(1, fixture.Auth.StartDeviceCalls);
        Assert.False(fixture.ViewModel.IsDeviceRunning);
        Assert.True(fixture.ViewModel.IsSignedIn);
    });
}
