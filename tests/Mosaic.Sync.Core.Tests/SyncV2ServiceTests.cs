using System.Reflection;
using System.Text.Json;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Sync.Core;
using Mosaic.Sync.Core.Internal;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Sync.Core.Tests;

public sealed class SyncV2ServiceTests
{
    private static readonly Guid Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static TaskItemDto MakeTask(long revision = 1) => MakeTask(Id, "离线任务", revision);
    private static TaskItemDto MakeTask(Guid id, string title, long revision) =>
        new(id, title, "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, revision);
    [Fact]
    public async Task Outdated_client_is_blocked_with_an_explicit_update_requirement()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { MinClientProtocol = 3 };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.ClientUpdateRequired, result.Error!.Code);
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task Migration_required_archives_imports_and_retries_before_pull()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { MigrationRequiredOnce = true };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:archive:import:push:pull", string.Join(':', transport.Calls));
        Assert.Equal("archive-1", transport.ArchiveId);
        Assert.Empty((await store.Pending()).Value);
    }
    [Fact]
    public async Task Network_failure_retains_durable_outbox_and_does_not_pull()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { Offline = true };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.False(result.IsSuccess);
        Assert.Single((await store.Pending()).Value);
        Assert.Equal(0, transport.Pulls);
        Assert.Equal("SYNC_NETWORK", (await service.GetStatusAsync()).Value.LastError);
    }
    [Fact]
    public async Task Push_precedes_pull_and_committed_revision_is_applied()
    {
        var store = new Store(); await store.AddAsync(); var transport = new Transport();
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal("push:pull", string.Join(':', transport.Calls));
        Assert.Equal(1, store.Revision);
    }
    [Fact]
    public async Task Late_older_receipt_does_not_clear_newer_edit()
    {
        var store = new Store(); await store.AddAsync(2);
        var transport = new Transport { BeforeReceipt = () => store.AddPending(3) };
        var service = Create(store, transport);
        var result = await service.UploadTasksAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("op-3", Assert.Single((await store.Pending()).Value).OperationId);
        Assert.Equal(2, Assert.Single(transport.Commands).ClientRevision);

        transport.BeforeReceipt = null;
        var next = await service.UploadTasksAsync();
        Assert.True(next.IsSuccess, next.Error?.Message);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(3, transport.Commands[1].ClientRevision);
        Assert.Equal(1, transport.Commands[1].BaseServerRevision);
    }
    [Fact]
    public async Task First_launch_unpushed_task_survives_pull_and_records_conflict()
    {
        var store = new Store { ProtectPending = true }; await store.AddAsync();
        var transport = new Transport { Outcome = "conflict" };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.Value.Conflicts);
        Assert.Single((await store.Pending()).Value);
        Assert.Equal(1, store.ConflictCount);
    }
    [Fact]
    public async Task Download_accepts_canonical_bare_guid_snapshot_keys()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        var transport = new Transport { Snapshot = new SyncSnapshot("s", 1, "epoch", "0", "0", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [], 1)], []) };
        var service = Create(store, transport);
        var result = await service.DownloadAndReplaceAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Fact]
    public async Task Download_tolerates_attachment_with_empty_added_at_utc()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        var transport = new Transport { Snapshot = new SyncSnapshot("s", 1, "epoch", "0", "0", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [new SyncAttachmentRef("att-1", Id.ToString("D"), "photo.bin", 12, "abc", "", false, 1)], 1)], []) };
        var service = Create(store, transport);
        var result = await service.DownloadAndReplaceAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        var replaced = Assert.Single(store.Replaced);
        var attachment = Assert.Single(replaced.Attachments);
        Assert.Equal(DateTimeOffset.UnixEpoch, attachment.AddedAtUtc);
    }

    [Fact]
    public async Task Cursor_invalid_restores_snapshot_without_dropping_local_data()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"远端任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        var transport = new Transport
        {
            PullError = new("sync.cursor_invalid", "游标失效"),
            Snapshot = new SyncSnapshot("s", 1, "epoch", "5", "2", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [], 1)], []),
        };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, result.Value.Pulled);
        Assert.Equal("pull:snapshot", string.Join(':', transport.Calls));
        // 重建必须落库服务端快照游标，而不是硬编码 0；否则 floor>0 的账户下一次 pull 仍会 409。
        Assert.Equal(1, store.ReplaceCalls);
        Assert.Equal(5, store.LastReplaceCursor);
        Assert.Equal(5, store.Cursor);
    }

    [Fact]
    public async Task Floor_account_second_pull_uses_rebuilt_snapshot_cursor()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"远端任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        var transport = new Transport
        {
            PullError = new("sync.cursor_invalid", "游标失效"),
            Snapshot = new SyncSnapshot("s", 1, "epoch", "5", "2", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [], 1)], []),
        };
        var service = Create(store, transport);
        Assert.True((await service.SynchronizeAsync()).IsSuccess);
        Assert.Equal(5, store.Cursor);

        // 第二轮 pull 必须从重建后的快照游标 5 开始，而不是 0。
        transport.PullError = null; transport.Calls.Clear();
        Assert.True((await service.SynchronizeAsync()).IsSuccess);
        Assert.Equal("5", transport.LastPullAfter);
        Assert.Equal("pull", string.Join(':', transport.Calls));
    }

    [Fact]
    public async Task Cursor_reset_alias_rebuilds_snapshot_for_old_servers()
    {
        var store = new Store();
        var transport = new Transport { PullError = new("sync.cursor_reset", "旧码") };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("pull:snapshot", string.Join(':', transport.Calls));
    }

    [Fact]
    public async Task Cursor_invalid_with_pending_operations_rebuilds_snapshot_and_keeps_outbox()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"远端任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":2,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        await store.AddAsync();
        // 推送返回冲突而不是失败：待发项必须留到 pull 阶段，真正覆盖 410/游标失效 → 重建快照路径。
        var transport = new Transport
        {
            Outcome = "conflict",
            PullError = new("sync.cursor_invalid", "游标失效"),
            Snapshot = new SyncSnapshot("s", 1, "epoch", "5", "2", [new("task", Id.ToString("D"), 2, false, payload.RootElement, [], 2)], []),
        };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:pull:snapshot", string.Join(':', transport.Calls));
        Assert.Single((await store.Pending()).Value);
        Assert.Equal(1, store.ReplaceCalls);
        Assert.Equal(5, store.LastReplaceCursor);
        Assert.Equal(5, store.Cursor);
        Assert.Equal(1, result.Value.Conflicts);
    }

    [Fact]
    public async Task Restore_keeps_local_only_pending_task_and_next_upload_clears_outbox()
    {
        var localId = Guid.NewGuid();
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"远端任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store();
        await store.AddAsync(localId, "本机待发");
        var transport = new Transport
        {
            Snapshot = new SyncSnapshot("s", 1, "epoch", "7", "2", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [], 1)], []),
        };
        var service = Create(store, transport);
        var restore = await service.DownloadAndReplaceAsync();
        Assert.True(restore.IsSuccess, restore.Error?.Message);
        var restored = (await store.ListItemsAsync()).Value;
        Assert.Contains(restored, record => record.Task.Id == localId && record.Task.Title == "本机待发");
        Assert.Contains(restored, record => record.Task.Id == Id);
        Assert.Single((await store.Pending()).Value);

        var upload = await service.UploadTasksAsync();
        Assert.True(upload.IsSuccess, upload.Error?.Message);
        Assert.Equal(1, upload.Value.Pushed);
        Assert.Empty((await store.Pending()).Value);
        Assert.Contains((await store.ListItemsAsync()).Value, record => record.Task.Id == localId);
    }

    [Fact]
    public async Task Orphan_outbox_entry_is_quarantined_and_next_round_pulls_normally()
    {
        var store = new Store();
        await store.AddAsync();
        store.DropProjection();
        var transport = new Transport();
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.True(result.IsSuccess, result.Error?.Message);
        // 孤儿项在上传阶段被隔离，命令不会发送；本轮继续 pull，后续轮次照常。
        Assert.Equal("pull", string.Join(':', transport.Calls));
        Assert.Empty((await store.Pending()).Value);
        Assert.Single(store.Quarantined);
        Assert.Equal(1, store.ConflictCount);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);

        transport.Calls.Clear();
        var next = await service.SynchronizeAsync();
        Assert.True(next.IsSuccess, next.Error?.Message);
        Assert.Equal("pull", string.Join(':', transport.Calls));
        Assert.Equal(0, next.Value.Pushed);
    }

    [Fact]
    public async Task Negative_snapshot_cursor_is_rejected_as_invalid()
    {
        var store = new Store();
        var transport = new Transport { Snapshot = new SyncSnapshot("s", 1, "epoch", "-1", "0", [], []) };
        var service = Create(store, transport);
        var result = await service.DownloadAndReplaceAsync();
        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.SnapshotInvalid, result.Error!.Code);
        Assert.Equal(0, store.ReplaceCalls);
    }

    [Fact]
    public void Golden_request_digest_matches_contract()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var command = new SyncCommand(2, "desktop-a", "task", "task." + Id, payload.RootElement, false, 0, 1, "00000000000040008000000000000001", "00000000000040008000000000000001", null, []);
        var digest = SyncCanonicalJson.Hash(command);
        Assert.Equal(64, digest.Length);
        Assert.Equal(digest, SyncCanonicalJson.Hash(command with { }));
    }
    // ── 契约1：未知在途恢复 ────────────────────────────────────────────────
    [Fact]
    public async Task Unknown_in_flight_command_is_confirmed_by_its_receipt_without_resending()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 1, ReceiptPresent = true };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:receipt:pull", string.Join(':', transport.Calls));
        Assert.Single(transport.Commands);
        // 回执摘要与本地命令哈希一致 → 按已提交处理，回执的 serverRevision 落到本地。
        Assert.Equal(5, store.Revision);
        Assert.Empty((await store.Pending()).Value);
    }

    [Fact]
    public async Task Unknown_in_flight_command_without_receipt_is_resent_once_with_the_same_operation()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 1, ReceiptPresent = false };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:receipt:push:pull", string.Join(':', transport.Calls));
        Assert.Equal(2, transport.Commands.Count);
        Assert.Equal(transport.Commands[0].ClientOperationId, transport.Commands[1].ClientOperationId);
        Assert.Empty((await store.Pending()).Value);
    }

    [Fact]
    public async Task A_second_unknown_outcome_keeps_the_outbox_entry_and_never_resends_again()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 2, ReceiptPresent = false };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.NetworkUnavailable, result.Error!.Code);
        Assert.Equal("push:receipt:push", string.Join(':', transport.Calls));
        Assert.Single((await store.Pending()).Value);
    }

    [Theory]
    [InlineData(SyncErrorCodes.RequestTimeout)]
    [InlineData(SyncErrorCodes.ServerUnavailable)]
    public async Task Timeout_and_server_errors_are_reconciled_as_unknown_outcomes(string code)
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 1, UnknownError = new(code, "unknown"), ReceiptPresent = true };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:receipt:pull", string.Join(':', transport.Calls));
        Assert.Equal(5, store.Revision);
    }

    [Fact]
    public async Task Receipt_with_a_different_digest_becomes_a_stored_conflict_and_stops_the_key()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 1, ReceiptPresent = true, ReceiptDigestMismatch = true };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:receipt:pull", string.Join(':', transport.Calls));
        Assert.Single(transport.Commands);
        var quarantined = Assert.Single(store.Quarantined);
        Assert.Equal(transport.Commands[0].ClientOperationId, quarantined.OperationId);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
        // 第二轮不再为该键重发。
        transport.Calls.Clear();
        Assert.True((await service.SynchronizeAsync()).IsSuccess);
        Assert.Equal("pull", string.Join(':', transport.Calls));
    }

    // ── 契约1（R3 回归）：回执 ackCursor 只作已提交证据，不推进本地 pull 游标 ──
    [Fact]
    public async Task Confirmed_receipt_does_not_advance_the_local_pull_cursor()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { UnknownFailures = 1, ReceiptPresent = true, AckCursor = "42" };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 未重发：push 结果未知 → 回执确认，命令只发一次。
        Assert.Equal("push:receipt:pull", string.Join(':', transport.Calls));
        Assert.Equal(5, store.Revision);
        // ackCursor 是账号级全局游标，推进本地游标会跳过其他设备尚未拉取的增量；
        // 本地游标只由 pull 与快照恢复推进，回执确认后仍从原游标 0 起拉。
        Assert.Equal("0", transport.LastPullAfter);
        Assert.Equal(0, store.Cursor);
    }

    [Fact]
    public async Task Pull_after_a_confirmed_push_still_returns_the_change_another_device_wrote_before_it()
    {
        var otherId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        using var payload = JsonDocument.Parse("{\"id\":\"" + otherId + "\",\"title\":\"他设备任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":2,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            UnknownFailures = 1,
            ReceiptPresent = true,
            // 服务端在本次 push 之前已提交另一设备的变更（全局游标 2），push 回执的 ackCursor 到 3。
            AckCursor = "3",
            PullItems = [new("task", otherId.ToString("D"), 2, false, payload.RootElement, [], 2)],
            PullNextCursor = 3,
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:receipt:pull", string.Join(':', transport.Calls));
        // 推送已按回执确认，但 pull 仍从 push 前的原游标 0 发起，而不是回执里的 3；
        // 因此 push 之前写入的增量没有被跳过，并已应用到本地。
        Assert.Equal("0", transport.LastPullAfter);
        Assert.Equal(1, result.Value.Pulled);
        var applied = Assert.Single(store.Applied);
        Assert.Equal(otherId, applied.Task.Id);
        Assert.Equal(2, applied.ServerRevision);
        Assert.Equal(3, store.Cursor);
    }

    [Fact]
    public async Task Pull_reads_attachment_metadata_from_the_task_payload()
    {
        var taskId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var first = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var second = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var sha = new string('a', 64);
        var payload = JsonSerializer.SerializeToElement(new
        {
            id = taskId, title = "对端任务", notes = "", isCompleted = false,
            createdAtUtc = "2025-01-01T00:00:00Z", updatedAtUtc = "2025-01-01T00:00:00Z", revision = 3,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments = new[]
            {
                new { id = first, taskId, fileName = "phone.txt", sizeBytes = 4, sha256 = sha, addedAtUtc = "2025-01-01T00:00:00Z" },
                new { id = second, taskId, fileName = "desk.txt", sizeBytes = 2, sha256 = sha, addedAtUtc = "2025-01-02T00:00:00Z" },
            },
        }, SyncCanonicalJson.Options);
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            // 增量拉取页：SyncAuthoritative 不携带独立 attachments 字段，清单只在任务载荷里；
            // 同页的 kind=attachment 变更携带附件真实 server_revision（此处 second 为 4）。
            PullItems =
            [
                new("attachment", second.ToString("D"), 4, false, null, null!, 4),
                new("task", "task." + taskId, 3, false, payload, null!, 3),
            ],
            PullNextCursor = 1,
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var applied = Assert.Single(store.Applied);
        Assert.True(applied.AttachmentsAuthoritative);
        Assert.Equal(new[] { first, second }, applied.Attachments.Select(item => Guid.Parse(item.Id)).ToArray());
        Assert.All(applied.Attachments, item => Assert.Equal("", item.StoredPath));
        // 载荷未带 serverRevision 且同页无变更的 first 版本未知记 0（新行），绝不用任务版本 3 冒充。
        Assert.Equal(0, applied.Attachments.Single(item => Guid.Parse(item.Id) == first).ServerRevision);
        Assert.Equal(4, applied.Attachments.Single(item => Guid.Parse(item.Id) == second).ServerRevision);
    }

    [Fact]
    public async Task Malformed_payload_attachment_marks_non_authoritative_without_failing_the_page()
    {
        var taskId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var payload = JsonSerializer.SerializeToElement(new
        {
            id = taskId, title = "畸形附件", notes = "", isCompleted = false,
            createdAtUtc = "2025-01-01T00:00:00Z", updatedAtUtc = "2025-01-01T00:00:00Z", revision = 2,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments = new[] { new { id = "not-a-guid", fileName = "broken.txt" } },
        }, SyncCanonicalJson.Options);
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            PullItems = [new("task", "task." + taskId, 2, false, payload, null!, 2)],
            PullNextCursor = 1,
        };

        var result = await Create(store, transport).SynchronizeAsync();

        // 畸形元素只让该记录退化为非权威清单，不抛 SYNC_SNAPSHOT_INVALID、不阻断整页。
        Assert.True(result.IsSuccess, result.Error?.Message);
        var applied = Assert.Single(store.Applied);
        Assert.False(applied.AttachmentsAuthoritative);
        Assert.Empty(applied.Attachments);
    }

    [Fact]
    public async Task Push_sends_tombstone_with_projected_real_revision_and_fake_server_accepts()
    {
        var store = new Store(); await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('d', 64);
        // 本地投影来自更早的拉取：附件真实 rev2，任务之后推进到 rev3。
        store.SetAttachments(Id, [new TaskSyncAttachment(attachmentId.ToString("D"), "old.txt", "", 5, DateTimeOffset.UnixEpoch, sha, true, 2)]);
        var transport = new Transport
        {
            AttachmentManifest = new([new(attachmentId.ToString("D"), Id.ToString("D"), "old.txt", 5, sha, DateTimeOffset.UnixEpoch)], 5, 4096, 4096),
            AttachmentRevisions = new() { [attachmentId.ToString("D")] = 2 },
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var change = Assert.Single(Assert.Single(transport.Commands).Attachments);
        Assert.True(change.Deleted);
        Assert.Equal(2, change.BaseServerRevision);
    }

    [Fact]
    public async Task Pull_without_attachment_metadata_marks_the_record_non_authoritative()
    {
        var taskId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var payload = JsonSerializer.SerializeToElement(new
        {
            id = taskId, title = "历史任务", notes = "", isCompleted = false,
            createdAtUtc = "2025-01-01T00:00:00Z", updatedAtUtc = "2025-01-01T00:00:00Z", revision = 2,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            PullItems = [new("task", "task." + taskId, 2, false, payload, null!, 2)],
            PullNextCursor = 1,
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var applied = Assert.Single(store.Applied);
        Assert.False(applied.AttachmentsAuthoritative);
        Assert.Empty(applied.Attachments);
    }

    // ── 契约2：快照恢复写库前校验 ──────────────────────────────────────────
    [Fact]
    public async Task Restore_rejects_a_snapshot_without_an_id_before_touching_local_data()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { Snapshot = new("", 1, "epoch", "0", "0", [], []) };
        var service = Create(store, transport);

        var result = await service.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("sync.snapshot_invalid", result.Error!.Code);
        Assert.Empty(store.Replaced);
        Assert.Single((await store.ListItemsAsync()).Value);
    }

    [Fact]
    public async Task Restore_rejects_a_snapshot_from_another_epoch_before_touching_local_data()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport { Snapshot = new("s", 1, "other-epoch", "0", "0", [], []) };
        var service = Create(store, transport);

        var result = await service.DownloadAndReplaceAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("sync.snapshot_invalid", result.Error!.Code);
        Assert.Empty(store.Replaced);
        Assert.Single((await store.ListItemsAsync()).Value);
    }

    [Fact]
    public async Task Restore_rejects_items_whose_kind_key_or_payload_cannot_be_used()
    {
        const string body = "{\"id\":\"%ID%\",\"title\":\"任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}";
        using var valid = JsonDocument.Parse(body.Replace("%ID%", Id.ToString()));
        using var otherId = JsonDocument.Parse(body.Replace("%ID%", Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc").ToString()));
        using var noRevision = JsonDocument.Parse(body.Replace("\"revision\":1", "\"revision\":\"x\"").Replace("%ID%", Id.ToString()));
        var items = new SyncAuthoritative[]
        {
            new("setting", "setting.theme", 1, false, valid.RootElement, [], 1),
            new("task", "task.not-a-guid", 1, false, valid.RootElement, [], 1),
            new("task", Id.ToString("D"), 1, false, otherId.RootElement, [], 1),
            new("task", Id.ToString("D"), 1, false, noRevision.RootElement, [], 1),
        };
        foreach (var item in items)
        {
            var store = new Store(); await store.AddAsync();
            var transport = new Transport { Snapshot = new("s", 1, "epoch", "0", "0", [item], []) };
            var service = Create(store, transport);

            var result = await service.DownloadAndReplaceAsync();

            Assert.False(result.IsSuccess, item.Key);
            Assert.Equal("sync.snapshot_invalid", result.Error!.Code);
            Assert.Empty(store.Replaced);
            Assert.Single((await store.ListItemsAsync()).Value);
        }
    }

    [Fact]
    public async Task Restore_stages_snapshot_attachments_and_keeps_pending_outbox_entries()
    {
        using var payload = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var attachment = new SyncAttachmentRef("att-1", Id.ToString("D"), "photo.bin", 12, "abc", "2025-01-01T00:00:00.0000000Z", false, 1);
        var transport = new Transport { Snapshot = new("s", 1, "epoch", "0", "0", [new("task", Id.ToString("D"), 1, false, payload.RootElement, [attachment], 1)], []) };
        var service = Create(store, transport);

        var result = await service.DownloadAndReplaceAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var staged = Assert.Single(store.Replaced);
        var stagedAttachment = Assert.Single(staged.Attachments);
        Assert.Equal("att-1", stagedAttachment.Id);
        Assert.Equal("photo.bin", stagedAttachment.FileName);
        // 仍处于待上传状态的 outbox 项保持不变。
        Assert.Single((await store.Pending()).Value);
    }

    // ── 契约3：迁移冲突可见 ────────────────────────────────────────────────
    [Fact]
    public async Task Pending_migration_conflicts_are_written_to_the_local_conflict_table()
    {
        using var intent = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"legacy\"}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            MigrationRequiredOnce = true,
            ImportConflicts = 1,
            MigrationConflicts = [new SyncMigrationConflict("task", "task." + Id, 3, null, "legacy", "archive-1", "conflict-1", intent.RootElement.Clone(), 2)],
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:archive:import:migration-conflicts:push:pull", string.Join(':', transport.Calls));
        var conflict = Assert.Single(store.Quarantined);
        Assert.Equal("migration-conflict:conflict-1", conflict.OperationId);
        Assert.Equal("task." + Id, conflict.Key);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
        // 迁移冲突落表不会删掉真实待发项：该命令随后重发成功，队列清空。
        Assert.Empty((await store.Pending()).Value);
    }

    // ── N19：基准失效/迁移冲突走可恢复路径，不再整轮 Failed 跳过 pull ──────────────
    [Fact]
    public async Task Epoch_floor_mismatch_rebuilds_the_snapshot_and_retries_the_push_once()
    {
        using var serverTask = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"离线任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            Snapshot = new("s2", 1, "epoch", "7", "2", [new("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2)], []),
            CommandErrors = new(new[] { new OperationError("sync.epoch_floor_mismatch", "本地基准版本已失效，请拉取后重建。") }),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 命中后必须重建快照并按新基线重发一次，随后照常 pull——不能整轮 Failed 且跳过 pull。
        Assert.Equal("push:snapshot:push:pull", string.Join(':', transport.Calls));
        Assert.Equal(2, transport.Commands.Count);
        Assert.Equal(0, transport.Commands[0].BaseServerRevision);
        Assert.Equal(2, transport.Commands[1].BaseServerRevision);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Equal(1, store.ReplaceCalls);
        Assert.Equal(7, store.Cursor);
        Assert.Equal("7", transport.LastPullAfter);
        Assert.Empty((await store.Pending()).Value);
        Assert.Empty(store.Quarantined);
    }

    [Fact]
    public async Task Epoch_floor_mismatch_after_one_recovery_becomes_a_visible_stop_and_the_round_still_pulls()
    {
        using var serverTask = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"离线任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            Snapshot = new("s2", 1, "epoch", "7", "2", [new("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2)], []),
            CommandErrors = new(new[]
            {
                new OperationError("sync.epoch_floor_mismatch", "本地基准版本已失效，请拉取后重建。"),
                new OperationError("sync.epoch_floor_mismatch", "重建后基准仍然失效。"),
            }),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 恢复一次仍失效：转可见终止冲突并继续 pull，而不是每轮重复重建或整轮 Failed。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:snapshot:push:pull", string.Join(':', transport.Calls));
        Assert.Equal(0, result.Value.Pushed);
        Assert.Single(store.Quarantined);
        Assert.Contains("sync.epoch_floor_mismatch", Assert.Single(store.QuarantineReasons));
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    [Fact]
    public async Task Epoch_floor_mismatch_recovery_failure_is_retryable_and_visible_while_the_round_still_pulls()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            SnapshotError = new(SyncErrorCodes.NetworkUnavailable, "重建快照时网络中断。"),
            CommandErrors = new(new[] { new OperationError("sync.epoch_floor_mismatch", "本地基准版本已失效，请拉取后重建。") }),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 恢复动作失败：保留队列项并按退避重试，pull 照常执行，错误在状态与摘要里可见。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:snapshot:pull", string.Join(':', transport.Calls));
        Assert.Equal(0, result.Value.Pushed);
        Assert.Single((await store.Pending()).Value);
        var attempt = Assert.Single(store.RetryAttempts);
        Assert.Equal(1, attempt.Attempts);
        Assert.Equal(SyncErrorCodes.NetworkUnavailable, (await service.GetStatusAsync()).Value.LastError);
        Assert.StartsWith(SyncErrorCodes.NetworkUnavailable, result.Value.Detail);
    }

    [Fact]
    public async Task Migration_conflict_records_the_conflict_list_and_stops_only_that_key()
    {
        using var intent = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"离线任务\"}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            MigrationConflicts = [new SyncMigrationConflict("task", "task." + Id, 3, null, "legacy", "archive-1", "conflict-1", intent.RootElement.Clone(), 2)],
            CommandErrors = new(new[] { new OperationError("sync.migration_conflict", "该键仍是待确认的迁移候选。") }),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 先按既有迁移能力拉取冲突列表写入本地，再把该键转为可见终止冲突并继续 pull。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:migration-conflicts:pull", string.Join(':', transport.Calls));
        Assert.Equal(0, result.Value.Pushed);
        Assert.Equal(2, store.Quarantined.Count);
        Assert.Contains(store.Quarantined, item => item.OperationId == "migration-conflict:conflict-1");
        Assert.Contains("sync.migration_conflict", store.QuarantineReasons.Last());
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(2, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    // ── WIN-SYNC P1-a：409 sync.conflict 落表（epoch/期望/实际）并按 N19 的重建路径收敛，不再只计数 ──
    [Fact]
    public async Task Sync_conflict_records_epoch_expected_actual_and_converges_after_one_rebuild()
    {
        using var serverTask = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"离线任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            CommandErrors = new(new[] { new OperationError("sync.conflict", "同步冲突。") }),
            // 服务端当前项：该键已推进到 revision 2。
            ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
                new SyncAuthoritative("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2), "epoch")),
            Snapshot = new("s2", 1, "epoch", "7", "2", [new("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2)], []),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 先落可诊断冲突行（不消费队列项），再重建快照并按新基准重发一次；随后照常 pull。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:snapshot:push:pull", string.Join(':', transport.Calls));
        var recorded = Assert.Single(store.Quarantined);
        Assert.Equal("sync-conflict:" + transport.Commands[0].ClientOperationId, recorded.OperationId);
        Assert.Equal("task." + Id, recorded.Key);
        var reason = Assert.Single(store.QuarantineReasons);
        Assert.Contains("期望基准 0", reason);
        Assert.Contains("服务端当前 2", reason);
        Assert.Contains("epoch", reason);
        // 重发使用重建后的服务端基线；队列项被正常消费。
        Assert.Equal(2, transport.Commands.Count);
        Assert.Equal(0, transport.Commands[0].BaseServerRevision);
        Assert.Equal(2, transport.Commands[1].BaseServerRevision);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal("7", transport.LastPullAfter);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);

        // 第二轮不再重发原命令：队列已清空，只剩 pull。
        transport.Calls.Clear();
        Assert.True((await service.SynchronizeAsync()).IsSuccess);
        Assert.Equal("pull", string.Join(':', transport.Calls));
    }

    [Fact]
    public async Task Sync_conflict_persisting_after_the_rebuild_becomes_terminal_and_the_round_still_pulls()
    {
        using var serverTask = JsonDocument.Parse("{\"id\":\"" + Id + "\",\"title\":\"离线任务\",\"notes\":\"\",\"isCompleted\":false,\"createdAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"updatedAtUtc\":\"2025-01-01T00:00:00.0000000Z\",\"revision\":1,\"completedAtUtc\":null,\"archivedAtUtc\":null,\"restoredAtUtc\":null}");
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            CommandErrors = new(new[] { new OperationError("sync.conflict", "同步冲突。"), new OperationError("sync.conflict", "重建后仍冲突。") }),
            ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
                new SyncAuthoritative("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2), "epoch")),
            Snapshot = new("s2", 1, "epoch", "7", "2", [new("task", "task." + Id, 2, false, serverTask.RootElement.Clone(), [], 2)], []),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 重建后重发仍冲突：转为可见终止冲突并继续本轮 pull，不整轮失败。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("push:snapshot:push:pull", string.Join(':', transport.Calls));
        Assert.Equal(2, store.Quarantined.Count);
        Assert.Contains(store.Quarantined, item => item.OperationId.StartsWith("sync-conflict:", StringComparison.Ordinal));
        Assert.Contains("sync.conflict", store.QuarantineReasons.Last());
        Assert.Contains("仍未解决", store.QuarantineReasons.Last());
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(0, result.Value.Pushed);
        Assert.Equal(2, (await service.GetStatusAsync()).Value.ConflictCount);

        // 第二轮同样不再重发原命令。
        transport.Calls.Clear();
        Assert.True((await service.SynchronizeAsync()).IsSuccess);
        Assert.Equal("pull", string.Join(':', transport.Calls));
    }

    // ── WIN-SYNC P1-b：恢复与在途同步轮次串行，过期 pull 不得覆盖恢复的 epoch/cursor ──
    [Fact]
    public async Task Restore_waits_for_the_running_round_and_the_stale_pull_cannot_overwrite_the_restored_cursor()
    {
        var store = new Store();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Transport
        {
            Snapshot = new("s2", 1, "epoch", "9", "2", [], []),
            BeforePull = () => gate.Task,
        };
        var service = Create(store, transport);

        var sync = service.SynchronizeAsync();
        await WaitUntilAsync(() => transport.Pulls >= 1, "同步轮次应先进入 pull 请求");

        var restore = service.DownloadAndReplaceAsync();
        await Task.Delay(150);
        // 恢复必须排队等本轮同步收手：在途 pull 期间不得提交快照坐标，也不得改写游标。
        Assert.False(restore.IsCompleted);
        Assert.Equal(0, store.ReplaceCalls);
        Assert.Equal(0, store.Cursor);
        Assert.Equal("pull", string.Join(':', transport.Calls));

        gate.SetResult();
        Assert.True((await sync).IsSuccess);
        var restored = await restore;
        Assert.True(restored.IsSuccess, restored.Error?.Message);
        // 过期 pull 用旧游标 0 落盘只能发生在恢复之前；最终坐标必须是恢复的 9。
        Assert.Equal(9, store.Cursor);
        Assert.Equal("pull:snapshot", string.Join(':', transport.Calls));
    }

    // ── WIN-SYNC P1-c：换号后旧账号的冻结项不得整轮阻塞，按受控废弃落表且后续命令照常推送 ──
    [Fact]
    public async Task Cross_account_frozen_item_is_disposed_visibly_and_later_commands_still_push()
    {
        var otherId = Guid.Parse("cccccccc-0000-0000-0000-cccccccccccc");
        var store = new Store();
        await store.AddAsync(Id, "旧账号任务", 1);
        await store.AddAsync(otherId, "新账号任务", 2);
        // 冻结命令绑定的是换号前的账号；当前 Auth 的账号是另一台服务器上的随机账户。
        await store.FreezePendingCommandAsync("op-1", "{\"protocol\":2}", "https://old.example/\n00000000-0000-0000-0000-000000000001");
        var transport = new Transport();
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 旧账号冻结项不再以上一账号上下文重发，也不阻塞同轮后续命令。
        Assert.True(result.IsSuccess, result.Error?.Message);
        var command = Assert.Single(transport.Commands);
        Assert.Equal("task." + otherId, command.Key);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Equal("push:pull", string.Join(':', transport.Calls));
        // 受控废弃：可见冲突行指明账号归属，队列项移出，本地任务投影保留。
        var disposed = Assert.Single(store.Quarantined);
        Assert.Equal("task." + Id, disposed.Key);
        Assert.Contains("其他账号", Assert.Single(store.QuarantineReasons));
        Assert.DoesNotContain((await store.Pending()).Value, item => item.Key == "task." + Id);
        Assert.Contains((await store.ListItemsAsync()).Value, record => record.Task.Id == Id && !record.Deleted);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    // ── N12 契约2：不可重试的服务端拒绝转为终止冲突并继续后续队列项 ──────────────
    [Fact]
    public async Task Terminal_server_rejection_is_quarantined_and_later_commands_are_still_pushed()
    {
        var otherId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var store = new Store();
        await store.AddAsync(Id, "第一条", 1);
        await store.AddAsync(otherId, "第二条", 2);
        // 第一条命令被服务端以 4xx 校验类错误拒绝（复现：restoredAt 非空而 archivedAt 为空）。
        var transport = new Transport
        {
            CommandErrors = new(new[] { new OperationError("sync.invalid", "恢复时间要求归档时间存在。") }),
        };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 不再整轮 Failed：被拒命令隔离为终止冲突，后续命令继续推送。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, transport.Commands.Count);
        var quarantined = Assert.Single(store.Quarantined);
        Assert.Equal("task." + Id, quarantined.Key);
        Assert.Contains("sync.invalid", Assert.Single(store.QuarantineReasons));
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    // ── N12 契约1：终止拒绝集合覆盖 sync.invalid*/validation*/payload_invalid/forbidden/
    //    idempotency_conflict/attachment_not_staged/item_not_found ──────────────────
    [Theory]
    [InlineData("sync.invalid")]
    [InlineData("sync.invalid_task_version")]
    [InlineData("sync.validation_failed")]
    [InlineData("sync.payload_invalid")]
    [InlineData("sync.forbidden")]
    [InlineData("sync.idempotency_conflict")]
    [InlineData("sync.attachment_not_staged")]
    [InlineData("sync.item_not_found")]
    public async Task Terminal_rejection_codes_are_quarantined_and_later_commands_still_push(string code)
    {
        var otherId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var store = new Store();
        await store.AddAsync(Id, "第一条", 1);
        await store.AddAsync(otherId, "第二条", 2);
        var transport = new Transport { CommandErrors = new(new[] { new OperationError(code, "服务端确定性拒绝。") }) };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, transport.Commands.Count);
        var quarantined = Assert.Single(store.Quarantined);
        Assert.Equal("task." + Id, quarantined.Key);
        Assert.Contains(code, Assert.Single(store.QuarantineReasons));
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(1, result.Value.Pushed);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    // ── N12 契约1：SYNC_INVALID_RESPONSE 显式分流为终止冲突而非整轮 Failed ─────────
    [Fact]
    public async Task Inconsistent_applied_response_is_quarantined_instead_of_failing_the_round()
    {
        var store = new Store();
        await store.AddAsync(Id, "第一条", 1);
        // 回执 outcome 非 applied：命中 SYNC_INVALID_RESPONSE 分支。
        var transport = new Transport { Outcome = "rejected" };
        var service = Create(store, transport);

        var result = await service.SynchronizeAsync();

        // 关键：不再整轮 Failed，而是把这条不一致回执隔离为终止冲突。
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Single(transport.Commands);
        var quarantined = Assert.Single(store.Quarantined);
        Assert.Equal("task." + Id, quarantined.Key);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(0, result.Value.Pushed);
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    // ── N12 契约3：可重试失败递增 attempts 并退避，不删除队列项 ─────────────────
    [Fact]
    public async Task Retryable_failure_increments_attempts_and_backs_off_without_dropping_the_outbox()
    {
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            CommandErrors = new(new[] { new OperationError("sync.rate_limited", "请求过于频繁，请稍后再试。") }),
        };
        var service = Create(store, transport);

        var first = await service.SynchronizeAsync();

        Assert.False(first.IsSuccess);
        Assert.Equal("sync.rate_limited", first.Error!.Code);
        var pending = Assert.Single((await store.Pending()).Value);
        Assert.Equal(1, pending.Attempts);
        Assert.Contains(store.RetryAttempts, entry => entry.OperationId == pending.OperationId && entry.Attempts == 1);
        var sentOnce = Assert.Single(transport.Commands);

        // 退避窗口内不再重发同一命令，但队列项保留等待下一轮。
        await service.SynchronizeAsync();
        Assert.Same(sentOnce, Assert.Single(transport.Commands));
        Assert.Single((await store.Pending()).Value);
    }

    [Fact]
    public async Task Push_uploads_new_attachment_and_sends_full_attachment_list()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var bytes = System.Text.Encoding.UTF8.GetBytes("cross-platform attachment");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var dto = new TaskAttachmentDto(attachmentId, Id, "report.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        var tasks = new FakeTaskTransfer();
        tasks.Contents[attachmentId] = (dto, bytes);
        tasks.LocalAttachments.Add(dto);
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        store.SetAttachments(Id, [], new
        {
            id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "report.txt",
            sizeBytes = bytes.Length, sha256 = "", addedAtUtc = "1970-01-01T00:00:00Z",
        });

        var result = await Create(store, transport, tasks).SynchronizeAsync();

        Assert.True(result.IsSuccess);
        var upload = Assert.Single(transport.Uploaded);
        Assert.Equal(attachmentId, upload.Id);
        Assert.Equal(sha, upload.Sha256);
        var command = Assert.Single(transport.Commands);
        var change = Assert.Single(command.Attachments);
        Assert.Equal(0, change.BaseServerRevision);
        Assert.False(change.Deleted);
        Assert.Equal(sha, change.Payload!.Value.GetProperty("sha256").GetString());
        var payloadItem = Assert.Single(command.Payload!.Value.GetProperty("attachments").EnumerateArray());
        Assert.Equal(attachmentId.ToString("D"), payloadItem.GetProperty("id").GetString());
        Assert.Equal(sha, payloadItem.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task Push_keeps_server_attachment_reference_for_tasks_without_local_projection()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('a', 64);
        var transport = new Transport
        {
            AttachmentManifest = new([new(attachmentId.ToString("D"), Id.ToString("D"), "from-phone.txt", 12, sha, DateTimeOffset.UnixEpoch)], 12, 4096, 4096),
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(transport.Uploaded);
        var command = Assert.Single(transport.Commands);
        Assert.Empty(command.Attachments);
        var payloadItem = Assert.Single(command.Payload!.Value.GetProperty("attachments").EnumerateArray());
        Assert.Equal(attachmentId.ToString("D"), payloadItem.GetProperty("id").GetString());
        Assert.Equal(sha, payloadItem.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task Push_sends_tombstoned_attachment_with_original_server_revision()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('b', 64);
        store.SetAttachments(Id, [new TaskSyncAttachment(attachmentId.ToString("D"), "gone.txt", "", 5, DateTimeOffset.UnixEpoch, sha, true, 7)]);
        var transport = new Transport
        {
            AttachmentManifest = new([new(attachmentId.ToString("D"), Id.ToString("D"), "gone.txt", 5, sha, DateTimeOffset.UnixEpoch)], 5, 4096, 4096),
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess);
        var command = Assert.Single(transport.Commands);
        var change = Assert.Single(command.Attachments);
        Assert.Equal(7, change.BaseServerRevision);
        Assert.True(change.Deleted);
        Assert.Null(change.Payload);
        Assert.Empty(command.Payload!.Value.GetProperty("attachments").EnumerateArray());
    }

    [Fact]
    public async Task Attachment_conflict_refetches_server_attachments_and_retries_once()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('c', 64);
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "stale.txt", "/tmp/stale", 3, DateTimeOffset.UnixEpoch, sha, false, 2)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "stale.txt", sizeBytes = 3, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        transport.CommandErrors.Enqueue(new("sync.attachment_conflict", "附件版本冲突"));
        var serverTask = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "服务端任务", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 2,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        transport.ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
            new SyncAuthoritative("task", "task." + Id, 2, false, serverTask, [], 2), "epoch"));

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, transport.Commands.Count);
        var retried = transport.Commands[1];
        Assert.Empty(retried.Attachments);
        Assert.Empty(retried.Payload!.Value.GetProperty("attachments").EnumerateArray());
        var applied = Assert.Single(store.AppliedCurrent);
        Assert.Empty(applied.Attachments);
        Assert.Empty((await store.Pending()).Value);
        Assert.Equal(3, store.Revision);
    }

    [Fact]
    public async Task Upload_409_for_removed_server_attachment_reconciles_and_retries_once()
    {
        // 阻断回归：本地附件 server_revision>0（曾同步过），但服务端已被其他设备删除。
        // PrepareAttachments 对同 id 重新 PUT → 服务端 409 attachment.revision_conflict。
        // 旧实现把它当存储瞬时错误无限退避，永远到不了 reconcile。修复后必须 reconcile→重建→重试一次并成功。
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('f', 64);
        var bytes = new byte[] { 1, 2, 3, 4 };
        var dto = new TaskAttachmentDto(attachmentId, Id, "removed-on-server.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "removed-on-server.txt", "/tmp/local", bytes.Length, DateTimeOffset.UnixEpoch, sha, false, 2)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "removed-on-server.txt", sizeBytes = bytes.Length, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        var tasks = new FakeTaskTransfer();
        var opens = 0;
        // 首次 OpenAttachment 可读 → 触发真实 PUT；reconcile 清除本地行后再次打开返回 NotFound（模拟服务端已删）。
        tasks.OpenHandler = _ => ++opens == 1
            ? OperationResult<TaskAttachmentExportDto>.Success(new(dto, new MemoryStream(bytes, writable: false), sha))
            : OperationResult<TaskAttachmentExportDto>.Failure(new(ErrorCodes.NotFound, "附件已被服务端删除。"));
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        transport.UploadConflicts.Add(attachmentId); // 首次 PUT 真实返回 409 attachment.revision_conflict
        var serverTask = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "服务端任务", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 2,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        transport.ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
            new SyncAuthoritative("task", "task." + Id, 2, false, serverTask, [], 2), "epoch"));

        var service = Create(store, transport, tasks);
        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        // 上传阶段确实发生过一次真实 PUT 409，随后按服务端状态 reconcile，再重试一次成功。
        Assert.Equal([attachmentId], transport.UploadAttempts);
        var command = Assert.Single(transport.Commands);                 // 只有 reconcile 后重试的这一次发送
        Assert.Empty(command.Payload!.Value.GetProperty("attachments").EnumerateArray()); // 重试命令不再引用已删附件
        var applied = Assert.Single(store.AppliedCurrent);                // reconcile 按服务端附件重投影基线
        Assert.Empty(applied.Attachments);
        Assert.Empty((await store.Pending()).Value);                     // 推送成功后队列清空，未无限退避
        Assert.Equal(1, result.Value.Pushed);
        Assert.Equal(0, (await service.GetStatusAsync()).Value.ConflictCount);
        Assert.Equal(3, store.Revision);
    }

    [Fact]
    public async Task Upload_409_persisting_after_reconcile_becomes_terminal_conflict_not_backoff()
    {
        // 重试一次后上传仍 409：必须转终止冲突（写冲突行、移出 outbox），不能再落回瞬时错误无限退避。
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('e', 64);
        var bytes = new byte[] { 9, 9, 9 };
        var dto = new TaskAttachmentDto(attachmentId, Id, "stuck.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "stuck.txt", "/tmp/local", bytes.Length, DateTimeOffset.UnixEpoch, sha, false, 3)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "stuck.txt", sizeBytes = bytes.Length, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        var tasks = new FakeTaskTransfer();
        // 每次 OpenAttachment 都可读 → 每次重建都会真正 PUT → 每次 409。
        tasks.OpenHandler = _ => OperationResult<TaskAttachmentExportDto>.Success(new(dto, new MemoryStream(bytes, writable: false), sha));
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        transport.UploadPersistentConflicts.Add(attachmentId);
        var serverTask = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "服务端任务", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 4,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        transport.ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
            new SyncAuthoritative("task", "task." + Id, 4, false, serverTask, [], 4), "epoch"));

        var service = Create(store, transport, tasks);
        var result = await service.SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(0, result.Value.Pushed);
        Assert.Single(store.Quarantined);                    // 转终止冲突，写冲突行
        Assert.Empty((await store.Pending()).Value);         // 队列项移出，不再阻塞后续命令
        Assert.Empty(store.RetryAttempts);                   // 未按瞬时错误退避
        Assert.Equal(1, (await service.GetStatusAsync()).Value.ConflictCount);
    }

    [Fact]
    public async Task Attachment_conflict_after_retry_quarantines_the_item()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('d', 64);
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "x.txt", "", 3, DateTimeOffset.UnixEpoch, sha, false, 2)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "x.txt", sizeBytes = 3, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        transport.CommandErrors.Enqueue(new("sync.attachment_conflict", "第一次冲突"));
        transport.CommandErrors.Enqueue(new("attachment.revision_conflict", "重试仍冲突"));
        var serverTask = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "服务端任务", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 2,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        transport.ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
            new SyncAuthoritative("task", "task." + Id, 2, false, serverTask, [], 2), "epoch"));

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, transport.Commands.Count);
        Assert.Single(store.Quarantined);
        Assert.Contains("重新拉取", Assert.Single(store.QuarantineReasons));
        Assert.Empty((await store.Pending()).Value);
    }

    [Fact]
    public async Task Push_excludes_revision_zero_tombstone_and_sends_deleted_change()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var sha = new string('e', 64);
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "staged.txt", "", 4, DateTimeOffset.UnixEpoch, sha, true, 0)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "staged.txt", sizeBytes = 4, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        var transport = new Transport
        {
            AttachmentManifest = new([new(attachmentId.ToString("D"), Id.ToString("D"), "staged.txt", 4, sha, DateTimeOffset.UnixEpoch)], 4, 4096, 4096),
        };

        var result = await Create(store, transport).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        var command = Assert.Single(transport.Commands);
        var change = Assert.Single(command.Attachments);
        Assert.Equal(attachmentId.ToString("D"), change.Id);
        Assert.True(change.Deleted);
        Assert.Equal(0, change.BaseServerRevision);
        Assert.Empty(command.Payload!.Value.GetProperty("attachments").EnumerateArray());
    }

    [Fact]
    public async Task Pull_downloads_missing_attachment_bytes_and_imports_them()
    {
        var store = new Store();
        var attachmentId = Guid.NewGuid();
        var bytes = System.Text.Encoding.UTF8.GetBytes("phone bytes");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var dto = new TaskAttachmentDto(attachmentId, Id, "phone.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        var tasks = new FakeTaskTransfer();
        tasks.LocalAttachments.Add(dto);
        var payload = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "phone task", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 1,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        var transport = new Transport
        {
            PullItems = [new("task", "task." + Id, 1, false, payload,
                [new(attachmentId.ToString("D"), Id.ToString("D"), "phone.txt", bytes.Length, sha, "1970-01-01T00:00:00Z", false, 4)], 1)],
            PullNextCursor = 1,
            AttachmentManifest = new([new(attachmentId.ToString("D"), Id.ToString("D"), "phone.txt", bytes.Length, sha, DateTimeOffset.UnixEpoch)], bytes.Length, 4096, 4096),
        };
        transport.DownloadBytes[attachmentId] = bytes;

        var result = await Create(store, transport, tasks).SynchronizeAsync();

        Assert.True(result.IsSuccess);
        Assert.Contains(attachmentId, transport.Downloads);
        var imported = Assert.Single(tasks.Imported);
        Assert.Equal(attachmentId, imported.Id);
        Assert.Equal(bytes.Length, imported.SizeBytes);
    }

    [Fact]
    public async Task Push_refuses_upload_when_account_quota_would_be_exceeded()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var bytes = System.Text.Encoding.UTF8.GetBytes("too large for quota");
        var dto = new TaskAttachmentDto(attachmentId, Id, "big.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        var tasks = new FakeTaskTransfer();
        tasks.Contents[attachmentId] = (dto, bytes);
        tasks.LocalAttachments.Add(dto);
        var transport = new Transport { AttachmentManifest = new([], 0, 4, 4) };
        store.SetAttachments(Id, [], new
        {
            id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "big.txt",
            sizeBytes = bytes.Length, sha256 = "", addedAtUtc = "1970-01-01T00:00:00Z",
        });

        var result = await Create(store, transport, tasks).SynchronizeAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(transport.Uploaded);
        Assert.Empty(transport.Commands);
        Assert.NotEmpty(store.RetryAttempts);
        var pending = await store.Pending();
        Assert.Single(pending.Value);
    }

    [Fact]
    public async Task Second_pending_item_in_same_run_reuses_uploaded_attachment_manifest()
    {
        var store = new Store();
        await store.AddAsync();
        var attachmentId = Guid.NewGuid();
        var bytes = System.Text.Encoding.UTF8.GetBytes("same-run attachment");
        var dto = new TaskAttachmentDto(attachmentId, Id, "same.txt", bytes.Length, DateTimeOffset.UnixEpoch);
        var tasks = new FakeTaskTransfer();
        tasks.Contents[attachmentId] = (dto, bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        store.SetAttachments(Id,
            [new TaskSyncAttachment(attachmentId.ToString("D"), "same.txt", "/tmp/same", bytes.Length, DateTimeOffset.UnixEpoch, sha, false, 0)],
            new { id = attachmentId.ToString("D"), taskId = Id.ToString("D"), fileName = "same.txt", sizeBytes = bytes.Length, sha256 = sha, addedAtUtc = "1970-01-01T00:00:00Z" });
        store.AddPending(2);
        var transport = new Transport { AttachmentManifest = new([], 0, 4096, 4096) };
        var serverTask = JsonSerializer.SerializeToElement(new
        {
            id = Id, title = "离线任务", notes = "", isCompleted = false,
            createdAtUtc = "1970-01-01T00:00:00Z", updatedAtUtc = "1970-01-01T00:00:00Z", revision = 1,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        }, SyncCanonicalJson.Options);
        transport.ItemResult = OperationResult<SyncItemResponse>.Success(new SyncItemResponse(
            new SyncAuthoritative("task", "task." + Id, 1, false, serverTask,
                [new(attachmentId.ToString("D"), "task." + Id, "same.txt", bytes.Length, sha, "1970-01-01T00:00:00Z", false, 1)], 1), "epoch"));

        var result = await Create(store, transport, tasks).SynchronizeAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, transport.Commands.Count);
        // 第一条命令上传后，缓存清单必须带上该附件，第二条命令不能再次 PUT。
        Assert.Single(transport.Uploaded);
        Assert.Equal(attachmentId, transport.Uploaded[0].Id);
    }

    [Fact]
    public async Task Store_exception_resets_busy_state_and_is_not_swallowed()
    {
        var store = new Store { PendingException = new InvalidOperationException("storage failed") };
        var service = Create(store, new Transport());
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SynchronizeAsync());
        Assert.Equal("storage failed", thrown.Message);
        Assert.False(service.State.IsBusy);
        var status = (await service.GetStatusAsync()).Value;
        Assert.False(status.IsRunning);
        Assert.Equal(ErrorCodes.StorageUnavailable, status.LastError);
    }

    [Fact]
    public async Task Transport_exception_resets_busy_state_and_is_not_swallowed()
    {
        var transport = new Transport { CapabilitiesException = new TimeoutException("transport exploded") };
        var service = Create(new Store(), transport);
        var thrown = await Assert.ThrowsAsync<TimeoutException>(() => service.SynchronizeAsync());
        Assert.Equal("transport exploded", thrown.Message);
        Assert.False(service.State.IsBusy);
        var status = (await service.GetStatusAsync()).Value;
        Assert.False(status.IsRunning);
        Assert.Equal(ErrorCodes.StorageUnavailable, status.LastError);
    }

    private static SyncService Create(Store store, Transport transport, FakeTaskTransfer? taskTransfer = null)
    {
        var auth = new Auth();
        var type = Type.GetType("Mosaic.Sync.Core.Internal.SyncService, Mosaic.Sync.Core")!;
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(c => c.GetParameters().Length == 8 && c.GetParameters()[0].ParameterType == typeof(IAuthApi));
        var fakeTasks = taskTransfer ?? new FakeTaskTransfer();
        foreach (var record in store.ListItemsAsync().Result.Value) fakeTasks.Tasks.Add(record.Task);
        var service = constructor.Invoke([auth, transport, store, TimeProvider.System, null, null, null, fakeTasks]);
        return new SyncService(service);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("等待超时：" + because);
            await Task.Delay(10);
        }
    }
    private sealed class FakeTaskTransfer : ITaskTransferApi
    {
        public List<TaskItemDto> Tasks { get; } = [];
        public List<TaskAttachmentDto> LocalAttachments { get; } = [];
        public Dictionary<Guid, (TaskAttachmentDto Dto, byte[] Bytes)> Contents { get; } = [];
        /// <summary>可覆盖 OpenAttachmentAsync 的返回值：用于模拟恢复后本地行被清除（返回 NotFound）或首次可读。</summary>
        public Func<Guid, OperationResult<TaskAttachmentExportDto>>? OpenHandler { get; set; }
        public List<TaskAttachmentDto> Imported { get; } = [];
        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ExportAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));
        public Task<OperationResult> ReplaceAllAsync(IReadOnlyList<TaskItemDto> tasks, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ExportAttachmentsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(LocalAttachments.ToArray()));
        public Task<OperationResult<TaskAttachmentExportDto>> OpenAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OpenHandler is { } handler
                ? handler(attachmentId)
                : Contents.TryGetValue(attachmentId, out var content)
                    ? OperationResult<TaskAttachmentExportDto>.Success(new(content.Dto, new MemoryStream(content.Bytes, writable: false),
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Bytes)).ToLowerInvariant()))
                    : OperationResult<TaskAttachmentExportDto>.Failure(new(ErrorCodes.NotFound, "附件不存在。")));
        public Task<OperationResult> ImportAttachmentAsync(TaskAttachmentDto attachment, string sourcePath, CancellationToken cancellationToken = default)
        {
            Imported.Add(attachment);
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> DeleteAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<int>> RemoveAttachmentsNotInAsync(IReadOnlyCollection<Guid> keepIds, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<int>.Success(0));
        public Task<OperationResult<int>> SweepOrphanAttachmentsAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<int>.Success(0));
    }
    private sealed class SyncService(object inner)
    {
        public SyncState State => (SyncState)inner.GetType().GetProperty("State")!.GetValue(inner)!;
        public Task<OperationResult<SyncRunSummary>> SynchronizeAsync() => (Task<OperationResult<SyncRunSummary>>)inner.GetType().GetMethod("SynchronizeAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync() => (Task<OperationResult<RestoreSummary>>)inner.GetType().GetMethod("DownloadAndReplaceAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<SyncRunSummary>> UploadTasksAsync() => (Task<OperationResult<SyncRunSummary>>)inner.GetType().GetMethod("UploadTasksAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<SyncStatus>> GetStatusAsync() => (Task<OperationResult<SyncStatus>>)inner.GetType().GetMethod("GetStatusAsync")!.Invoke(inner, [CancellationToken.None])!;
    }
    private sealed class Transport : ISyncTransport
    {
        public bool Offline; public bool MigrationRequiredOnce; public string Outcome = "applied"; public int Pulls; public int Snapshots; public OperationError? PullError; public List<string> Calls = []; public List<SyncCommand> Commands = []; public string? ArchiveId; public int MinClientProtocol = 2;
        /// <summary>前 N 次命令发送以“结果未知”失败（网络/超时/5xx）。</summary>
        public int UnknownFailures;
        /// <summary>按顺序为前几次命令发送返回指定错误（用于构造服务端确定性拒绝或限流）。</summary>
        public Queue<OperationError> CommandErrors = new();
        public OperationError UnknownError = new(SyncErrorCodes.NetworkUnavailable, "offline");
        /// <summary>null=传输不支持回执查询；false=回执不存在（404）；true=回执存在。</summary>
        public bool? ReceiptPresent;
        public bool ReceiptDigestMismatch;
        public long ReceiptRevision = 5;
        /// <summary>回执/命令响应带回的 ackCursor（同时用作回执 Cursor）。默认 "1" 与既有用例一致。</summary>
        public string AckCursor = "1";
        /// <summary>pull 返回的增量与下一页游标；默认空页、游标原地不动。</summary>
        public IReadOnlyList<SyncAuthoritative> PullItems = [];
        public long? PullNextCursor;
        /// <summary>fake 服务端记录的服务端附件真实版本：附件变更的 baseServerRevision 不匹配即 409。</summary>
        public Dictionary<string, long>? AttachmentRevisions;
        public int ImportConflicts;
        public IReadOnlyList<SyncMigrationConflict>? MigrationConflicts;
        public Action? BeforeReceipt { get; set; }
        public Exception? CapabilitiesException { get; set; }
        public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint e, string t, CancellationToken c = default) =>
            CapabilitiesException is { } ex
                ? Task.FromException<OperationResult<SyncCapabilities>>(ex)
                : Result(new SyncCapabilities(2, MinClientProtocol, "epoch", "ready", [], false, "test"));
        public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint e, string t, string d, SyncCommand command, CancellationToken c = default)
        {
            Calls.Add("push"); Commands.Add(command);
            if (CommandErrors.Count > 0) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(CommandErrors.Dequeue()));
            if (UnknownFailures > 0) { UnknownFailures--; return Task.FromResult(OperationResult<SyncCommandResult>.Failure(UnknownError)); }
            if (Offline) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("SYNC_NETWORK", "offline")));
            if (MigrationRequiredOnce) { MigrationRequiredOnce = false; return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("sync.migration_required", "migrate"))); }
            if (AttachmentRevisions is { } revisions)
                foreach (var change in command.Attachments ?? [])
                    if (revisions.TryGetValue(change.Id, out var expected) && change.BaseServerRevision != expected)
                        return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("sync.attachment_conflict", "附件基准版本不匹配。")));
            var item = new SyncAuthoritative(command.Kind, command.Key, command.BaseServerRevision + 1, command.Deleted, command.Payload, []);
            BeforeReceipt?.Invoke();
            return Result(new SyncCommandResult(2, Outcome, false, new(command.ClientOperationId, "digest", Outcome, item.ServerRevision, AckCursor, AckCursor, null, []), AckCursor, AckCursor, [item], null, "epoch"));
        }
        public OperationResult<SyncItemResponse>? ItemResult;
        public Task<OperationResult<SyncItemResponse>> GetTaskAsync(ServerEndpoint e, string t, Guid taskId, CancellationToken c = default) =>
            Task.FromResult(ItemResult ?? OperationResult<SyncItemResponse>.Failure(new(ErrorCodes.CapabilityUnavailable, "no item")));
        public Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint e, string t, string id, CancellationToken c = default)
        {
            if (ReceiptPresent is null) throw new NotImplementedException();
            Calls.Add("receipt");
            var command = Commands.LastOrDefault(x => x.ClientOperationId == id);
            if (ReceiptPresent == false || command is null)
                return Task.FromResult(OperationResult<SyncReceipt>.Failure(new(SyncErrorCodes.CommandNotFound, "没有该操作的回执。")));
            var digest = ReceiptDigestMismatch ? new string('0', 64) : SyncCanonicalJson.Hash(command);
            return Result(new SyncReceipt(id, digest, "applied", ReceiptRevision, AckCursor, AckCursor, null, []));
        }
        public Task<OperationResult<IReadOnlyList<SyncMigrationConflict>>> GetMigrationConflictsAsync(ServerEndpoint e, string t, CancellationToken c = default)
        {
            if (MigrationConflicts is null) return Task.FromResult(OperationResult<IReadOnlyList<SyncMigrationConflict>>.Failure(new(ErrorCodes.CapabilityUnavailable, "no migration conflicts")));
            Calls.Add("migration-conflicts");
            return Result(MigrationConflicts);
        }
        public string? LastPullAfter;
        public SyncAttachmentManifest? AttachmentManifest;
        public List<(Guid Id, Guid TaskId, string FileName, string Sha256, long Size)> Uploaded = [];
        /// <summary>每次 PUT 尝试的附件 id（无论成功或 409），用于断言上传次数。</summary>
        public List<Guid> UploadAttempts = [];
        /// <summary>命中集合的附件 id 在 PUT 时返回 409 attachment.revision_conflict（服务端已删除）。</summary>
        public HashSet<Guid> UploadConflicts = [];
        /// <summary>命中集合的附件 id 每次 PUT 都返回 409（模拟重试后仍冲突，用于验证转终止冲突而非无限退避）。</summary>
        public HashSet<Guid> UploadPersistentConflicts = [];
        public Dictionary<Guid, byte[]> DownloadBytes = [];
        public List<Guid> Downloads = [];
        public Task<OperationResult<SyncAttachmentManifest>> GetAttachmentManifestAsync(ServerEndpoint e, string t, CancellationToken c = default) =>
            Task.FromResult(AttachmentManifest is { } manifest
                ? OperationResult<SyncAttachmentManifest>.Success(manifest)
                : OperationResult<SyncAttachmentManifest>.Failure(new(ErrorCodes.CapabilityUnavailable, "no manifest")));
        public async Task<OperationResult<SyncAttachmentUploadResult>> UploadAttachmentAsync(ServerEndpoint e, string t, Guid id, Guid taskId,
            string fileName, string sha256, long sizeBytes, Stream content, CancellationToken c = default)
        {
            UploadAttempts.Add(id);
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, c);
            if (UploadConflicts.Remove(id) || UploadPersistentConflicts.Contains(id))
                return OperationResult<SyncAttachmentUploadResult>.Failure(new("attachment.revision_conflict", "附件版本冲突：服务端已删除该附件。"));
            Uploaded.Add((id, taskId, fileName, sha256, buffer.Length));
            return OperationResult<SyncAttachmentUploadResult>.Success(new(false));
        }
        public async Task<OperationResult> DownloadAttachmentAsync(ServerEndpoint e, string t, Guid id, string destinationPath,
            string expectedSha256, long expectedSizeBytes, CancellationToken c = default)
        {
            Downloads.Add(id);
            if (!DownloadBytes.TryGetValue(id, out var bytes)) return OperationResult.Failure(new(ErrorCodes.NotFound, "附件不存在。"));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            var part = destinationPath + ".part";
            await File.WriteAllBytesAsync(part, bytes, c);
            File.Move(part, destinationPath, overwrite: true);
            return OperationResult.Success();
        }
        public Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint e, string t, string d, string after, string epoch, int limit, CancellationToken c = default) => PullCoreAsync(after, epoch, c);
        /// <summary>进入 pull 请求时的挂起钩子：用于断言恢复与在途同步轮次的串行关系。</summary>
        public Func<Task>? BeforePull { get; set; }
        private async Task<OperationResult<SyncPage>> PullCoreAsync(string after, string epoch, CancellationToken c)
        {
            Pulls++; Calls.Add("pull"); LastPullAfter = after;
            if (BeforePull is { } hook) await hook();
            if (PullError is { } error) return OperationResult<SyncPage>.Failure(error);
            return OperationResult<SyncPage>.Success(new SyncPage(PullItems, PullNextCursor ?? long.Parse(after), false, 0, epoch));
        }
        /// <summary>非空时 CreateSnapshotAsync 返回该错误（模拟重建快照时网络/服务端不可用）。</summary>
        public OperationError? SnapshotError;
        public Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint e, string t, string d, CancellationToken c = default)
        {
            Calls.Add("snapshot"); Snapshots++;
            return SnapshotError is null ? Result(Snapshot) : Task.FromResult(OperationResult<SyncSnapshot>.Failure(SnapshotError));
        }
        public Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint e, string t, string id, CancellationToken c = default) => Result(Snapshot);
        public SyncSnapshot Snapshot { get; set; } = new("s", 1, "epoch", "0", "0", [], []);
        public Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint e, string t, string archiveId, CancellationToken c = default) { Calls.Add("import"); return Result(new SyncMigrationResult("epoch", 0, ImportConflicts, 0, false)); }
        public Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint e, string t, string d, object[] items, CancellationToken c = default) { Calls.Add("archive"); ArchiveId = "archive-1"; Assert.NotEmpty(items); return Result("archive-1"); }
        private static Task<OperationResult<T>> Result<T>(T value) => Task.FromResult(OperationResult<T>.Success(value));
    }
    private sealed class Store : ILocalSyncStore, ISyncOutboxQuarantine, ISyncOutboxRetry
    {
        private readonly List<TaskSyncRecord> _records = []; private readonly List<TaskSyncPending> _pending = [];
        public bool ProtectPending; public int ConflictCount; public long Revision; public List<TaskSyncPending> Quarantined { get; } = [];
        public List<string> QuarantineReasons { get; } = [];
        public List<(string OperationId, int Attempts)> RetryAttempts { get; } = [];
        public Task AddAsync(long revision = 1)
        {
            var task = MakeTask(revision); _records.Add(new(task, false, 0, null, []));
            AddPending(revision);
            return Task.CompletedTask;
        }
        public Task AddAsync(Guid id, string title, long revision = 1)
        {
            var task = MakeTask(id, title, revision); _records.Add(new(task, false, 0, null, []));
            AddPending(id, revision);
            return Task.CompletedTask;
        }
        public void AddPending(long revision)
        {
            var task = MakeTask(revision);
            AddPending(task.Id, revision);
        }
        private void AddPending(Guid id, long revision)
        {
            var task = MakeTask(id, "离线任务", revision);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { id = task.Id, title = task.Title, notes = task.Notes, isCompleted = task.IsCompleted, createdAtUtc = task.CreatedAtUtc, updatedAtUtc = task.UpdatedAtUtc, revision = task.Revision, completedAtUtc = task.CompletedAtUtc, archivedAtUtc = task.ArchivedAtUtc, restoredAtUtc = task.RestoredAtUtc }, SyncCanonicalJson.Options));
            var key = "op-" + (revision > 0 ? revision.ToString() : id.ToString());
            _pending.Add(new(key, "task", "task." + task.Id, doc.RootElement.GetRawText(), null, 0, DateTimeOffset.UnixEpoch));
        }
        public void SetAttachments(Guid taskId, IReadOnlyList<TaskSyncAttachment> attachments, params object[] wire)
        {
            var index = _records.FindIndex(record => record.Task.Id == taskId);
            if (index >= 0) _records[index] = _records[index] with { Attachments = attachments };
            var pendingIndex = _pending.FindIndex(item => item.Key == "task." + taskId);
            if (pendingIndex < 0) return;
            using var document = JsonDocument.Parse(_pending[pendingIndex].PayloadJson);
            var fields = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
            fields["attachments"] = JsonSerializer.SerializeToElement(wire, SyncCanonicalJson.Options);
            _pending[pendingIndex] = _pending[pendingIndex] with { PayloadJson = JsonSerializer.Serialize(fields, SyncCanonicalJson.Options) };
        }
        /// <summary>模拟历史恢复：任务投影被删掉，但仍留下待发 outbox 项。</summary>
        public void DropProjection() => _records.Clear();
        public Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken t = default) => Task.FromResult(OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(_records));
        public Exception? PendingException { get; set; }
        public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> Pending() =>
            PendingException is { } ex
                ? Task.FromException<OperationResult<IReadOnlyList<TaskSyncPending>>>(ex)
                : Task.FromResult(OperationResult<IReadOnlyList<TaskSyncPending>>.Success(_pending));
        public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ListPendingAsync(CancellationToken t = default) => Pending();
        public Task<OperationResult<TaskSyncRecord?>> GetItemAsync(string kind, string key, CancellationToken t = default)
        {
            var record = _records.FirstOrDefault(r => "task." + r.Task.Id == key);
            return Task.FromResult(OperationResult<TaskSyncRecord?>.Success(record));
        }
        public long Cursor;
        public int ReplaceCalls;
        public long LastReplaceCursor = -1;
        public Task<OperationResult<long>> GetCursorAsync(CancellationToken t = default) => Task.FromResult(OperationResult<long>.Success(Cursor));
        public Task<OperationResult<string?>> GetEpochAsync(CancellationToken t = default) => Task.FromResult(OperationResult<string?>.Success("epoch"));
        public Task<OperationResult> MarkPushedAsync(string id, long revision, CancellationToken t = default)
        {
            Revision = revision;
            var pending = _pending.FirstOrDefault(p => p.OperationId == id);
            _pending.RemoveAll(p => p.OperationId == id);
            if (pending is not null)
            {
                var index = _records.FindIndex(r => "task." + r.Task.Id == pending.Key);
                if (index >= 0) _records[index] = _records[index] with { ServerRevision = revision, SourceOperation = id };
            }
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> RenamePendingAsync(string oldId, string newId, CancellationToken t = default) { var i = _pending.FindIndex(p => p.OperationId == oldId); if (i >= 0) _pending[i] = _pending[i] with { OperationId = newId }; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> FreezePendingCommandAsync(string operationId, string commandJson, string account, CancellationToken t = default)
        {
            var index = _pending.FindIndex(p => p.OperationId == operationId);
            if (index >= 0) _pending[index] = _pending[index] with { FrozenCommandJson = commandJson, FrozenAccount = account };
            return Task.FromResult(OperationResult.Success());
        }
        public List<TaskSyncRecord> Applied = [];
        /// <summary>附件冲突恢复/编辑前刷新应用过的权威记录（按任务 id 索引）。</summary>
        public List<TaskSyncRecord> AppliedCurrent = [];
        public Task<OperationResult> ApplyCurrentTaskAsync(TaskSyncRecord record, string epoch, CancellationToken t = default, bool respectPendingOutbox = false)
        {
            var index = _records.FindIndex(r => r.Task.Id == record.Task.Id);
            if (respectPendingOutbox)
            {
                var localRevision = index >= 0 ? _records[index].ServerRevision : 0;
                var hasPending = _pending.Any(p => p.Key == "task." + record.Task.Id);
                if (hasPending && record.ServerRevision >= localRevision)
                {
                    if (record.ServerRevision > localRevision) ConflictCount++;
                    return Task.FromResult(OperationResult.Success());
                }
            }
            if (index >= 0) _records[index] = record;
            else _records.Add(record);
            AppliedCurrent.Add(record);
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> r, long c, string e, string? snapshotId, CancellationToken t = default)
        {
            if (ProtectPending && _pending.Count > 0) ConflictCount++;
            else { Applied.AddRange(r); Cursor = c; }
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> QuarantinePendingAsync(TaskSyncPending pending, string reason, CancellationToken t = default)
        {
            Quarantined.Add(pending); QuarantineReasons.Add(reason); ConflictCount++;
            _pending.RemoveAll(p => p.OperationId == pending.OperationId);
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> IncrementAttemptsAsync(string operationId, int attempts, CancellationToken t = default)
        {
            RetryAttempts.Add((operationId, attempts));
            var index = _pending.FindIndex(p => p.OperationId == operationId);
            if (index >= 0) _pending[index] = _pending[index] with { Attempts = attempts };
            return Task.FromResult(OperationResult.Success());
        }
        public List<TaskSyncRecord> Replaced = [];
        public Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, CancellationToken t = default) { Replaced.AddRange(r); StagedCursor = cursor; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, CancellationToken t = default)
        {
            ReplaceCalls++; LastReplaceCursor = cursor; Cursor = cursor;
            ReplaceProjection(r);
            return Task.FromResult(OperationResult.Success());
        }
        public long StagedCursor;
        public Task<OperationResult<int>> ConflictsAsync(CancellationToken t = default) => Task.FromResult(OperationResult<int>.Success(ConflictCount));
        public Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, Mosaic.Settings.Contracts.SettingsRestoreOperation? settings, Mosaic.Settings.Contracts.ISettingsRestoreTransaction? settingsRestore, CancellationToken t = default)
        {
            Cursor = cursor;
            ReplaceProjection(r);
            return Task.FromResult(OperationResult.Success());
        }
        /// <summary>
        /// 与 SQLite 适配层一致：保留仍有 pending outbox 的本地任务投影，快照内其余任务照常覆盖。
        /// </summary>
        private void ReplaceProjection(IReadOnlyList<TaskSyncRecord> records)
        {
            var pendingKeys = _pending.Where(p => p.Kind == "task").Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            _records.RemoveAll(record => !pendingKeys.Contains("task." + record.Task.Id));
            foreach (var record in records)
            {
                var index = _records.FindIndex(existing => existing.Task.Id == record.Task.Id);
                if (index >= 0) _records[index] = record; else _records.Add(record);
            }
        }
    }
    private sealed class Auth : IAuthApi
    {
        public AuthState State { get; } = new(AuthStatus.SignedIn, new(Guid.NewGuid(), "a@b.c", null), new Uri("http://localhost"));
        public Guid DeviceId { get; } = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        public event EventHandler? StateChanged { add { } remove { } }
        public Task<OperationResult<string>> GetAccessTokenAsync(CancellationToken t = default) => Task.FromResult(OperationResult<string>.Success("token"));
        public AuthPolicyDto Unused => throw new NotSupportedException();
        public Task<OperationResult<AuthPolicyDto>> GetPolicyAsync(CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> SetServerAsync(string s, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> RequestEmailCodeAsync(string e, AuthEmailCodePurpose p, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> RegisterAsync(string e, string c, string p, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> LoginAsync(string e, string p, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> LoginWithCodeAsync(string e, string c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> ForgotPasswordAsync(string e, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> ResetPasswordAsync(string e, string c, string p, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult<DeviceAuthorizationDto>> StartDeviceAuthorizationAsync(CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult<DevicePollDto>> PollDeviceAuthorizationAsync(CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> CancelDeviceAuthorizationAsync() => throw new NotSupportedException();
        public Task<OperationResult> LogoutAsync(CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult<IReadOnlyList<AuthSessionInfoDto>>> ListSessionsAsync(CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> RevokeSessionAsync(string s, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> RevokeAllSessionsAsync(bool k, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult> DeleteAccountAsync(string? p, string? c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<OperationResult<ClientUpdateDto?>> CheckForUpdateAsync(CancellationToken t = default) => throw new NotSupportedException();
    }
}

/// <summary>N8：sync.stream 的 change 过滤、防抖、补跑与重连策略；自动备份关闭以隔离定时器影响。</summary>
public sealed class SyncStreamTests
{
    private static readonly Guid TaskId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Uri Server = new("https://sync.example.com/");

    private sealed class Fixture
    {
        public FakeAuthApi Auth { get; } = new();
        public FakeSyncTransport Transport { get; } = new();
        public FakeTaskTransferApi Tasks { get; } = new();
        public FakeSyncStore Store { get; } = new();
        public FakeTaskChangeSource Changes { get; } = new();
        public FakeSettings Settings { get; } = new();
        public Diagnostics Diagnostics { get; } = new();
        public ManualTimeProvider Clock { get; } = new();
        public SyncModule Module { get; private set; } = null!;

        public async Task<Fixture> StartAsync(bool streamDeclared = true, TimeSpan? stateInterval = null)
        {
            Settings.Values["sync.autoSyncEnabled"] = false;
            Store.Epoch = "epoch";
            Store.Cursor = 1000;
            var task = new TaskItemDto(TaskId, "任务", "", false,
                new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero), 7);
            Tasks.Tasks.Add(task);
            Store.AddTask(task);
            Transport.StreamDeclared = streamDeclared;
            Module = new SyncModule(new(Auth, Transport, Tasks, Store, Settings, new Gate(), Diagnostics, Clock: Clock, TaskChanges: Changes));
            if (stateInterval is { } interval) Module.StreamStateInterval = interval;
            await Module.ActivateAsync();
            await Settings.ApplySourcesAsync();
            return this;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("等待超时：" + because);
            await Task.Delay(10);
        }
    }

    private static async Task AdvanceUntilAsync(ManualTimeProvider clock, Func<bool> condition, string because, int maxSeconds = 8)
    {
        for (var second = 0; second < maxSeconds && !condition(); second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
        Assert.True(condition(), because);
    }

    private static async Task<Fixture> ConnectedAsync(bool streamDeclared = true)
    {
        var fixture = await new Fixture().StartAsync(streamDeclared);
        if (streamDeclared) await WaitUntilAsync(() => fixture.Transport.LastStream is not null, "实时连接应建立");
        return fixture;
    }

    [Fact]
    public async Task Hello_triggers_one_full_sync_and_remote_change_runs_after_500ms_debounce()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;

        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");

        stream.PushChange(originDeviceId: "other-device", cursor: 2000);
        await Task.Delay(100);
        Assert.Equal(1, fixture.Transport.Pulls); // 防抖未到期前不能触发

        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.Pulls == 2, "远端 change 防抖后应触发一次常规同步");

        Assert.Equal("access-token", fixture.Transport.LastToken);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Change_from_this_device_or_stale_cursor_does_not_trigger_sync()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        var signalTimeout = TimeSpan.FromSeconds(5);
        stream.PushHello();
        await fixture.Transport.PullSignal.WaitForAsync(1).WaitAsync(signalTimeout);
        // 等这一轮 pull 的游标落盘再推 change：push 回执会先把本地游标改成 revision，
        // 在 ApplyChanges 提交 1000 之前的窗口里任何 change 都会被误判为远端前进。
        await fixture.Store.ApplySignal.WaitForAsync(1).WaitAsync(signalTimeout);
        var cursorReads = fixture.Store.CursorReadSignal.Count;

        // 本机发起的变更由 push 回执立即确认，不需要再拉一轮。
        stream.PushChange(originDeviceId: fixture.Auth.DeviceId.ToString("N"), cursor: 2000);
        // cursor 未前进（等于本地 1000）的远端通知也不应触发。
        stream.PushChange(originDeviceId: "other-device", cursor: 1000);
        // 同游标的哨兵帧：等订阅循环读到它，说明前两条 change 已经进入过滤流程；不靠真实延时。
        stream.PushChange(originDeviceId: "other-device", cursor: 1000);
        await fixture.Store.CursorReadSignal.WaitForAsync(cursorReads + 2).WaitAsync(signalTimeout);

        // 受控时钟推进：若错误的 change 入队，订阅同步循环的 500ms 防抖会拉出第二轮。
        // 用 Yield 让出线程等同步循环消费队列并注册计时器，不使用真实延时。
        for (var second = 0; second < 200; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Assert.Equal(1, fixture.Transport.Pulls);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Reconnect_waits_for_backoff_and_runs_one_full_sync_on_success()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");
        Assert.Equal(1, fixture.Transport.StreamConnects);

        stream.Close(1000);
        // 首次退避 1s±20%：0.7s 时还不能重连。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(700));
        await Task.Delay(50);
        Assert.Equal(1, fixture.Transport.StreamConnects);

        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StreamConnects == 2, "断线应按退避重连");
        // 重连成功即补一次完整同步（不依赖再次收到 hello）。
        await WaitUntilAsync(() => fixture.Transport.Pulls == 2, "重连成功后应完整同步一次");
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Server_without_stream_feature_is_never_connected()
    {
        var fixture = await ConnectedAsync(streamDeclared: false);
        await Task.Delay(100);

        Assert.True(fixture.Transport.StreamSupportsChecks >= 1);
        Assert.Equal(0, fixture.Transport.StreamConnects);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Disconnected_state_advance_runs_one_full_sync_after_poll()
    {
        var fixture = await new Fixture().StartAsync(streamDeclared: false, stateInterval: TimeSpan.FromSeconds(1));

        // 第一轮查询未发现服务端前进：不能凭“未连通”就盲目同步。
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 1, "断流时应开始状态轮询");
        Assert.Equal(0, fixture.Transport.Pushes);
        Assert.Equal(0, fixture.Transport.Pulls);

        // 服务端 cursor 前进：下一轮轮询应排一次先推 outbox、再拉的完整同步。
        fixture.Transport.State = new(2, "epoch", "2000", null);
        fixture.Transport.PullPage = new([], 2000, false, 0, "epoch");
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 2, "状态前进后应轮询到", maxSeconds: 16);
        await fixture.Transport.PullSignal.WaitForAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Store.ApplySignal.WaitForAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Transport.Pushes);
        Assert.Equal(1, fixture.Transport.Pulls);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Disconnected_unchanged_state_does_not_request_sync()
    {
        var fixture = await new Fixture().StartAsync(streamDeclared: false, stateInterval: TimeSpan.FromSeconds(1));
        fixture.Transport.State = new(2, "epoch", "1000", null);

        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 3, "断流时应持续轮询状态");

        Assert.Equal(0, fixture.Transport.Pushes);
        Assert.Equal(0, fixture.Transport.Pulls);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task State_query_failure_backs_off_then_retries_without_sync_failure()
    {
        var fixture = await new Fixture().StartAsync(streamDeclared: false, stateInterval: TimeSpan.FromSeconds(1));
        fixture.Transport.StateFailure = new(SyncErrorCodes.NetworkUnavailable, "offline");

        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 2, "状态查询失败后应按既有退避重试", maxSeconds: 10);
        Assert.Equal(0, fixture.Transport.Pushes);
        Assert.Equal(0, fixture.Transport.Pulls);
        // 查询失败不能写进同步状态或诊断，手动同步不受影响。
        Assert.Empty(fixture.Diagnostics.Reported);

        // 恢复后状态前进，退避重试成功即补一次完整同步。
        fixture.Transport.StateFailure = null;
        fixture.Transport.State = new(2, "epoch", "2000", null);
        fixture.Transport.PullPage = new([], 2000, false, 0, "epoch");
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 3, "退避重试应继续轮询", maxSeconds: 16);
        await fixture.Transport.PullSignal.WaitForAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Store.ApplySignal.WaitForAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Transport.Pushes);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Signing_out_stops_state_polling()
    {
        var fixture = await new Fixture().StartAsync(streamDeclared: false, stateInterval: TimeSpan.FromSeconds(1));
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StateQueries >= 1, "断流时应开始状态轮询");

        fixture.Auth.State = AuthState.SignedOut(Server);
        fixture.Auth.Raise();
        var baseline = fixture.Transport.StateQueries;

        // 继续推进受控时钟：登出后即使间隔到点也不能再发状态查询。
        for (var second = 0; second < 6; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            for (var spin = 0; spin < 8; spin++) await Task.Yield();
        }

        Assert.Equal(baseline, fixture.Transport.StateQueries);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Changes_during_a_running_sync_are_coalesced_into_one_extra_run()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Transport.BeforePull = () => barrier.Task;

        stream.PushChange(originDeviceId: "other-device", cursor: 2000);
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.Pulls == 2, "首个 change 应开始同步（卡在拉取闸门）");

        // 同步进行中又来了两条通知：只标脏，结束后合并补跑一次。
        stream.PushChange(originDeviceId: "other-device", cursor: 3000);
        stream.PushChange(originDeviceId: "other-device", cursor: 4000);
        barrier.SetResult();
        await Task.Delay(100);

        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.Pulls == 3, "同步期间的变更应补跑一轮");
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        Assert.Equal(3, fixture.Transport.Pulls);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Token_invalid_close_refreshes_once_then_stops_after_second_4001()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");
        var tokensBefore = fixture.Auth.TokenRequests;

        stream.Close(4001);
        await AdvanceUntilAsync(fixture.Clock, () => fixture.Transport.StreamConnects == 2, "4001 后应刷新令牌并重连一次");
        Assert.True(fixture.Auth.TokenRequests > tokensBefore, "4001 应额外请求访问令牌");

        fixture.Transport.LastStream!.Close(4001);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(2, fixture.Transport.StreamConnects);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Protocol_unsupported_close_stops_the_subscription()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");

        stream.Close(4002);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(1, fixture.Transport.StreamConnects);
        await fixture.Module.StopAsync();
    }

    [Fact]
    public async Task Signing_out_disposes_the_connection_immediately()
    {
        var fixture = await ConnectedAsync();
        var stream = fixture.Transport.LastStream!;
        stream.PushHello();
        await WaitUntilAsync(() => fixture.Transport.Pulls == 1, "hello 后应完整同步一次");

        fixture.Auth.State = AuthState.SignedOut(Server);
        fixture.Auth.Raise();
        await WaitUntilAsync(() => stream.Disposals >= 1, "退出登录应立即断开实时连接");
        Assert.Equal(1, fixture.Transport.StreamConnects);
        await fixture.Module.StopAsync();
    }
}
