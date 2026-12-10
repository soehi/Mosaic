using System.Text.Json;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Sync.Core.Tests;

/// <summary>
/// v2 同步服务的行为：登录门槛、任务 outbox 推送、快照恢复与 cursor/epoch 成对落库。
/// 这里的旧备份用例已按现行 v2 契约重写：设置只在恢复时进入快照，上传只发送任务命令。
/// </summary>
public sealed class SyncServiceTests
{
    private static readonly Guid TaskId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherId = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static TaskItemDto MakeTask(Guid id, string title = "任务", long revision = 1) =>
        new(id, title, "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, revision);

    private static JsonElement Payload(TaskItemDto task) => JsonSerializer.SerializeToElement(new
    {
        id = task.Id,
        title = task.Title,
        notes = task.Notes,
        isCompleted = task.IsCompleted,
        createdAtUtc = task.CreatedAtUtc,
        updatedAtUtc = task.UpdatedAtUtc,
        revision = task.Revision,
        completedAtUtc = task.CompletedAtUtc,
        archivedAtUtc = task.ArchivedAtUtc,
        restoredAtUtc = task.RestoredAtUtc,
    }, SyncCanonicalJson.Options);

    private static SyncAuthoritative Item(TaskItemDto task, IReadOnlyList<SyncAttachmentRef>? attachments = null) =>
        new("task", task.Id.ToString("D"), task.Revision, false, Payload(task), attachments ?? [], task.Revision);

    private static SyncSnapshot Snapshot(string cursor = "5", string floor = "2", params SyncAuthoritative[] items) =>
        new("snap-1", 1, "epoch", cursor, floor, items, []);

    private sealed class Fixture
    {
        public FakeAuthApi Auth { get; } = new();
        public FakeSyncTransport Transport { get; } = new();
        public FakeTaskTransferApi Tasks { get; } = new();
        public FakeSyncStore Store { get; } = new();
        public FakeSettings Settings { get; } = new();
        public Diagnostics Diagnostics { get; } = new();
        public SyncModule? Module { get; private set; }
        public ISyncApi Api => Module!.Api;

        public async Task<Fixture> StartAsync()
        {
            Module = new SyncModule(new(Auth, Transport, Tasks, Store, Settings, new Gate(), Diagnostics));
            await Module.ActivateAsync();
            return this;
        }
    }

    [Fact]
    public async Task Upload_without_signing_in_is_refused_without_network_access()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Auth.State = AuthState.SignedOut(new Uri("https://sync.example.com/"));

        var upload = await fixture.Api.UploadTasksAsync();

        Assert.False(upload.IsSuccess);
        Assert.Equal(SyncErrorCodes.NotSignedIn, upload.Error!.Code);
        Assert.Equal(0, fixture.Transport.Runs);
        Assert.Empty(fixture.Transport.Calls);
    }

    [Fact]
    public async Task Manual_sync_is_not_blocked_by_the_automatic_backup_switch()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Settings.Values["sync.autoSyncEnabled"] = false;
        fixture.Store.Epoch = "epoch";

