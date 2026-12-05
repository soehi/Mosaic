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
    private static readonly TimeSpan MaxRetryBackoff = TimeSpan.FromSeconds(300);
    private readonly SemaphoreSlim _mutex = new(1, 1);
    /// <summary>
    /// 可重试失败（网络/超时/5xx/限流）的退避状态，以队列项 Key 索引：记录已尝试次数与下一次可重试时间。
    /// store 实现可选能力 <see cref="ISyncOutboxRetry"/>（桌面 SQLite 已实现）时同时把 attempts 写回 outbox，
    /// 退避在进程重启后仍然有效；未实现时此字典退化为进程内记账，outbox 行本身原样保留、绝不删除。
    /// </summary>
    private readonly Dictionary<string, RetryState> _retry = new(StringComparer.Ordinal);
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
        // 写库前整包校验（snapshotId/epoch/每条 key·revision·payload）：不满足时本地数据一点都不动，
        // “当前 epoch”取服务端 capabilities 的 epoch，而不是本地可能过期的 sync_meta。
        var capabilities = await transport.CapabilitiesAsync(new(auth.State.Server), access.Value, token).ConfigureAwait(false);
        if (!capabilities.IsSuccess) return OperationResult<RestoreSummary>.Failure(capabilities.Error!);
        var validated = ValidateSnapshotForRestore(snapshot.Value, capabilities.Value.Epoch);
        if (!validated.IsSuccess) return OperationResult<RestoreSummary>.Failure(validated.Error!);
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
            var identity = auth.State;
            if (identity is not { Status: AuthStatus.SignedIn, Server: not null, Account: not null })
                return OperationResult<SyncRunSummary>.Failure(new(SyncErrorCodes.NotSignedIn, "请先登录账号。离线操作已保存在本机队列中。"));
            var account = identity.Server.AbsoluteUri + "\n" + identity.Account.UserId.ToString("D");
            Publish(_status with { IsRunning = true, LastAttemptAtUtc = clock.GetUtcNow(), LastError = null });
            var access = await auth.GetAccessTokenAsync(token).ConfigureAwait(false);
            if (!access.IsSuccess) return Failed<SyncRunSummary>(access.Error!);
            if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
            var endpoint = new ServerEndpoint(identity.Server);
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
            var conflicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in pending.Value.ToArray())
            {
                if (conflicted.Contains(item.Key)) continue;
                // 退避窗口内跳过该项：保持重试、不删除本地数据；不同 key 的后续项仍可继续推进。
                // 载荷已变化（用户再次编辑了同一任务）说明这是新命令而不是同一条命令的重试，不受退避限制。
                if (_retry.TryGetValue(item.Key, out var retryState) && retryState.Payload == item.PayloadJson
                    && clock.GetUtcNow() < retryState.NextAttemptAtUtc) continue;
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                var command = await BuildCommandAsync(item, account, token).ConfigureAwait(false);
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
                    // 账号切换属于整轮条件（待上传操作保留）：显式停止本轮而不是把它们计入重试。
                    if (command.Error!.Code == SyncErrorCodes.Conflict) return Failed<SyncRunSummary>(command.Error!);
                    // 非孤儿本地重建失败：显式分流，不能整轮 Failed 堵住后续队列项。
                    if (IsTerminalRejection(command.Error!) && store is ISyncOutboxQuarantine terminalStore)
                    {
                        var stopped = await terminalStore.QuarantinePendingAsync(item,
                            $"本地重建命令被拒绝（{command.Error!.Code}）：{command.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                        if (!stopped.IsSuccess) return Failed<SyncRunSummary>(stopped.Error!);
                        _retry.Remove(item.Key);
                        continue;
                    }
                    // 其余为存储瞬时错误：记一次尝试并按退避策略延后，保留队列项，继续后续项。
                    var buildBumped = await RecordRetryableFailureAsync(item, item.OperationId, token).ConfigureAwait(false);
                    if (!buildBumped.IsSuccess) return Failed<SyncRunSummary>(buildBumped.Error!);
                    continue;
                }
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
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
                    if (imported.Value.Conflicts > 0)
                    {
                        // 迁移接管留下待收敛冲突：服务端仍拒绝这些键的命令，客户端必须把它们落到
                        // 本地冲突表，让 ConflictCount 与既有冲突入口都能看到，而不是只留一个 409。
                        var recorded = await RecordMigrationConflictsAsync(endpoint, access.Value, token).ConfigureAwait(false);
                        if (!recorded.IsSuccess) return Failed<SyncRunSummary>(recorded.Error!);
                    }
                    result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                }
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                if (!result.IsSuccess && IsUnknownOutcome(result.Error!))
                {
                    // 结果未知（网络/超时/5xx）：请求可能已在服务端提交。同一 operationId 先查回执对账，
                    // 不直接重发——重发会把“已提交”误判成冲突，或在服务端留下第二份业务影响。
                    var receipt = await QueryReceiptAsync(endpoint, access.Value, command.Value.ClientOperationId, token).ConfigureAwait(false);
                    if (receipt.IsSuccess)
                    {
                        if (string.Equals(receipt.Value.RequestSha256, SyncCanonicalJson.Hash(command.Value), StringComparison.OrdinalIgnoreCase))
                        {
                            var committed = await MarkCommittedAsync(command.Value, receipt.Value, token).ConfigureAwait(false);
                            if (!committed.IsSuccess)
                            {
                                if (committed.Error!.Code != SyncErrorCodes.InvalidResponse)
                                    return Failed<SyncRunSummary>(committed.Error!);
                                // 已提交回执校验失败（SYNC_INVALID_RESPONSE）：隔离为终止冲突并继续后续项，不整轮堵住队列。
                                var invalidCommitted = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                                    $"已提交回执校验失败（SYNC_INVALID_RESPONSE），队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                                if (!invalidCommitted.IsSuccess) return Failed<SyncRunSummary>(invalidCommitted.Error!);
                                if (!invalidCommitted.Value) return Failed<SyncRunSummary>(committed.Error!);
                                _retry.Remove(item.Key);
                                continue;
                            }
                            pushed++;
                            continue;
                        }
                        // 同一 operationId 已在服务端绑定不同摘要：原键重发只会得到
                        // 409 sync.idempotency_mismatch，写入 store 冲突并停止该键重试。
                        // BuildCommandAsync 可能把队列项重命名为 32 位十六进制 operationId，
                        // 隔离必须针对改名后的条目，否则真实 outbox 行仍在队列里继续重发。
                        var stopped = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                            $"服务端回执摘要与本地命令 {command.Value.ClientOperationId} 不一致，停止重试（{item.Key}）。", token).ConfigureAwait(false);
                        if (!stopped.IsSuccess) return Failed<SyncRunSummary>(stopped.Error!);
                        // 冲突行由 store 持久化时 ConflictCount 从 store.ConflictsAsync 统计，这里不重复累计。
                        if (!stopped.Value) conflicts++;
                        conflicted.Add(item.Key);
                        continue;
                    }
                    if (receipt.Error!.Code != SyncErrorCodes.CommandNotFound)
                    {
                        // 回执仍无法确认（网络/不支持）：保持“结果未知”失败，outbox 项原样保留，
                        // 并记录一次可重试尝试（递增 attempts、按退避策略延后下一轮）。
                        var bumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                        if (!bumped.IsSuccess) return Failed<SyncRunSummary>(bumped.Error!);
                        return Failed<SyncRunSummary>(result.Error!);
                    }
                    // 回执确实不存在（404）：服务端未接受过该 operationId，保留同一 operationId 重发一次。
                    result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                }
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                if ((!result.IsSuccess && result.Error!.Code is "sync.conflict" or "sync.attachment_conflict") ||
                    (result.IsSuccess && result.Value.Outcome == "conflict"))
                {
                    conflicts++;
                    conflicted.Add(item.Key);
                    _retry.Remove(item.Key);
                    continue;
                }
                if (!result.IsSuccess)
                {
                    // 服务端确定性拒绝（4xx 校验类，如 sync.invalid「恢复时间要求归档时间存在」）：
                    // 同一命令重发只会得到同一错误，整轮 Failed 会让该命令每轮重试并堵住后面所有命令。
                    // 因此用 ISyncOutboxQuarantine 转为终止冲突（记录服务端错误码与消息，用户可见），
                    // 然后继续推送后续队列项。冲突/幂等/迁移协商类错误不在此列，仍走原有分支。
                    if (IsTerminalRejection(result.Error!))
                    {
                        var quarantined = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                            $"服务端拒绝命令 {command.Value.ClientOperationId}（{result.Error!.Code}）：{result.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                        if (!quarantined.IsSuccess) return Failed<SyncRunSummary>(quarantined.Error!);
                        // store 不支持隔离时不能静默吞掉错误：保留失败由下一轮重试，本地数据不删除。
                        if (!quarantined.Value) return Failed<SyncRunSummary>(result.Error!);
                        _retry.Remove(item.Key);
                        continue;
                    }
                    // 可重试失败（网络/超时/5xx/限流）：递增 attempts 并按既有指数退避策略延后，outbox 原样保留。
                    var bumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                    if (!bumped.IsSuccess) return Failed<SyncRunSummary>(bumped.Error!);
                    return Failed<SyncRunSummary>(result.Error!);
                }
                if (result.Value.Outcome != "applied" || result.Value.Receipt.OperationId != command.Value.ClientOperationId ||
                    result.Value.Receipt.ServerRevision < command.Value.BaseServerRevision)
                {
                    // 服务端回执与命令不一致（SYNC_INVALID_RESPONSE）：确定性损坏响应，重发只会重复失败。
                    // 隔离为终止冲突并继续后续项，避免整轮 Failed 堵住队列。
                    var invalid = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                        $"同步回执与命令 {command.Value.ClientOperationId} 不一致（SYNC_INVALID_RESPONSE），队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                    if (!invalid.IsSuccess) return Failed<SyncRunSummary>(invalid.Error!);
                    // store 不支持隔离：保留失败由下一轮重试，本地数据不删除。
                    if (!invalid.Value) return Failed<SyncRunSummary>(new(SyncErrorCodes.InvalidResponse, "同步回执与待上传操作不一致。"));
                    _retry.Remove(item.Key);
                    continue;
                }
                var authoritative = result.Value.Change ?? result.Value.Receipt.Change;
                var marked = await store.MarkPushedAsync(command.Value.ClientOperationId, result.Value.Receipt.ServerRevision, TaskVersionOf(authoritative), token).ConfigureAwait(false);
                if (!marked.IsSuccess) return Failed<SyncRunSummary>(marked.Error!);
                _retry.Remove(item.Key);
                pushed++;
            }
            var pulled = 0;
            if (!pushOnly)
            {
                while (true)
                {
                    if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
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
                    if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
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

    /// <summary>网络/超时/5xx：请求可能已送达服务端，业务结果未知。</summary>
    private static bool IsUnknownOutcome(OperationError error) =>
        error.Code is SyncErrorCodes.NetworkUnavailable or SyncErrorCodes.RequestTimeout or SyncErrorCodes.ServerUnavailable;

    /// <summary>
    /// 服务端确定性拒绝（4xx 校验类）：同一命令重发只会得到同一错误，继续留在队列会每轮堵住后续命令。
    /// 命中集合包括 sync.invalid*、sync.validation*、sync.payload_invalid、sync.forbidden、
    /// sync.idempotency_conflict、sync.attachment_not_staged、sync.item_not_found 及同类 4xx
    /// （invalid_task_version、idempotency_mismatch 等）。网络/超时/5xx/限流/迁移协商类不属于终止拒绝。
    /// </summary>
    private static bool IsTerminalRejection(OperationError error)
    {
        if (IsUnknownOutcome(error)) return false;
        var code = error.Code;
        if (string.IsNullOrEmpty(code)) return false;
        // 限流与迁移/协议协商是暂时性的：保留重试，绝不转为终止冲突。
        if (code is "sync.rate_limited" or "auth.rate_limited" or "device.rate_limited"
            or "sync.migration_pending" or "sync.migration_required" or "sync.protocol_required")
            return false;
        return code.StartsWith("sync.invalid", StringComparison.Ordinal)      // sync.invalid、sync.invalid_task_version、sync.invalid_cursor…
            || code.StartsWith("sync.validation", StringComparison.Ordinal)   // sync.validation*
            || code.StartsWith("sync.payload_invalid", StringComparison.Ordinal)
            || code is "sync.forbidden" or "sync.idempotency_conflict" or "sync.idempotency_mismatch"
                or "sync.attachment_not_staged" or "sync.item_not_found";
    }

    /// <summary>
    /// 记录一次可重试失败：递增该项尝试次数并按既有指数退避策略（min(300s, 2^attempts)）计算下次可重试时间。
    /// store 实现可选能力 <see cref="ISyncOutboxRetry"/> 时把 attempts 写回 outbox；否则仅进程内记账。
    /// 无论哪种情况都不删除本地队列项。
    /// </summary>
    private async Task<OperationResult> RecordRetryableFailureAsync(TaskSyncPending item, string operationId, CancellationToken token)
    {
        // 同一条命令的重试才累加；用户再次编辑后载荷变化，属于新命令，尝试次数从头计。
        var sameCommand = _retry.TryGetValue(item.Key, out var state) && state!.Payload == item.PayloadJson && state.OperationId == operationId;
        var prior = sameCommand ? state!.Attempts : item.Attempts;
        var attempts = prior + 1;
        _retry[item.Key] = new RetryState(operationId, item.PayloadJson, attempts, clock.GetUtcNow() + BackoffFor(attempts));
        if (store is ISyncOutboxRetry retry)
            return await retry.IncrementAttemptsAsync(operationId, attempts, token).ConfigureAwait(false);
        return OperationResult.Success();
    }

    private static TimeSpan BackoffFor(int attempts)
        => TimeSpan.FromSeconds(Math.Min(MaxRetryBackoff.TotalSeconds, Math.Pow(2, Math.Clamp(attempts, 1, 9))));

    private static long? TaskVersionOf(JsonElement? authoritative) =>
        authoritative is { ValueKind: JsonValueKind.Object } change
        && change.TryGetProperty("taskVersion", out var number) && number.ValueKind == JsonValueKind.Number
        && number.TryGetInt64(out var taskVersion) && taskVersion > 0
            ? (long?)taskVersion : null;

    private async Task<OperationResult<SyncReceipt>> QueryReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken token)
    {
        try
        {
            return await transport.GetReceiptAsync(endpoint, accessToken, operationId, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NotSupportedException or NotImplementedException)
        {
            // 传输实现不支持回执查询：不能凭空判定“未提交”，保持结果未知。
            return OperationResult<SyncReceipt>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持回执查询。"));
        }
    }

    /// <summary>
    /// 按已提交处理：回执的 serverRevision 推进本地投影，命令不再重发。
    /// ILocalSyncStore.MarkPushedAsync 没有游标槽位（docs/sync-recovery-plan.md：ackCursor 只是已确认的
    /// 证据，不是跳过未读区间的许可），因此回执游标只做可解析性校验，本地游标仍由后续 pull 推进。
    /// </summary>
    private async Task<OperationResult> MarkCommittedAsync(SyncCommand command, SyncReceipt receipt, CancellationToken token)
    {
        if (receipt.OperationId != command.ClientOperationId || receipt.ServerRevision < command.BaseServerRevision
            || !TryParseCursor(receipt.AckCursor, out _))
            return OperationResult.Failure(new(SyncErrorCodes.InvalidResponse, "同步回执与待上传操作不一致。"));
        return await store.MarkPushedAsync(command.ClientOperationId, receipt.ServerRevision, TaskVersionOf(receipt.Change), token).ConfigureAwait(false);
    }

    /// <summary>写入 store 冲突并停止该键重试：队列项移出 outbox，后续轮次不再重发同一 operationId。</summary>
    /// <returns>是否已由 store 持久化为冲突行。</returns>
    private async Task<OperationResult<bool>> StopConflictedKeyAsync(TaskSyncPending item, string reason, CancellationToken token)
    {
        if (store is ISyncOutboxQuarantine quarantine)
            return (await quarantine.QuarantinePendingAsync(item, reason, token).ConfigureAwait(false)).IsSuccess
                ? OperationResult<bool>.Success(true) : OperationResult<bool>.Failure(new(SyncErrorCodes.Conflict, "冲突记录写入失败。"));
        // 存储不支持隔离：本轮停止该键，队列项保留到下一轮重新对账。
        return OperationResult<bool>.Success(false);
    }

    /// <summary>
    /// 迁移接管冲突落本地冲突表。服务端 conflictId 不与 outbox 的 32 位十六进制 operationId 同域，
    /// 用固定前缀构造本地冲突行主键，QuarantinePendingAsync 因此不会删掉任何真实待发项；
    /// 同一 conflictId 反复写入是幂等的（INSERT OR REPLACE），冲突数不随轮次增长。
    /// </summary>
    private async Task<OperationResult> RecordMigrationConflictsAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token)
    {
        var conflicts = await transport.GetMigrationConflictsAsync(endpoint, accessToken, token).ConfigureAwait(false);
        if (!conflicts.IsSuccess)
            return conflicts.Error!.Code == ErrorCodes.CapabilityUnavailable ? OperationResult.Success() : OperationResult.Failure(conflicts.Error!);
        if (store is not ISyncOutboxQuarantine quarantine)
            return OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "本地存储不支持记录迁移冲突。"));
        foreach (var conflict in conflicts.Value)
        {
            if (string.IsNullOrWhiteSpace(conflict.ConflictId) || string.IsNullOrWhiteSpace(conflict.Kind) || string.IsNullOrWhiteSpace(conflict.Key))
                return OperationResult.Failure(new(SyncErrorCodes.InvalidResponse, "迁移冲突条目缺少必要字段。"));
            var payload = conflict.LocalIntent is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } intent
                ? intent.GetRawText() : conflict.Current?.Payload?.GetRawText() ?? "null";
            var pending = new TaskSyncPending("migration-conflict:" + conflict.ConflictId, conflict.Kind, conflict.Key,
                payload, null, 0, clock.GetUtcNow());
            var recorded = await quarantine.QuarantinePendingAsync(pending,
                $"迁移接管冲突 {conflict.ConflictId} 待收敛（{conflict.Key}，来源 {conflict.Source ?? "未知"}）。", token).ConfigureAwait(false);
            if (!recorded.IsSuccess) return OperationResult.Failure(recorded.Error!);
        }
        return OperationResult.Success();
    }

    /// <summary>
    /// 恢复写库前的整包校验：snapshotId 非空、epoch 与当前账户 epoch 一致、每条 item 的
    /// kind 受支持且 key/revision/payload 可解析。任一不满足都不得触碰本地数据。
    /// </summary>
    private static OperationResult ValidateSnapshotForRestore(SyncSnapshot snapshot, string currentEpoch)
    {
        OperationResult Reject(string message) => OperationResult.Failure(new(SyncErrorCodes.SnapshotInvalid, message));
        if (string.IsNullOrWhiteSpace(snapshot.SnapshotId)) return Reject("快照缺少 snapshotId，本地数据未修改。");
        if (string.IsNullOrWhiteSpace(snapshot.Epoch) || !string.Equals(snapshot.Epoch, currentEpoch, StringComparison.Ordinal))
            return Reject("快照 epoch 与当前账户不一致，本地数据未修改。");
        foreach (var item in snapshot.Items)
        {
            if (item.Kind != SyncItemKinds.Task) return Reject($"快照包含不支持的同步项类型（{item.Key}），本地数据未修改。");
            var rawKey = item.Key is not null && item.Key.StartsWith("task.", StringComparison.OrdinalIgnoreCase) ? item.Key[5..] : item.Key;
            if (!Guid.TryParse(rawKey, out var id) || id == Guid.Empty) return Reject($"快照项目键无法解析（{item.Key}），本地数据未修改。");
            if (item.ServerRevision < 0 || item.Revision < 0) return Reject($"快照项目版本无效（{item.Key}），本地数据未修改。");
            if (item.Deleted) continue;
            if (item.Payload is not { ValueKind: JsonValueKind.Object } payload) return Reject($"快照项目缺少载荷（{item.Key}），本地数据未修改。");
            if (!payload.TryGetProperty("id", out var payloadId) || payloadId.ValueKind != JsonValueKind.String
                || !Guid.TryParse(payloadId.GetString(), out var parsedId) || parsedId != id)
                return Reject($"快照项目标识与键不一致（{item.Key}），本地数据未修改。");
            if (!payload.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number
                || !revision.TryGetInt64(out var clientRevision) || clientRevision < 1)
                return Reject($"快照项目客户端版本无法解析（{item.Key}），本地数据未修改。");
        }
        return OperationResult.Success();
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

    private async Task<OperationResult<SyncCommand>> BuildCommandAsync(TaskSyncPending pending, string account, CancellationToken token)
    {
        if (pending.FrozenCommandJson is { } frozen)
        {
            if (pending.FrozenAccount != account) return OperationResult<SyncCommand>.Failure(AccountChanged);
            return OperationResult<SyncCommand>.Success(JsonSerializer.Deserialize<SyncCommand>(frozen, SyncCanonicalJson.Options)!);
        }

        var current = await store.GetItemAsync(pending.Kind, pending.Key, token).ConfigureAwait(false);
        if (!current.IsSuccess) return OperationResult<SyncCommand>.Failure(current.Error!);
        if (current.Value is not { } record)
            return OperationResult<SyncCommand>.Failure(new(OrphanPendingCode, "找不到本地同步任务，队列项为孤儿。"));

        using var payload = JsonDocument.Parse(pending.PayloadJson);
        var clientRevision = payload.RootElement.GetProperty("revision").GetInt64();
        JsonElement? body = pending.Deleted ? null : payload.RootElement.Clone();
        if (body is { } task && !task.TryGetProperty("attachments", out _))
        {
            var fields = task.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
            fields["attachments"] = JsonSerializer.SerializeToElement(Array.Empty<object>(), SyncCanonicalJson.Options);
            body = JsonSerializer.SerializeToElement(fields, SyncCanonicalJson.Options);
        }

        JsonElement? proof = null;
        if (record.BaseProofJson is { } proofJson)
        {
            using var parsedProof = JsonDocument.Parse(proofJson);
            proof = parsedProof.RootElement.Clone();
        }
        else if (record.SourceOperation is { } source)
            proof = JsonSerializer.SerializeToElement(new { sourceOperation = source }, SyncCanonicalJson.Options);

        var operationId = pending.OperationId;
        if (!Guid.TryParseExact(operationId, "N", out _))
        {
            operationId = Convert.ToHexString(record.Task.Id.ToByteArray(), 4, 12).ToLowerInvariant()
                + clientRevision.ToString("X8", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant();
            var renamed = await store.RenamePendingAsync(pending.OperationId, operationId, token).ConfigureAwait(false);
            if (!renamed.IsSuccess) return OperationResult<SyncCommand>.Failure(renamed.Error!);
        }

        var command = new SyncCommand(2, DeviceId, pending.Kind, pending.Key, body, pending.Deleted,
            record.ServerRevision, clientRevision, operationId, operationId, proof, []);
        var persisted = await store.FreezePendingCommandAsync(operationId, JsonSerializer.Serialize(command, SyncCanonicalJson.Options), account, token).ConfigureAwait(false);
        return persisted.IsSuccess ? OperationResult<SyncCommand>.Success(command) : OperationResult<SyncCommand>.Failure(persisted.Error!);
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
                if (task.Id != id) throw new JsonException("Task identifier differs from its item key.");
                records.Add(new(task, item.Deleted, item.ServerRevision, null, item.AttachmentList.Select(a => new TaskSyncAttachment(a.Id, a.FileName, "", a.SizeBytes, ParseDateOrEpoch(a.AddedAtUtc), a.Sha256, a.Deleted, a.ServerRevision)).ToArray(), TaskVersion: item.TaskVersion));
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
            { return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(new(SyncErrorCodes.SnapshotInvalid, "快照包含无效任务（" + item.Key + "：" + e.GetType().Name + "），旧数据未修改。")); }
        }
        return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(records.GroupBy(record => record.Task.Id)
            .Select(group => group.OrderByDescending(record => record.TaskVersion ?? 0)
                .ThenByDescending(record => record.ServerRevision).First())
            .OrderBy(record => record.ServerRevision).ToArray());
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
    internal async Task<OperationResult<bool>> RefreshTaskForEditAsync(Guid id, CancellationToken token)
    {
        if (auth.State.Status != AuthStatus.SignedIn)
            return OperationResult<bool>.Failure(new(SyncErrorCodes.NotSignedIn, "请先登录账号后再编辑任务。"));
        await _mutex.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var identity = auth.State;
            var response = await FetchTaskAsync(identity, id, null, token).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                // 从未上传过的本地任务：服务端 sync_items 无记录，返回 404 sync.item_not_found。
                // 此时本地是权威，放行编辑/保存——返回 Success(false) 表示服务端没有需要应用的更新。
                // 其余失败（未登录/网络不可用/账号切换）必须原样返回，让界面显示具体原因并阻止进入编辑。
                if (response.Error!.Code == "sync.item_not_found")
                    return OperationResult<bool>.Success(false);
                return OperationResult<bool>.Failure(response.Error!);
            }
            if (string.IsNullOrEmpty(response.Value.Epoch))
                return OperationResult<bool>.Failure(new("SYNC_INVALID_RESPONSE", "当前任务响应缺少同步基线。"));
            var record = ParseTaskResponse(response.Value.Item, id, null);
            if (!record.IsSuccess) return OperationResult<bool>.Failure(record.Error!);
            // 服务端墓碑（deleted=true，200 响应）仍按已删除处理并阻止编辑，
            // 避免把空载荷当作可编辑任务写回本地。
            if (record.Value.Deleted)
                return OperationResult<bool>.Failure(new("sync.item_deleted", "任务已在其他设备删除。"));
            var local = await store.GetItemAsync("task", $"task.{id:D}", token).ConfigureAwait(false);
            if (!local.IsSuccess) return OperationResult<bool>.Failure(local.Error!);
            var applied = await store.ApplyCurrentTaskAsync(record.Value, response.Value.Epoch, token).ConfigureAwait(false);
            if (!applied.IsSuccess) return OperationResult<bool>.Failure(applied.Error!);
            return OperationResult<bool>.Success(record.Value.ServerRevision > (local.Value?.ServerRevision ?? 0));
        }
        finally { _mutex.Release(); }
    }

    internal async Task<OperationResult<TaskSyncRecord>> ReadTaskVersionAsync(Guid id, long? version, CancellationToken token)
    {
        if (id == Guid.Empty || version is < 1)
            return OperationResult<TaskSyncRecord>.Failure(new(ErrorCodes.InvalidRequest, "任务版本号必须为正整数。"));
        var result = await FetchTaskAsync(auth.State, id, version, token).ConfigureAwait(false);
        return result.IsSuccess ? ParseTaskResponse(result.Value.Item, id, version) : OperationResult<TaskSyncRecord>.Failure(result.Error!);
    }

    private async Task<OperationResult<SyncItemResponse>> FetchTaskAsync(AuthState identity, Guid id, long? version, CancellationToken token)
    {
        if (identity is not { Status: AuthStatus.SignedIn, Server: not null, Account: not null })
            return OperationResult<SyncItemResponse>.Failure(new(SyncErrorCodes.NotSignedIn, "请先登录账号。"));
        var access = await auth.GetAccessTokenAsync(token).ConfigureAwait(false);
        if (!access.IsSuccess) return OperationResult<SyncItemResponse>.Failure(access.Error!);
        if (!SameAccount(identity)) return OperationResult<SyncItemResponse>.Failure(AccountChanged);
        var result = await transport.GetTaskAsync(new(identity.Server), access.Value, id, version, token).ConfigureAwait(false);
        return SameAccount(identity) ? result : OperationResult<SyncItemResponse>.Failure(AccountChanged);
    }

    private static OperationResult<TaskSyncRecord> ParseTaskResponse(SyncAuthoritative item, Guid id, long? version)
    {
        var records = Records([item]);
        if (records.IsSuccess && records.Value.Count == 1 && records.Value[0] is { } record && record.Task.Id == id
            && (version is null || record.TaskVersion == version)) return OperationResult<TaskSyncRecord>.Success(record);
        return OperationResult<TaskSyncRecord>.Failure(new("SYNC_INVALID_RESPONSE", "同步响应中的任务或版本不一致。"));
    }

    private static readonly OperationError AccountChanged = new(SyncErrorCodes.Conflict, "同步账号已切换，待上传操作仍然保留。");

    private bool SameAccount(AuthState identity)
    {
        var current = auth.State;
        return current.Status == AuthStatus.SignedIn && current.Server == identity.Server && current.Account?.UserId == identity.Account?.UserId;
    }

    private string DeviceId => auth.DeviceId.ToString("N");
    private OperationResult<T> Failed<T>(OperationError error) { Publish(_status with { IsRunning = false, LastError = error.Code }); return OperationResult<T>.Failure(error); }
    private void Publish(SyncStatus value)
    {
        _status = value;
        State = State with { IsBusy = value.IsRunning, PendingOperations = value.PendingOperations, ConflictCount = value.ConflictCount };
        StatusChanged?.Invoke(value); StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed record RetryState(string OperationId, string Payload, int Attempts, DateTimeOffset NextAttemptAtUtc);
}
