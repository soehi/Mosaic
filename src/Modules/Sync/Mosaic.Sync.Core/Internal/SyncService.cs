using Mosaic.Settings.Contracts;
using System.Text.Json;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Sync.Core.Internal;

/// <summary>
/// Durable outbox push precedes pull. No local row is removed for transport or
/// protocol failures; committed, conflict and pull updates are explicit transactions.
/// </summary>
internal sealed class SyncService(
    IAuthApi auth,
    ISyncTransport transport,
    ILocalSyncStore store,
    TimeProvider clock,
    ISettingsApi? settings = null,
    ISettingsRestoreTransaction? settingsRestore = null,
    ISettingsRestoreValidator? settingsValidator = null,
    ITaskTransferApi? tasks = null) : ISyncApi
{
    private const string OrphanPendingCode = "sync.orphan_pending";
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private SyncStatus _status = new(false, 0, 0, 0, null, null, null, null);
    public SyncState State { get; private set; } = new(false, null, null);
    public event EventHandler? StateChanged;
    public event Action<SyncStatus>? StatusChanged;

    public void RaiseForAuthChange() { State = State with { LatestSnapshot = null }; StateChanged?.Invoke(this, EventArgs.Empty); }
    public async Task<OperationResult<BackupUploadResult>> UploadAsync(bool includeSettings, CancellationToken token = default)
    {
        var result = await SynchronizeAsync(token).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult<BackupUploadResult>.Success(new(result.Value.Pushed, 0, 0)) : OperationResult<BackupUploadResult>.Failure(result.Error!);
    }
    public async Task<OperationResult<BackupSnapshotDto?>> RefreshLatestAsync(CancellationToken token = default)
    {
        if (auth.State.Server is null) return OperationResult<BackupSnapshotDto?>.Success(null);
        var access = await auth.GetAccessTokenAsync(token).ConfigureAwait(false);
        if (!access.IsSuccess) return OperationResult<BackupSnapshotDto?>.Failure(access.Error!);
        var snapshot = await transport.CreateSnapshotAsync(new(auth.State.Server), access.Value, DeviceId, token).ConfigureAwait(false);
        if (!snapshot.IsSuccess) return OperationResult<BackupSnapshotDto?>.Failure(snapshot.Error!);
        var dto = new BackupSnapshotDto(snapshot.Value.SnapshotId, clock.GetUtcNow(), snapshot.Value.Items.Count, 0, ParseCursorOrZero(snapshot.Value.Cursor));
        State = State with { LatestSnapshot = dto }; StateChanged?.Invoke(this, EventArgs.Empty);
        return OperationResult<BackupSnapshotDto?>.Success(dto);
    }

    public Task<OperationResult<SyncRunSummary>> SynchronizeAsync(CancellationToken token = default) => RunAsync(false, token);
    public Task<OperationResult<SyncRunSummary>> UploadTasksAsync(CancellationToken token = default) => RunAsync(true, token);
    public async Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync(CancellationToken token = default)
    {
        if (auth.State.Status != AuthStatus.SignedIn || auth.State.Server is null)
            return OperationResult<RestoreSummary>.Failure(new(SyncErrorCodes.NotSignedIn, "请先登录账号。"));
        var access = await auth.GetAccessTokenAsync(token).ConfigureAwait(false);
        if (!access.IsSuccess) return OperationResult<RestoreSummary>.Failure(access.Error!);
        var snapshot = await transport.CreateSnapshotAsync(new(auth.State.Server), access.Value, DeviceId, token).ConfigureAwait(false);
        if (!snapshot.IsSuccess) return OperationResult<RestoreSummary>.Failure(snapshot.Error!);
        var records = Records(snapshot.Value.Items);
        if (!records.IsSuccess) return OperationResult<RestoreSummary>.Failure(records.Error!);
        // 快照的 epoch 与 cursor 是同一对坐标：恢复后必须一起落库，否则下一次 pull 会从 0 开始并反复触发整包重建。
        if (!TryParseCursor(snapshot.Value.Cursor, out var snapshotCursor))
            return OperationResult<RestoreSummary>.Failure(new(SyncErrorCodes.SnapshotInvalid, "服务器快照游标无效。"));
        var settingsOperation = snapshot.Value.Settings is null ? null
            : new SettingsRestoreOperation(snapshot.Value.SnapshotId, snapshot.Value.Settings);
        if (settingsOperation is not null)
        {
            if (settings is null || settingsRestore is null || settingsValidator is null)
                return OperationResult<RestoreSummary>.Failure(new(SyncErrorCodes.SettingsInvalid, "设置恢复事务不可用，旧数据未修改。"));
            var prepared = await settingsRestore.PrepareAsync(settingsOperation, settings, settingsValidator, token).ConfigureAwait(false);
            if (!prepared.IsSuccess) return OperationResult<RestoreSummary>.Failure(prepared.Error!);
            settingsOperation = prepared.Value;
        }
        var staged = await store.PrepareRestoreAsync(records.Value, snapshot.Value.Epoch, snapshotCursor, token).ConfigureAwait(false);
        if (!staged.IsSuccess)
        {
            if (settingsOperation is not null) await settingsRestore!.RollbackAsync(token).ConfigureAwait(false);
            return OperationResult<RestoreSummary>.Failure(staged.Error!);
        }
        var committed = await store.CommitRestoreAsync(records.Value, snapshot.Value.Epoch, snapshotCursor, settingsOperation, settingsRestore, token).ConfigureAwait(false);
        if (!committed.IsSuccess) return OperationResult<RestoreSummary>.Failure(committed.Error!);
        var summary = new RestoreSummary(records.Value.Count, settingsOperation?.Values.Count ?? 0, snapshot.Value.Attachments.Count);
        State = State with { LastRestore = summary }; StateChanged?.Invoke(this, EventArgs.Empty);
        return OperationResult<RestoreSummary>.Success(summary);
    }
    public Task<OperationResult<SyncStatus>> GetStatusAsync(CancellationToken token = default) => Task.FromResult(OperationResult<SyncStatus>.Success(_status));

    private async Task<OperationResult<SyncRunSummary>> RunAsync(bool pushOnly, CancellationToken token)
    {
        await _mutex.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (auth.State.Status != AuthStatus.SignedIn || auth.State.Server is null)
                return OperationResult<SyncRunSummary>.Failure(new(SyncErrorCodes.NotSignedIn, "请先登录账号。离线操作已保存在本机队列中。"));
            Publish(_status with { IsRunning = true, LastAttemptAtUtc = clock.GetUtcNow(), LastError = null });
            var access = await auth.GetAccessTokenAsync(token).ConfigureAwait(false);
            if (!access.IsSuccess) return Failed<SyncRunSummary>(access.Error!);
            var endpoint = new ServerEndpoint(auth.State.Server);
            var capabilities = await transport.CapabilitiesAsync(endpoint, access.Value, token).ConfigureAwait(false);
            if (!capabilities.IsSuccess) return Failed<SyncRunSummary>(capabilities.Error!);
            // 服务器升级后协议参数以 capability 为准；旧客户端必须明确提示更新，而不是带旧参数反复失败。
            if (capabilities.Value.Protocol != 2 || capabilities.Value.MinClientProtocol > 2)
                return Failed<SyncRunSummary>(new(SyncErrorCodes.ClientUpdateRequired, "服务器已更新，请安装新版客户端后再同步。"));
            if (capabilities.Value.LegacyWritesAccepted)
                return Failed<SyncRunSummary>(new(SyncErrorCodes.Disabled, "服务端不支持 v2 同步，本地数据未删除。"));
            var pending = await store.ListPendingAsync(token).ConfigureAwait(false);
            if (!pending.IsSuccess) return Failed<SyncRunSummary>(pending.Error!);
            var pushed = 0; var conflicts = 0;
            foreach (var item in pending.Value.ToArray())
            {
                var command = await BuildCommandAsync(item, token).ConfigureAwait(false);
                if (!command.IsSuccess)
                {
                    // 历史恢复/重建可能只留下 outbox 项却删掉了任务行。该项已无法从本地重建命令，
                    // 转为终止冲突并清出队列，避免每一轮同步都在同一条目上永久失败。
                    if (command.Error!.Code == OrphanPendingCode && store is ISyncOutboxQuarantine quarantine)
                    {
                        var reason = $"本地任务记录已不存在，队列项 {item.OperationId} 转为终止冲突（{item.Key}）。";
                        var quarantined = await quarantine.QuarantinePendingAsync(item, reason, token).ConfigureAwait(false);
                        // 冲突行由 store 持久化，ConflictCount 从 store.ConflictsAsync 统计，这里不重复累计。
                        if (!quarantined.IsSuccess) return Failed<SyncRunSummary>(quarantined.Error!);
                        continue;
                    }
                    return Failed<SyncRunSummary>(command.Error!);
                }
                var result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                // First contact with a legacy server state: the server demands a controlled
                // migration before accepting any v2 command. Archive the local task list as
                // a legacy snapshot, import the archived snapshot into the authoritative
                // state, then retry this command once — all before anything else is sent.
                if (!result.IsSuccess && result.Error!.Code == "sync.migration_required")
                {
                    if (tasks is null) return Failed<SyncRunSummary>(result.Error!);
                    var exported = await tasks.ExportAllAsync(token).ConfigureAwait(false);
                    if (!exported.IsSuccess) return Failed<SyncRunSummary>(exported.Error!);
                    var items = exported.Value.Select(task => (object)new
                    {
                        kind = "task",
                        key = "task." + task.Id,
                        revision = task.Revision,
                        payload = task,
                    }).ToArray();
                    var archived = await transport.UploadLegacySnapshotAsync(endpoint, access.Value, DeviceId, items, token).ConfigureAwait(false);
                    if (!archived.IsSuccess) return Failed<SyncRunSummary>(archived.Error!);
                    var imported = await transport.ImportLegacyAsync(endpoint, access.Value, archived.Value, token).ConfigureAwait(false);
                    if (!imported.IsSuccess) return Failed<SyncRunSummary>(imported.Error!);
                    result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                }
                if (!result.IsSuccess) return Failed<SyncRunSummary>(result.Error!);
                if (result.Value.Outcome == "applied")
                {
                    var current = await store.GetItemAsync("task", item.Key, token).ConfigureAwait(false);
                    // A late response for an older operation must not clear a newer outbox entry.
                    if (current.IsSuccess && current.Value?.Task.Revision == command.Value.ClientRevision)
                    {
                        var marked = await store.MarkPushedAsync(command.Value.ClientOperationId, result.Value.Receipt.ServerRevision, token).ConfigureAwait(false);
                        if (!marked.IsSuccess) return Failed<SyncRunSummary>(marked.Error!);
                    }
                    pushed++;
                }
                else if (result.Value.Outcome == "conflict") conflicts++;
            }
            var pulled = 0;
            if (!pushOnly)
            {
                while (true)
                {
                    var cursor = await store.GetCursorAsync(token).ConfigureAwait(false);
                    if (!cursor.IsSuccess) return Failed<SyncRunSummary>(cursor.Error!);
                    var epoch = await store.GetEpochAsync(token).ConfigureAwait(false);
                    if (!epoch.IsSuccess) return Failed<SyncRunSummary>(epoch.Error!);
                    if (string.IsNullOrEmpty(epoch.Value))
                    {
                        var rebuilt = await RebuildFromSnapshotAsync(endpoint, access.Value, snapshot => store.ReplaceSnapshotAsync(snapshot.Records, snapshot.Epoch, snapshot.Cursor, token), token).ConfigureAwait(false);
                        if (!rebuilt.IsSuccess) return Failed<SyncRunSummary>(rebuilt.Error!);
                        pulled += rebuilt.Value;
                        break;
                    }
                    var page = await transport.PullAsync(endpoint, access.Value, DeviceId, cursor.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), epoch.Value, 200, token).ConfigureAwait(false);
                    if (!page.IsSuccess)
                    {
                        // The cursor was pruned or belongs to another epoch. Rebuild the local
                        // projection from a self-contained server snapshot; never clear the
                        // durable outbox on the way (ReplaceSnapshotAsync is store-owned).
                        if (page.Error!.Code is not (SyncErrorCodes.CursorInvalid or "sync.cursor_reset"))
                            return Failed<SyncRunSummary>(page.Error!);
                        // 410/游标重置：按 docs/sync-recovery-plan.md「保留 outbox，重建 v2 快照」处理，
                        // 待发操作留在本地，重建后由后续推送按冲突流程对账。
                        var rebuilt = await RebuildFromSnapshotAsync(endpoint, access.Value, snapshot => store.ReplaceSnapshotAsync(snapshot.Records, snapshot.Epoch, snapshot.Cursor, token), token).ConfigureAwait(false);
                        if (!rebuilt.IsSuccess) return Failed<SyncRunSummary>(rebuilt.Error!);
                        pulled += rebuilt.Value;
                        break;
                    }
                    if (page.Value.NextCursor < cursor.Value || page.Value.Epoch != epoch.Value)
                        return Failed<SyncRunSummary>(new(SyncErrorCodes.CursorReset, "同步响应游标或 epoch 倒退，未应用。"));
                    var pageRecords = Records(page.Value.Items);
                    if (!pageRecords.IsSuccess) return Failed<SyncRunSummary>(pageRecords.Error!);
                    var applied = await store.ApplyChangesAsync(pageRecords.Value, page.Value.NextCursor, page.Value.Epoch, page.Value.SnapshotId, token).ConfigureAwait(false);
                    if (!applied.IsSuccess) return Failed<SyncRunSummary>(applied.Error!);
                    pulled += pageRecords.Value.Count;
                    if (!page.Value.HasMore || page.Value.Items.Count == 0) break;
                }
            }
            var pendingAfter = await store.ListPendingAsync(token).ConfigureAwait(false);
            var conflictCount = await store.ConflictsAsync(token).ConfigureAwait(false);
            var currentCursor = await store.GetCursorAsync(token).ConfigureAwait(false);
            Publish(_status with { IsRunning = false, PendingOperations = pendingAfter.Value?.Count ?? pending.Value.Count, ConflictCount = conflictCount.IsSuccess ? conflictCount.Value + conflicts : conflicts, Cursor = currentCursor.IsSuccess ? currentCursor.Value : 0, LastSuccessAtUtc = clock.GetUtcNow() });
            return OperationResult<SyncRunSummary>.Success(new(pushed, pulled, conflicts, false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Publish(_status with { IsRunning = false, LastError = ErrorCodes.Canceled });
            State = State with { IsBusy = false }; StateChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult<SyncRunSummary>.Failure(new(ErrorCodes.Canceled, "同步已取消。"));
        }
        finally { _mutex.Release(); }
    }

    private async Task<OperationResult<int>> RebuildFromSnapshotAsync(
        ServerEndpoint endpoint,
        string accessToken,
        Func<(IReadOnlyList<TaskSyncRecord> Records, string Epoch, long Cursor), Task<OperationResult>> replace,
        CancellationToken token)
    {
        var snapshot = await transport.CreateSnapshotAsync(endpoint, accessToken, DeviceId, token).ConfigureAwait(false);
        if (!snapshot.IsSuccess) return OperationResult<int>.Failure(snapshot.Error!);
        var records = Records(snapshot.Value.Items);
        if (!records.IsSuccess) return OperationResult<int>.Failure(records.Error!);
        if (!TryParseCursor(snapshot.Value.Cursor, out var cursor))
            return OperationResult<int>.Failure(new(SyncErrorCodes.SnapshotInvalid, "服务器快照游标无效。"));
        var replaced = await replace((records.Value, snapshot.Value.Epoch, cursor)).ConfigureAwait(false);
        if (!replaced.IsSuccess) return OperationResult<int>.Failure(replaced.Error!);
        return OperationResult<int>.Success(records.Value.Count);
    }

    private static bool TryParseCursor(string? value, out long cursor) =>
        long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out cursor) && cursor >= 0;

    private static long ParseCursorOrZero(string? value) => TryParseCursor(value, out var cursor) ? cursor : 0;

    private async Task<OperationResult<SyncCommand>> BuildCommandAsync(TaskSyncPending pending, CancellationToken token)
    {
        var items = await store.ListItemsAsync(token).ConfigureAwait(false);
        if (!items.IsSuccess) return OperationResult<SyncCommand>.Failure(items.Error!);
        var id = pending.Key[5..];
        var record = items.Value.FirstOrDefault(i => string.Equals(i.Task.Id.ToString(), id, StringComparison.OrdinalIgnoreCase));
        if (record is null) return OperationResult<SyncCommand>.Failure(new(OrphanPendingCode, "找不到本地同步任务，队列项为孤儿。"));
        using var payload = JsonDocument.Parse(pending.PayloadJson);
        // Outbox rows persisted before the v2 schema gate carry task payloads without the
        // required "attachments" array. Normalize in place (persisted, so the retried entry
        // is canonical) instead of failing the whole run on stale rows.
        var payloadElement = payload.RootElement;
        if (!record.Deleted && payloadElement.ValueKind == JsonValueKind.Object && !payloadElement.TryGetProperty("attachments", out _))
        {
            var repaired = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in payloadElement.EnumerateObject()) repaired[property.Name] = property.Value.Clone();
            repaired["attachments"] = JsonSerializer.SerializeToElement(Array.Empty<object>(), SyncCanonicalJson.Options);
            var normalized = JsonSerializer.SerializeToElement(repaired, SyncCanonicalJson.Options);
            var stored = await store.UpdatePendingPayloadAsync(pending.OperationId, normalized.GetRawText(), token).ConfigureAwait(false);
            if (!stored.IsSuccess) return OperationResult<SyncCommand>.Failure(stored.Error!);
            payloadElement = normalized;
        }
        JsonElement? proof = null;
        if (pending.BaseProofJson is not null)
            proof = JsonDocument.Parse(pending.BaseProofJson).RootElement.Clone();
        else if (record.BaseProofJson is not null)
            proof = JsonDocument.Parse(record.BaseProofJson).RootElement.Clone();
        else if (record.SourceOperation is not null)
            proof = JsonSerializer.SerializeToElement(new { sourceOperation = record.SourceOperation }, SyncCanonicalJson.Options);
        var changes = record.Deleted ? [] : record.Attachments.Where(a => a.Sha256 is not null).Select(a => new SyncAttachmentChange(a.Id, a.ServerRevision, false, JsonSerializer.SerializeToElement(new { taskId = id, a.FileName, a.SizeBytes, a.Sha256, a.AddedAtUtc }, SyncCanonicalJson.Options))).ToArray();
        // Outbox rows persisted before the id format fix carry "<guid>-<revision>" ids that
        // the server rejects. Derive the canonical 128-bit hex id deterministically (last
        // 12 GUID bytes + big-endian revision) and persist it so the retried entry replaces
        // the legacy one 1:1 — same key, same payload, no duplicate writes. The GUID tail is
        // used because prefix-only ids collide on sequential or tail-distinct task ids.
        var operationId = pending.OperationId;
        if (!Guid.TryParseExact(operationId, "N", out _))
        {
            var bytes = record.Task.Id.ToByteArray();
            operationId = Convert.ToHexString(bytes, 4, 12).ToLowerInvariant()
                + record.Task.Revision.ToString("X8", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant();
            var renamed = await store.RenamePendingAsync(pending.OperationId, operationId, token).ConfigureAwait(false);
            if (!renamed.IsSuccess) return OperationResult<SyncCommand>.Failure(renamed.Error!);
        }
        return OperationResult<SyncCommand>.Success(new(2, DeviceId, "task", pending.Key, record.Deleted ? null : payloadElement.Clone(), record.Deleted, record.ServerRevision, record.Task.Revision, operationId, operationId, proof, changes));
    }
    private static OperationResult<IReadOnlyList<TaskSyncRecord>> Records(IReadOnlyList<SyncAuthoritative> items)
    {
        var records = new List<TaskSyncRecord>();
        foreach (var item in items.Where(i => i.Kind == "task"))
        {
            try
            {
                var rawKey = item.Key.StartsWith("task.", StringComparison.OrdinalIgnoreCase) ? item.Key[5..] : item.Key;
                var id = Guid.Parse(rawKey);
                var task = item.Deleted || item.Payload is null ? new TaskItemDto(id, "", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1) : ParseTask(item.Payload.Value);
                records.Add(new(task, item.Deleted, item.ServerRevision, null, item.AttachmentList.Select(a => new TaskSyncAttachment(a.Id, a.FileName, "", a.SizeBytes, ParseDateOrEpoch(a.AddedAtUtc), a.Sha256, a.Deleted, a.ServerRevision)).ToArray()));
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
            { return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(new("SYNC_SNAPSHOT_INVALID", "快照包含无效任务（" + item.Key + "：" + e.GetType().Name + "），旧数据未修改。")); }
        }
        return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(records);
    }
    internal static DateTimeOffset ParseDateOrEpoch(string? value) =>
        string.IsNullOrWhiteSpace(value) || !DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? DateTimeOffset.UnixEpoch
            : parsed;
    private static TaskItemDto ParseTask(JsonElement p)
    {
        // Legacy rows may carry missing or null fields; only the identity must be valid.
        string Text(string name) => p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        DateTimeOffset Date(string name) => p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? ParseDateOrEpoch(value.GetString()) : DateTimeOffset.UnixEpoch;
        DateTimeOffset? OptionalDate(string name) => p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? ParseDateOrEpoch(value.GetString()) : null;
        var id = Guid.Parse(p.GetProperty("id").GetString()!);
        var completed = p.TryGetProperty("isCompleted", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False && flag.GetBoolean();
        var revision = p.TryGetProperty("revision", out var rev) && rev.ValueKind == JsonValueKind.Number ? rev.GetInt64() : 1;
        return new(id, Text("title"), Text("notes"), completed, Date("createdAtUtc"), Date("updatedAtUtc"), revision) { CompletedAtUtc = OptionalDate("completedAtUtc"), ArchivedAtUtc = OptionalDate("archivedAtUtc"), RestoredAtUtc = OptionalDate("restoredAtUtc") };
    }
    private string DeviceId => auth.DeviceId.ToString("N");
    private OperationResult<T> Failed<T>(OperationError error) { Publish(_status with { IsRunning = false, LastError = error.Code }); return OperationResult<T>.Failure(error); }
    private void Publish(SyncStatus value)
    {
        _status = value;
        State = State with { IsBusy = value.IsRunning, PendingOperations = value.PendingOperations, ConflictCount = value.ConflictCount };
        StatusChanged?.Invoke(value); StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
