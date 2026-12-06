using System.Text.Json;
using Mosaic.Mobile.Core;
using Microsoft.Data.Sqlite;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Tests;

public sealed class KernelTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Unconfigured_server_renders_a_configuration_card()
    {
        var harness = CreateHarness(configured: false);
        var model = await harness.Kernel.RefreshAsync(CancellationToken.None);

        Assert.Equal(CardState.NeedsConfiguration, model.State);
        Assert.Empty(harness.Api.Requests);
    }

    [Fact]
    public async Task Missing_session_renders_the_sign_in_state()
    {
        var harness = CreateHarness(configured: true, withSession: false);
        var model = await harness.Kernel.RefreshAsync(CancellationToken.None);

        Assert.Equal(CardState.NeedsSignIn, model.State);
        Assert.Equal("未登录", model.Headline);
    }

    [Fact]
    public async Task Offline_restore_keeps_cached_rows_visible()
    {
        var harness = CreateHarness(configured: true, withSession: true);
        SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        harness.Api.Responder = (_, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Transport<MeDto>(),
            _ => FakeMosaicApi.Transport<SyncChangePageDto>(),
        };

        var model = await harness.Kernel.RefreshAsync(CancellationToken.None);

        Assert.Equal(CardState.Ready, model.State);
        Assert.Single(model.Rows);
        Assert.Equal("整理周报", model.Rows[0].Title);
        Assert.StartsWith("离线", model.Detail, StringComparison.Ordinal);
        Assert.False(model.ServerReachable);
    }

    [Fact]
    public async Task Ready_card_lists_unarchived_tasks_after_a_pull()
    {
        var harness = CreateHarness(configured: true, withSession: true);
        SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            _ when path.StartsWith("v1/sync/pull", StringComparison.Ordinal) && method == "GET" =>
                FakeMosaicApi.Ok(new SyncChangePageDto
                {
                    Protocol = 2, Epoch = "0123456789abcdef0123456789abcdef",
                    Changes = [], NextCursor = "7", HasMore = false,
                }),
            "v1/sync/capabilities" => FakeMosaicApi.Ok(new SyncCapabilitiesDto
            {
                Protocol = 2, MinClientProtocol = 2, Epoch = "0123456789abcdef0123456789abcdef",
                MigrationState = "ready", Features = ["commands", "reconcile"],
            }),
            _ => throw new InvalidOperationException($"{method} {path}"),
        };

        var model = await harness.Kernel.RefreshAsync(CancellationToken.None);

        Assert.Equal(CardState.Ready, model.State);
        Assert.Single(model.Rows);
        Assert.Equal("1 项待办", model.Headline);
        Assert.True(model.ServerReachable);
    }

    [Fact]
    public async Task Rejected_refresh_clears_tokens_and_reports_session_expired()
    {
        var harness = CreateHarness(configured: true, withSession: true, accessTokenExpired: true);
        harness.Api.Responder = (_, path, _) => path == "v1/auth/refresh"
            ? FakeMosaicApi.Failure<SessionDto>(401, WireErrorCodes.AuthInvalidRefresh)
            : throw new InvalidOperationException(path);

        var model = await harness.Kernel.RefreshAsync(CancellationToken.None);

        Assert.Equal(CardState.SessionExpired, model.State);
        Assert.Null(await harness.Tokens.LoadSessionAsync(harness.Configuration.NormalizedOrigin, CancellationToken.None));
    }

    [Fact]
    public async Task Archive_action_pushes_the_intent_and_confirms_the_receipt()
    {
        var harness = CreateHarness(configured: true, withSession: true);
        harness.Api.Responder = (method, path, body) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            "v1/sync/capabilities" => FakeMosaicApi.Capabilities(),
            "v1/sync/changes" when method == "POST" => FakeMosaicApi.Applied((ChangePushRequestDto)body!),
            _ when method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal) =>
                FakeMosaicApi.Ok(new SyncChangePageDto
                {
                    Protocol = 2,
                    Epoch = "0123456789abcdef0123456789abcdef",
                    Changes = [],
                    NextCursor = "43",
                    HasMore = false,
                }),
            _ => throw new InvalidOperationException(path),
        };
        SeedProjection(
            harness.Configuration,
            Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)),
            Sample.Task(
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                Sample.Payload(Guid.Parse("22222222-2222-2222-2222-222222222222"), title: "第二项")));

        var result = await harness.Kernel.ExecuteAsync(Sample.TaskId, CardAction.Archive, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(CommandOutcome.Applied, result.Outcome);
        Assert.Equal("已归档并同步", result.Message);
        Assert.Equal("第二项", Assert.Single(result.Model.Rows).Title);
        Assert.Contains(harness.Api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes");
    }

    [Fact]
    public async Task Enqueue_task_intent_persists_without_a_network_round_trip()
    {
        var harness = CreateHarness(configured: true, withSession: true, accessTokenExpired: true);
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        await using var projection = SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));

        var result = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, CancellationToken.None);

        Assert.Equal(CommandOutcome.Queued, result.Outcome);
        Assert.True(Assert.Single(result.Model.Rows).IsCompleted);
        Assert.Empty(await harness.Kernel.ReadTasksAsync(WidgetTaskGroup.Pending, 10, CancellationToken.None));
        Assert.Equal("pending", (await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None))!.State);
        var factory = new FakeApiFactory(harness.Api);
        var reopened = new MobileKernel(new FixedServerConfigProvider { Configuration = harness.Configuration },
            new SessionManager(factory, harness.Tokens), factory, _directory.Path);
        Assert.Equal(Sample.TaskId, Assert.Single(await reopened.ReadTasksAsync(WidgetTaskGroup.Completed, 10, CancellationToken.None)).Id);
        Assert.Empty(harness.Api.Requests);
    }

    [Fact]
    public async Task Widget_lists_every_unarchived_task_and_opens_only_current_owner_notes()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true, accessTokenExpired: true);
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        var completedId = Guid.NewGuid();
        var archivedId = Guid.NewGuid();
        var blankId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var remaining = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid())
            .Select(id => Sample.Task(id, Sample.Payload(id)));
        await using var projection = SeedProjection(harness.Configuration,
            [Sample.Task(completedId, Sample.Payload(completedId, isCompleted: true, completedAt: now)),
             Sample.Task(archivedId, Sample.Payload(archivedId, archivedAt: now)), Sample.Task(blankId, Sample.Payload(blankId, title: "无备注任务", notes: "   ")), .. remaining]);
        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var rows = await harness.Kernel.ReadWidgetRowsAsync(owner, ct);

        Assert.Equal(103, rows.Count);
        Assert.Contains(rows, row => row.Id == completedId && row.IsCompleted && row.HasNotes);
        Assert.Contains(rows, row => row.Id == blankId && !row.HasNotes);
        Assert.DoesNotContain(rows, row => row.Id == archivedId);
        Assert.Equal(("整理周报", "不应出现在卡片上的备注"), await harness.Kernel.ReadWidgetDetailAsync(completedId, owner, ct));
        Assert.Null(await harness.Kernel.ReadWidgetDetailAsync(blankId, owner, ct));
        Assert.Null(await harness.Kernel.ReadWidgetDetailAsync(archivedId, owner, ct));
        Assert.Null(await harness.Kernel.ReadWidgetDetailAsync(completedId, "stale-owner", ct));
        Assert.Empty(await harness.Kernel.ReadWidgetRowsAsync("stale-owner", ct));

        Assert.Equal(CommandOutcome.NotFound,
            (await harness.Kernel.SaveTaskIntentAsync(completedId, TaskAction.Archive, "stale-owner", ct)).Outcome);
        Assert.Null(await projection.GetQueueAsync(completedId, ct));
        Assert.Equal(CommandOutcome.Queued,
            (await harness.Kernel.SaveTaskIntentAsync(completedId, TaskAction.Archive, owner, ct)).Outcome);
        Assert.DoesNotContain(await harness.Kernel.ReadWidgetRowsAsync(owner, ct), row => row.Id == completedId);
        Assert.Contains(await harness.Kernel.ReadWidgetRowsAsync(owner, archived: true, ct),
            row => row.Id == completedId && row.HasNotes);
        Assert.Null(await harness.Kernel.ReadWidgetDetailAsync(completedId, owner, ct));
        Assert.True((await projection.FindAsync(completedId, ct))!.IsCompleted);
        Assert.Empty(harness.Api.Requests);
    }

    [Fact]
    public async Task Widget_completion_circle_toggles_both_directions_before_network_sync()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true, accessTokenExpired: true);
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        var now = DateTimeOffset.UtcNow;
        var completedPayloadJson = Sample.Payload(Sample.TaskId, isCompleted: true, completedAt: now);
        await using var projection = SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, completedPayloadJson));
        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;

        var reopened = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.ToggleComplete, owner, ct, desiredCompletion: false);
        Assert.Equal(CommandOutcome.Queued, reopened.Outcome);
        var task = (await projection.FindAsync(Sample.TaskId, ct))!;
        Assert.False(task.IsCompleted);
        using var reopenedPayload = JsonDocument.Parse(task.PayloadJson);
        Assert.False(reopenedPayload.RootElement.GetProperty("isCompleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, reopenedPayload.RootElement.GetProperty("completedAtUtc").ValueKind);

        var completed = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.ToggleComplete, owner, ct, desiredCompletion: true);
        Assert.Equal(CommandOutcome.Queued, completed.Outcome);
        var completedTask = (await projection.FindAsync(Sample.TaskId, ct))!;
        Assert.True(completedTask.IsCompleted);
        using var completedPayload = JsonDocument.Parse(completedTask.PayloadJson);
        Assert.True(completedPayload.RootElement.GetProperty("isCompleted").GetBoolean());
        Assert.Equal(JsonValueKind.String, completedPayload.RootElement.GetProperty("completedAtUtc").ValueKind);
        Assert.Equal("complete", (await projection.GetQueueAsync(Sample.TaskId, ct))!.IntentKind);
        Assert.Empty(harness.Api.Requests);
    }

    [Fact]
    public async Task Completion_saves_while_a_sync_is_waiting_for_the_server()
    {
        var harness = CreateHarness(configured: true, withSession: true);
        await using var projection = SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        using var enterNetwork = new ManualResetEventSlim();
        using var finishNetwork = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        harness.Api.Responder = (_, path, body) =>
        {
            if (path == "v1/sync/capabilities")
            {
                enterNetwork.Set();
                if (!finishNetwork.Wait(TimeSpan.FromSeconds(10), cancellationToken)) throw new TimeoutException(path);
                return FakeMosaicApi.Capabilities();
            }
            return path switch
            {
                "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
                "v1/sync/changes" => FakeMosaicApi.Applied((ChangePushRequestDto)body!),
                _ when path.StartsWith("v1/sync/pull", StringComparison.Ordinal) => FakeMosaicApi.Capabilities(),
                _ => throw new InvalidOperationException(path),
            };
        };

        var sync = Task.Run(() => harness.Kernel.SynchronizeAsync(cancellationToken), cancellationToken);
        try
        {
            Assert.True(enterNetwork.Wait(TimeSpan.FromSeconds(10), cancellationToken));
            using var localBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            localBudget.CancelAfter(TimeSpan.FromSeconds(2));
            var saved = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, localBudget.Token);
            Assert.Equal(CommandOutcome.Queued, saved.Outcome);
            Assert.Equal(Sample.TaskId, Assert.Single(await harness.Kernel.ReadTasksAsync(WidgetTaskGroup.Completed, 10, localBudget.Token)).Id);
        }
        finally
        {
            finishNetwork.Set();
            await sync;
        }

        Assert.Single(harness.Api.Requests, request => request.Path == "v1/sync/changes" && request.Method == "POST");
        Assert.Null(await projection.GetQueueAsync(Sample.TaskId, cancellationToken));
    }

    [Fact]
    public async Task Conflict_sync_keeps_a_visible_failure_detail_until_the_next_action()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true);
        await using var projection = SeedProjection(harness.Configuration,
            Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            "v1/sync/capabilities" => FakeMosaicApi.Capabilities(),
            "v1/sync/changes" when method == "POST" =>
                FakeMosaicApi.Failure<ChangePushResponseDto>(409, WireErrorCodes.SyncConflict),
            _ when path.StartsWith("v1/sync/pull", StringComparison.Ordinal) => FakeMosaicApi.Capabilities(),
            _ => throw new InvalidOperationException(path),
        };

        var saved = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);
        Assert.Equal(CommandOutcome.Queued, saved.Outcome);

        var conflicted = await harness.Kernel.SynchronizeAsync(ct);
        Assert.Equal(MobileKernel.SyncFailureDetail, conflicted.Detail);
        Assert.Equal("conflict", (await projection.GetQueueAsync(Sample.TaskId, ct))!.State);

        // A later automatic redraw must carry the same status, not the default count.
        var redrawn = await harness.Kernel.SynchronizeAsync(ct);
        Assert.Equal(MobileKernel.SyncFailureDetail, redrawn.Detail);
        // Reloading the cached projection (process restart) keeps it visible too.
        var cached = await harness.Kernel.ReadCachedModelAsync(ct);
        Assert.Equal(MobileKernel.SyncFailureDetail, cached.Detail);
        Assert.Single(cached.Rows);
    }

    [Fact]
    public async Task Blocked_sync_keeps_a_visible_failure_detail()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true);
        await using var projection = SeedProjection(harness.Configuration,
            Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            "v1/sync/capabilities" => FakeMosaicApi.Capabilities(),
            "v1/sync/changes" when method == "POST" =>
                FakeMosaicApi.Failure<ChangePushResponseDto>(400, WireErrorCodes.SyncInvalid),
            _ when path.StartsWith("v1/sync/pull", StringComparison.Ordinal) => FakeMosaicApi.Capabilities(),
            _ => throw new InvalidOperationException(path),
        };

        await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);

        var blocked = await harness.Kernel.SynchronizeAsync(ct);
        Assert.Equal("blocked", (await projection.GetQueueAsync(Sample.TaskId, ct))!.State);
        Assert.Equal(MobileKernel.SyncFailureDetail, blocked.Detail);
        Assert.Equal(MobileKernel.SyncFailureDetail, (await harness.Kernel.ReadCachedModelAsync(ct)).Detail);
    }

    [Fact]
    public async Task Repeating_a_task_that_is_in_conflict_reports_the_conflict_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true);
        await using var projection = SeedProjection(harness.Configuration,
            Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            "v1/sync/capabilities" => FakeMosaicApi.Capabilities(),
            "v1/sync/changes" when method == "POST" =>
                FakeMosaicApi.Failure<ChangePushResponseDto>(409, WireErrorCodes.SyncConflict),
            _ when path.StartsWith("v1/sync/pull", StringComparison.Ordinal) => FakeMosaicApi.Capabilities(),
            _ => throw new InvalidOperationException(path),
        };

        await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);
        await harness.Kernel.SynchronizeAsync(ct);
        Assert.Equal("conflict", (await projection.GetQueueAsync(Sample.TaskId, ct))!.State);

        var again = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);

        Assert.Equal(CommandOutcome.Conflict, again.Outcome);
        Assert.Equal("任务存在同步冲突，请先处理", again.Message);
        Assert.Equal("任务存在同步冲突，请先处理", again.Model.Detail);
    }

    [Fact]
    public async Task Save_failure_returns_a_retry_prompt_instead_of_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: true);
        var identity = ProjectionIdentity.Create(harness.Configuration.NormalizedOrigin, "user-1");
        await using (SeedProjection(harness.Configuration, Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))))
        {
            // Seed then close so the kernel opens its own cached connection below.
        }

        // Open and cache the kernel projection before the lock, so the write (not the
        // open) is what fails and exercises the ProjectionStorageException catch.
        Assert.Equal(CardState.Ready, (await harness.Kernel.ReadCachedModelAsync(ct)).State);

        var dbPath = Path.Combine(_directory.Path, TaskProjection.DirectoryName, identity.OwnerKey + ".db");
        await using var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString());
        await blocker.OpenAsync(ct);
        await using (var begin = blocker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync(ct);
        }

        try
        {
            var result = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);

            Assert.Equal(CommandOutcome.NotReady, result.Outcome);
            Assert.Equal(MobileKernel.SaveFailureDetail, result.Message);
            Assert.Equal(MobileKernel.SaveFailureDetail, result.Model.Detail);
        }
        finally
        {
            await using var rollback = blocker.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            await rollback.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Save_without_a_ready_projection_returns_an_unsaved_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(configured: true, withSession: false);

        var result = await harness.Kernel.SaveTaskIntentAsync(Sample.TaskId, TaskAction.Complete, ct);

        Assert.Equal(CommandOutcome.NotReady, result.Outcome);
        Assert.StartsWith("未保存：", result.Message);
        Assert.Equal(CardState.NeedsSignIn, result.Model.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Model.Detail));
        Assert.Empty(harness.Api.Requests);
    }

    private Harness CreateHarness(bool configured, bool withSession = false, bool accessTokenExpired = false)
    {
        var secrets = new InMemorySecretStorage();
        var tokens = new TokenStore(secrets);
        var api = new FakeMosaicApi();
        var configuration = FixedServerConfigProvider.CreateConfiguration();
        var session = new SessionManager(new FakeApiFactory(api), tokens);
        var config = new FixedServerConfigProvider { Configuration = configured ? configuration : null };
        var kernel = new MobileKernel(config, session, new FakeApiFactory(api), _directory.Path, TimeProvider.System, new UnavailableFluidCloudAdapter());

        if (withSession)
        {
            var now = DateTimeOffset.UtcNow;
            tokens.SaveSessionAsync(
                new StoredSession
                {
                    ServerOrigin = configuration.NormalizedOrigin,
                    UserId = "user-1",
                    AccessToken = "access",
                    RefreshToken = "refresh",
                    AccessTokenExpiresAt = accessTokenExpired ? now.AddSeconds(-1) : now.AddHours(1),
                    RefreshTokenExpiresAt = now.AddDays(30),
                    DeviceId = "device-1",
                },
                CancellationToken.None).GetAwaiter().GetResult();
        }

        return new Harness(kernel, api, tokens, configuration);
    }

    private TaskProjection SeedProjection(ServerConfiguration configuration, params SyncedTask[] tasks) =>
        Sample.SeededProjection(_directory.Path, ProjectionIdentity.Create(configuration.NormalizedOrigin, "user-1"), tasks);

    private sealed record Harness(MobileKernel Kernel, FakeMosaicApi Api, TokenStore Tokens, ServerConfiguration Configuration);
}