        var result = await fixture.Api.UploadTasksAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, fixture.Transport.Runs);
    }

    [Fact]
    public async Task Manual_upload_with_an_empty_outbox_completes_without_error()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";

        var result = await fixture.Api.UploadTasksAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(0, result.Value.Pushed);
        Assert.Equal(0, fixture.Transport.Pushes);
        Assert.Equal(0, fixture.Transport.Pulls);
    }

    [Fact]
    public async Task Upload_sends_only_task_commands_and_never_settings()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.AddTask(MakeTask(TaskId, "任务一"));
        fixture.Store.AddTask(MakeTask(OtherId, "任务二"));

        var result = await fixture.Api.UploadAsync(includeSettings: true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, fixture.Transport.Pushes);
        Assert.All(fixture.Transport.Commands, command => Assert.Equal(SyncItemKinds.Task, command.Kind));
        Assert.DoesNotContain(fixture.Transport.Commands, command => command.Kind == SyncItemKinds.Setting);
    }

    [Fact]
    public async Task Upload_never_sends_host_specific_settings_values()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Settings.Values["sync.enabled"] = true;
        fixture.Settings.Values["tasks.view"] = "host-specific";
        fixture.Store.AddTask(MakeTask(TaskId));

        var result = await fixture.Api.UploadAsync(includeSettings: true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.All(fixture.Transport.Commands, command =>
            Assert.DoesNotContain("host-specific", command.Payload?.GetRawText() ?? ""));
    }

    [Fact]
    public async Task Upload_ignores_settings_even_when_fourteen_are_defined()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        for (var index = 0; index < 14; index++) fixture.Settings.Values["settings.portable." + index] = index;
        fixture.Store.AddTask(MakeTask(TaskId));

        var result = await fixture.Api.UploadAsync(includeSettings: true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Single(fixture.Transport.Commands);
        Assert.Equal(SyncItemKinds.Task, fixture.Transport.Commands[0].Kind);
    }

    [Fact]
    public async Task Upload_with_include_settings_false_still_pushes_pending_tasks()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.AddTask(MakeTask(TaskId));

        var result = await fixture.Api.UploadAsync(includeSettings: false);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, fixture.Transport.Pushes);
    }

    [Fact]
    public async Task Include_settings_flag_does_not_change_v2_push_commands()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.AddTask(MakeTask(TaskId));

        var withoutSettings = await fixture.Api.UploadAsync(includeSettings: false);
        var withSettings = await fixture.Api.UploadAsync(includeSettings: true);

        Assert.True(withoutSettings.IsSuccess, withoutSettings.Error?.Message);
        Assert.True(withSettings.IsSuccess, withSettings.Error?.Message);
        // 第二轮没有待发命令可推，但 includeSettings 不会额外生成设置命令。
        Assert.Equal(1, fixture.Transport.Pushes);
        Assert.All(fixture.Transport.Commands, command => Assert.Equal(SyncItemKinds.Task, command.Kind));
    }

    [Fact]
    public async Task Refresh_latest_records_the_remote_snapshot_in_state()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Transport.Snapshot = Snapshot("7", "3", Item(MakeTask(TaskId)));

        var latest = await fixture.Api.RefreshLatestAsync();

        Assert.True(latest.IsSuccess, latest.Error?.Message);
        Assert.Equal("snap-1", latest.Value!.SnapshotId);
        Assert.Equal(7, latest.Value.Cursor);
        Assert.Equal(7, fixture.Api.State.LatestSnapshot!.Cursor);
    }

    [Fact]
    public async Task Download_restores_tasks_and_writes_the_snapshot_cursor()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.AddTask(MakeTask(OtherId, "待发任务"));
        fixture.Transport.Snapshot = Snapshot("5", "2", Item(MakeTask(TaskId, "远端任务", 3)));

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, result.Value.TaskCount);
        Assert.Equal(1, fixture.Store.CommitCalls);
        Assert.Equal(5, fixture.Store.Cursor);
        Assert.Equal("epoch", fixture.Store.Epoch);
        Assert.Equal("远端任务", Assert.Single(fixture.Store.Records).Task.Title);
        // 恢复只替换任务投影，待发 outbox 必须保留。
        Assert.Single(fixture.Store.Pending);
    }

    [Fact]
    public async Task Download_without_a_remote_snapshot_reports_an_invalid_snapshot()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Transport.SnapshotFailure = new(SyncErrorCodes.SnapshotInvalid, "快照不可用。");

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.SnapshotInvalid, result.Error!.Code);
        Assert.Equal(0, fixture.Store.CommitCalls);
    }

    [Fact]
    public async Task Download_rejects_a_backup_whose_task_payload_cannot_be_read()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        using var badPayload = JsonDocument.Parse("\"not-a-task\"");
        fixture.Transport.Snapshot = Snapshot("5", "2",
            new SyncAuthoritative("task", TaskId.ToString("D"), 1, false, badPayload.RootElement.Clone(), [], 1));

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.SnapshotInvalid, result.Error!.Code);
        Assert.Empty(fixture.Store.Records);
        Assert.Equal(0, fixture.Store.CommitCalls);
    }

    [Fact]
    public async Task Download_reports_a_task_import_failure_and_leaves_the_restore_state_empty()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.FailCommit = true;
        fixture.Transport.Snapshot = Snapshot("5", "2", Item(MakeTask(TaskId, "远端任务")));

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(0, fixture.Store.CommitCalls);
        Assert.Empty(fixture.Store.Records);
    }

    [Fact]
    public async Task Upload_command_carries_the_pending_payload_verbatim()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        var task = MakeTask(TaskId, "带附件的任务", 4);
        fixture.Store.AddTask(task);

        var result = await fixture.Api.UploadTasksAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var command = Assert.Single(fixture.Transport.Commands);
        Assert.Equal("task." + TaskId, command.Key);
        Assert.Equal("带附件的任务", command.Payload!.Value.GetProperty("title").GetString());
        Assert.Equal(4, command.ClientRevision);
    }

    [Fact]
    public async Task Upload_reports_a_remote_failure_and_keeps_the_outbox()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.AddTask(MakeTask(TaskId));
        fixture.Transport.CommandFailure = new(SyncErrorCodes.NetworkUnavailable, "连接中断");

        var result = await fixture.Api.UploadTasksAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.NetworkUnavailable, result.Error!.Code);
        Assert.Single(fixture.Store.Pending);
    }

    [Fact]
    public async Task Upload_failure_does_not_clear_outbox_when_attachments_are_disabled()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.AddTask(MakeTask(TaskId));
        fixture.Settings.Values["sync.includeAttachments"] = false;
        fixture.Transport.CommandFailure = new(SyncErrorCodes.NetworkUnavailable, "连接中断");

        var result = await fixture.Api.UploadTasksAsync();

        Assert.False(result.IsSuccess);
        Assert.Single(fixture.Store.Pending);
    }

    [Fact]
    public async Task Download_restores_snapshot_attachments()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        var attachment = new SyncAttachmentRef("att-1", TaskId.ToString("D"), "photo.bin", 12, "abc", "2026-01-01T00:00:00Z", false, 1);
        fixture.Transport.Snapshot = Snapshot("5", "2", Item(MakeTask(TaskId), [attachment]));

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var record = Assert.Single(fixture.Store.Records);
        var restored = Assert.Single(record.Attachments);
        Assert.Equal("photo.bin", restored.FileName);
        Assert.Equal("abc", restored.Sha256);
    }

    [Fact]
    public async Task Download_restores_multiple_attachments()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        var first = new SyncAttachmentRef("att-1", TaskId.ToString("D"), "a.bin", 1, "a", "2026-01-01T00:00:00Z", false, 1);
        var second = new SyncAttachmentRef("att-2", TaskId.ToString("D"), "b.bin", 2, "b", "2026-01-01T00:00:01Z", false, 1);
        fixture.Transport.Snapshot = Snapshot("5", "2", Item(MakeTask(TaskId), [first, second]));

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, Assert.Single(fixture.Store.Records).Attachments.Count);
    }

    [Fact]
    public async Task Download_abandons_before_touching_local_data_when_the_snapshot_cannot_be_read()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.AddTask(MakeTask(OtherId, "本地任务"));
        fixture.Transport.SnapshotFailure = new(SyncErrorCodes.NetworkUnavailable, "下载失败。");

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("本地任务", Assert.Single(fixture.Store.Records).Task.Title);
        Assert.Single(fixture.Store.Pending);
        Assert.Equal(0, fixture.Store.CommitCalls);
    }

    [Fact]
    public async Task Download_reports_the_attachment_count_from_the_snapshot()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Transport.Snapshot = new SyncSnapshot(
            "snap-1", 1, "epoch", "5", "2", [Item(MakeTask(TaskId))],
            [new("att-1", TaskId.ToString("D"), "a.bin", 1, "a", "2026-01-01T00:00:00Z", false, 1),
             new("att-2", TaskId.ToString("D"), "b.bin", 2, "b", "2026-01-01T00:00:01Z", false, 1)]);

        var result = await fixture.Api.DownloadAndReplaceAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, result.Value.AttachmentCount);
    }

    // ── WIN-SYNC P1-d：增量拉取不得复活本地已删除（墓碑）的任务 ──
    [Fact]
    public async Task Pull_cannot_revive_a_locally_deleted_task_with_an_older_live_change()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        // 本地墓碑：任务已删除，服务端版本停在 5。
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        // 增量页带回同一任务的旧版本存活变更（revision 4 < 墓碑 5）。
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "旧版本任务", 4))], 6, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 变更被丢弃：任务仍为墓碑，未被复活。
        var record = Assert.Single(fixture.Store.Records);
        Assert.True(record.Deleted);
        Assert.Equal(5, record.ServerRevision);
        Assert.Equal(0, result.Value.Pulled);
        // 丢弃不阻塞游标：整页游标照常落盘。
        Assert.Equal(6, fixture.Store.Cursor);
    }

    // ── N40：跨设备撤销删除（undelete）按服务端 revision 收敛 ──
    [Fact]
    public async Task Pull_applies_a_newer_live_change_over_a_local_tombstone()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        // 本地墓碑：任务已删除，服务端版本停在 5。
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        // 另一台设备撤销删除产生存活变更 revision 6 > 墓碑 5。
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "撤销删除后的任务", 6))], 6, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 新版本存活记录放行：本地由墓碑变回存活，字段取新记录。
        var record = Assert.Single(fixture.Store.Records);
        Assert.False(record.Deleted);
        Assert.Equal(6, record.ServerRevision);
        Assert.Equal("撤销删除后的任务", record.Task.Title);
        Assert.Equal(1, result.Value.Pulled);
        // 游标照常推进。
        Assert.Equal(6, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Pull_applies_a_later_higher_revision_delete_after_an_undelete()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "撤销删除后的任务", 6))], 6, false, 0, "epoch");
        Assert.True((await fixture.Api.SynchronizeAsync()).IsSuccess);
        Assert.False(Assert.Single(fixture.Store.Records).Deleted);

        // 撤销删除之后又出现更高 revision 的删除：仍然落回墓碑，不因上一轮放行而免疫。
        fixture.Transport.PullPage = new(
            [new SyncAuthoritative("task", TaskId.ToString("D"), 7, true, null, [], 7)], 7, false, 0, "epoch");
        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Empty(fixture.Store.Records);
        Assert.Equal(1, result.Value.Pulled);
        Assert.Equal(7, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Pull_keeps_the_tombstone_when_the_live_change_has_the_same_revision()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        // 同 revision 的存活记录不是跨设备撤销删除，保守丢弃。
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "同版本任务", 5))], 6, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var record = Assert.Single(fixture.Store.Records);
        Assert.True(record.Deleted);
        Assert.Equal(5, record.ServerRevision);
        Assert.Equal(0, result.Value.Pulled);
        Assert.Equal(6, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Pull_keeps_the_tombstone_when_the_local_tombstone_revision_is_unknown()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        // 墓碑 revision 未知（0）：无法判定新旧，保守丢弃任何存活记录。
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 1), true, 0, null, []));
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "存活任务", 1))], 6, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var record = Assert.Single(fixture.Store.Records);
        Assert.True(record.Deleted);
        Assert.Equal(0, record.ServerRevision);
        Assert.Equal(0, result.Value.Pulled);
        Assert.Equal(6, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Pull_skips_the_tombstone_guard_for_a_key_with_a_pending_outbox_item()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        fixture.Store.Pending.Add(new("op-pending", SyncItemKinds.Task, "task." + TaskId,
            Payload(MakeTask(TaskId, "待发任务", 5)).GetRawText(), null, 0, DateTimeOffset.UnixEpoch));
        // 待发键不走墓碑守卫：服务端产生严格新于墓碑的存活版本（rev6 > 墓碑 rev5），守卫不再拦截，
        // 记录原样交给 store。FakeSyncStore 不建模 tasks 行重建/墓碑保留/sync_conflicts，真实冲突语义
        // （保留本地待发编辑、只记一条冲突、保留 outbox）由 Mosaic.Storage.Sqlite.Tests 的
        // Incremental_live_change_with_pending_edit_records_conflict_and_keeps_local 固化；这里只断言守卫放行。
        fixture.Transport.PullPage = new([Item(MakeTask(TaskId, "撤销删除后的任务", 6))], 6, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 守卫放行：记录被计入本页拉取条数（被过滤时为 0），游标照常推进。
        Assert.Equal(1, result.Value.Pulled);
        Assert.Equal(6, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Pull_uses_the_highest_server_revision_when_a_page_repeats_a_key()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Store.Epoch = "epoch";
        fixture.Store.Records.Add(new(MakeTask(TaskId, "已删除任务", 5), true, 5, null, []));
        // 同页同 key 两条：删除 rev=6 与更晚的存活 rev=7。按 revision 升序/最高者收敛，
        // 最终结果取服务端最高 revision，不因页内顺序回退。
        fixture.Transport.PullPage = new(
            [new SyncAuthoritative("task", TaskId.ToString("D"), 7, false, Payload(MakeTask(TaskId, "撤销删除后的任务", 7)), [], 7),
             new SyncAuthoritative("task", TaskId.ToString("D"), 6, true, null, [], 6)],
            7, false, 0, "epoch");

        var result = await fixture.Api.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var record = Assert.Single(fixture.Store.Records);
        Assert.False(record.Deleted);
        Assert.Equal(7, record.ServerRevision);
        Assert.Equal("撤销删除后的任务", record.Task.Title);
        Assert.Equal(1, result.Value.Pulled);
        Assert.Equal(7, fixture.Store.Cursor);
    }

    [Fact]
    public async Task Signing_out_is_reflected_in_sync_state_and_notifies_listeners()
    {
        var fixture = await new Fixture().StartAsync();
        fixture.Transport.Snapshot = Snapshot("5", "2", Item(MakeTask(TaskId)));
        Assert.True((await fixture.Api.RefreshLatestAsync()).IsSuccess);
        Assert.NotNull(fixture.Api.State.LatestSnapshot);
        var notified = 0;
        fixture.Api.StateChanged += (_, _) => notified++;

        fixture.Auth.State = AuthState.SignedOut(new Uri("https://sync.example.com/"));
        fixture.Auth.Raise();

        Assert.Null(fixture.Api.State.LatestSnapshot);
        Assert.True(notified > 0);
    }

    [Fact]
    public async Task Stopping_the_module_unregisters_its_setting_source_and_blocks_calls()
    {
        var fixture = await new Fixture().StartAsync();
        Assert.NotEmpty(fixture.Settings.Sources);

        await fixture.Module!.StopAsync();

        Assert.Empty(fixture.Settings.Sources);
        var call = await fixture.Api.UploadTasksAsync();
        Assert.False(call.IsSuccess);
        Assert.Equal(ErrorCodes.CapabilityUnavailable, call.Error!.Code);
    }
}
