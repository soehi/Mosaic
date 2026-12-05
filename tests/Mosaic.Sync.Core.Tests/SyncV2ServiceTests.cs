using System.Reflection;
using System.Text.Json;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Sync.Core;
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
    public async Task Refresh_item_not_found_allows_editing()
    {
        // 从未上传过的本地任务：服务端 GET 返回 404 sync.item_not_found，本地是权威，放行编辑。
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            ItemResult = OperationResult<SyncItemResponse>.Failure(new("sync.item_not_found", "项目从未存在。")),
        };
        var service = Create(store, transport);
        var result = await service.RefreshTaskForEditAsync(Id);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.False(result.Value);
    }

    [Fact]
    public async Task Refresh_deleted_tombstone_blocks_editing()
    {
        // 服务端已删除（200 + deleted=true 墓碑）仍阻止编辑，给出独立的“已在其他设备删除”错误码。
        var store = new Store(); await store.AddAsync();
        var transport = new Transport
        {
            ItemResult = OperationResult<SyncItemResponse>.Success(
                new SyncItemResponse(new SyncAuthoritative("task", "task." + Id.ToString("D"), 2, true, null, [], 2), "epoch")),
        };
        var service = Create(store, transport);
        var result = await service.RefreshTaskForEditAsync(Id);
        Assert.False(result.IsSuccess);
        Assert.Equal("sync.item_deleted", result.Error!.Code);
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
    private static SyncService Create(Store store, Transport transport)
    {
        var auth = new Auth();
        var type = Type.GetType("Mosaic.Sync.Core.Internal.SyncService, Mosaic.Sync.Core")!;
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(c => c.GetParameters().Length == 8 && c.GetParameters()[0].ParameterType == typeof(IAuthApi));
        var fakeTasks = new FakeTaskTransfer();
        foreach (var record in store.ListItemsAsync().Result.Value) fakeTasks.Tasks.Add(record.Task);
        var service = constructor.Invoke([auth, transport, store, TimeProvider.System, null, null, null, fakeTasks]);
        return new SyncService(service);
    }
    private sealed class FakeTaskTransfer : ITaskTransferApi
    {
        public List<TaskItemDto> Tasks { get; } = [];
        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ExportAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));
        public Task<OperationResult> ReplaceAllAsync(IReadOnlyList<TaskItemDto> tasks, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ExportAttachmentsAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success([]));
        public Task<OperationResult<TaskAttachmentExportDto>> OpenAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult> ImportAttachmentAsync(TaskAttachmentDto attachment, string sourcePath, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult> DeleteAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult<int>> RemoveAttachmentsNotInAsync(IReadOnlyCollection<Guid> keepIds, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<int>.Success(0));
        public Task<OperationResult<int>> SweepOrphanAttachmentsAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<int>.Success(0));
    }
    private sealed class SyncService(object inner)
    {
        public Task<OperationResult<SyncRunSummary>> SynchronizeAsync() => (Task<OperationResult<SyncRunSummary>>)inner.GetType().GetMethod("SynchronizeAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync() => (Task<OperationResult<RestoreSummary>>)inner.GetType().GetMethod("DownloadAndReplaceAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<SyncRunSummary>> UploadTasksAsync() => (Task<OperationResult<SyncRunSummary>>)inner.GetType().GetMethod("UploadTasksAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<SyncStatus>> GetStatusAsync() => (Task<OperationResult<SyncStatus>>)inner.GetType().GetMethod("GetStatusAsync")!.Invoke(inner, [CancellationToken.None])!;
        public Task<OperationResult<bool>> RefreshTaskForEditAsync(Guid id) => (Task<OperationResult<bool>>)inner.GetType().GetMethod("RefreshTaskForEditAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(inner, [id, CancellationToken.None])!;
    }
    private sealed class Transport : ISyncTransport
    {
        public bool Offline; public bool MigrationRequiredOnce; public string Outcome = "applied"; public int Pulls; public int Snapshots; public OperationError? PullError; public List<string> Calls = []; public List<SyncCommand> Commands = []; public string? ArchiveId; public int MinClientProtocol = 2;
        public Action? BeforeReceipt { get; set; }
        public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint e, string t, CancellationToken c = default) => Result(new SyncCapabilities(2, MinClientProtocol, "epoch", "ready", [], false, "test"));
        public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint e, string t, string d, SyncCommand command, CancellationToken c = default)
        {
            Calls.Add("push"); Commands.Add(command);
            if (Offline) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("SYNC_NETWORK", "offline")));
            if (MigrationRequiredOnce) { MigrationRequiredOnce = false; return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("sync.migration_required", "migrate"))); }
            var item = new SyncAuthoritative(command.Kind, command.Key, command.BaseServerRevision + 1, command.Deleted, command.Payload, []);
            BeforeReceipt?.Invoke();
            return Result(new SyncCommandResult(2, Outcome, false, new(command.ClientOperationId, "digest", Outcome, item.ServerRevision, "1", "1", null, []), "1", "1", [item], null, "epoch"));
        }
        public OperationResult<SyncItemResponse>? ItemResult;
        public Task<OperationResult<SyncItemResponse>> GetTaskAsync(ServerEndpoint e, string t, Guid taskId, long? version, CancellationToken c = default) =>
            Task.FromResult(ItemResult ?? OperationResult<SyncItemResponse>.Failure(new(ErrorCodes.CapabilityUnavailable, "no item")));
        public Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint e, string t, string id, CancellationToken c = default) => throw new NotImplementedException();
        public string? LastPullAfter;
        public Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint e, string t, string d, string after, string epoch, int limit, CancellationToken c = default) { Pulls++; Calls.Add("pull"); LastPullAfter = after; return PullError is null ? Result(new SyncPage([], long.Parse(after), false, 0, epoch)) : Task.FromResult(OperationResult<SyncPage>.Failure(PullError)); }
        public Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint e, string t, string d, CancellationToken c = default) { Calls.Add("snapshot"); Snapshots++; return Result(Snapshot); }
        public Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint e, string t, string id, CancellationToken c = default) => Result(Snapshot);
        public SyncSnapshot Snapshot { get; set; } = new("s", 1, "epoch", "0", "0", [], []);
        public Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint e, string t, string archiveId, CancellationToken c = default) { Calls.Add("import"); return Result(new SyncMigrationResult("epoch", 0, 0, 0, false)); }
        public Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint e, string t, string d, object[] items, CancellationToken c = default) { Calls.Add("archive"); ArchiveId = "archive-1"; Assert.NotEmpty(items); return Result("archive-1"); }
        private static Task<OperationResult<T>> Result<T>(T value) => Task.FromResult(OperationResult<T>.Success(value));
    }
    private sealed class Store : ILocalSyncStore, ISyncOutboxQuarantine
    {
        private readonly List<TaskSyncRecord> _records = []; private readonly List<TaskSyncPending> _pending = [];
        public bool ProtectPending; public int ConflictCount; public long Revision; public List<TaskSyncPending> Quarantined { get; } = [];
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
        /// <summary>模拟历史恢复：任务投影被删掉，但仍留下待发 outbox 项。</summary>
        public void DropProjection() => _records.Clear();
        public Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken t = default) => Task.FromResult(OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(_records));
        public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> Pending() => Task.FromResult(OperationResult<IReadOnlyList<TaskSyncPending>>.Success(_pending));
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
        public Task<OperationResult> MarkPushedAsync(string id, long revision, long? taskVersion, CancellationToken t = default)
        {
            Revision = revision;
            var pending = _pending.FirstOrDefault(p => p.OperationId == id);
            _pending.RemoveAll(p => p.OperationId == id);
            if (pending is not null)
            {
                var index = _records.FindIndex(r => "task." + r.Task.Id == pending.Key);
                if (index >= 0) _records[index] = _records[index] with { ServerRevision = revision, SourceOperation = id, TaskVersion = taskVersion };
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
        public Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> r, long c, string e, string? snapshotId, CancellationToken t = default) { if (ProtectPending && _pending.Count > 0) ConflictCount++; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> QuarantinePendingAsync(TaskSyncPending pending, string reason, CancellationToken t = default)
        {
            Quarantined.Add(pending); ConflictCount++;
            _pending.RemoveAll(p => p.OperationId == pending.OperationId);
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
    }
}
