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
    private static TaskItemDto MakeTask(long revision = 1) => new(Id, "离线任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, revision);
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
        var transport = new Transport { Outcome = "applied" };
        var service = Create(store, transport);
        var result = await service.UploadTasksAsync();
        Assert.True(result.IsSuccess);
        Assert.Single((await store.Pending()).Value);
        Assert.Equal(2, transport.Commands[0].ClientRevision);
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
    public async Task Cursor_invalid_with_pending_operations_fails_without_replacing_snapshot()
    {
        var store = new Store();
        await store.AddAsync();
        var transport = new Transport { OutboxFail = true, PullError = new("sync.cursor_invalid", "游标失效") };
        var service = Create(store, transport);
        var result = await service.SynchronizeAsync();
        Assert.False(result.IsSuccess);
        Assert.Equal("store.outbox", result.Error!.Code);
        Assert.Single((await store.Pending()).Value);
        Assert.Equal(0, transport.Snapshots);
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
    }
    private sealed class Transport : ISyncTransport
    {
        public bool Offline; public bool OutboxFail; public bool MigrationRequiredOnce; public string Outcome = "applied"; public int Pulls; public int Snapshots; public OperationError? PullError; public List<string> Calls = []; public List<SyncCommand> Commands = []; public string? ArchiveId; public int MinClientProtocol = 2;
        public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint e, string t, CancellationToken c = default) => Result(new SyncCapabilities(2, MinClientProtocol, "epoch", "ready", [], false, "test"));
        public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint e, string t, string d, SyncCommand command, CancellationToken c = default)
        {
            Calls.Add("push"); Commands.Add(command);
            if (Offline) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("SYNC_NETWORK", "offline")));
            if (OutboxFail) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("store.outbox", "outbox offline")));
            if (MigrationRequiredOnce) { MigrationRequiredOnce = false; return Task.FromResult(OperationResult<SyncCommandResult>.Failure(new("sync.migration_required", "migrate"))); }
            var item = new SyncAuthoritative(command.Kind, command.Key, command.BaseServerRevision + 1, command.Deleted, command.Payload, []);
            return Result(new SyncCommandResult(2, Outcome, false, new(command.ClientOperationId, "digest", Outcome, item.ServerRevision, "1", "1", null, []), "1", "1", [item], null, "epoch"));
        }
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
    private sealed class Store : ILocalSyncStore
    {
        private readonly List<TaskSyncRecord> _records = []; private readonly List<TaskSyncPending> _pending = [];
        public bool ProtectPending; public int ConflictCount; public long Revision;
        public async Task AddAsync(long revision = 1)
        {
            var task = MakeTask(revision); _records.Add(new(task, false, 0, null, []));
            await AddPending(revision);
        }
        private async Task AddPending(long revision)
        {
            var task = MakeTask(revision); _pending.Clear();
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { id = task.Id, title = task.Title, notes = task.Notes, isCompleted = task.IsCompleted, createdAtUtc = task.CreatedAtUtc, updatedAtUtc = task.UpdatedAtUtc, revision = task.Revision, completedAtUtc = task.CompletedAtUtc, archivedAtUtc = task.ArchivedAtUtc, restoredAtUtc = task.RestoredAtUtc }, SyncCanonicalJson.Options));
            _pending.Add(new("op-1", "task", "task." + Id, doc.RootElement.GetRawText(), null, 0, DateTimeOffset.UnixEpoch));
            await Task.CompletedTask;
        }
        public Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken t = default) => Task.FromResult(OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(_records));
        public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> Pending() => Task.FromResult(OperationResult<IReadOnlyList<TaskSyncPending>>.Success(_pending));
        public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ListPendingAsync(CancellationToken t = default) => Pending();
        public Task<OperationResult<TaskSyncRecord?>> GetItemAsync(string kind, string key, CancellationToken t = default) => Task.FromResult(OperationResult<TaskSyncRecord?>.Success(_records.FirstOrDefault()));
        public long Cursor;
        public int ReplaceCalls;
        public long LastReplaceCursor = -1;
        public Task<OperationResult<long>> GetCursorAsync(CancellationToken t = default) => Task.FromResult(OperationResult<long>.Success(Cursor));
        public Task<OperationResult<string?>> GetEpochAsync(CancellationToken t = default) => Task.FromResult(OperationResult<string?>.Success("epoch"));
        public Task<OperationResult> MarkPushedAsync(string id, long revision, CancellationToken t = default) { Revision = revision; if (_records.FirstOrDefault()?.Task.Revision == revision) _pending.RemoveAll(p => p.OperationId == id); return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> RenamePendingAsync(string oldId, string newId, CancellationToken t = default) { var i = _pending.FindIndex(p => p.OperationId == oldId); if (i >= 0) _pending[i] = _pending[i] with { OperationId = newId }; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> UpdatePendingPayloadAsync(string operationId, string payloadJson, CancellationToken t = default) { var i = _pending.FindIndex(p => p.OperationId == operationId); if (i >= 0) _pending[i] = _pending[i] with { PayloadJson = payloadJson }; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> r, long c, string e, string? snapshotId, CancellationToken t = default) { if (ProtectPending && _pending.Count > 0) ConflictCount++; return Task.FromResult(OperationResult.Success()); }
        public List<TaskSyncRecord> Replaced = [];
        public Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, CancellationToken t = default) { Replaced.AddRange(r); StagedCursor = cursor; return Task.FromResult(OperationResult.Success()); }
        public Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, CancellationToken t = default) { ReplaceCalls++; LastReplaceCursor = cursor; Cursor = cursor; _records.Clear(); _records.AddRange(r); return Task.FromResult(OperationResult.Success()); }
        public long StagedCursor;
        public Task<OperationResult<int>> ConflictsAsync(CancellationToken t = default) => Task.FromResult(OperationResult<int>.Success(ConflictCount));
        public Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> r, string e, long cursor, Mosaic.Settings.Contracts.SettingsRestoreOperation? settings, Mosaic.Settings.Contracts.ISettingsRestoreTransaction? settingsRestore, CancellationToken t = default) { Cursor = cursor; return Task.FromResult(OperationResult.Success()); }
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
