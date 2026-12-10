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
    /// <summary>基准失效码（服务端 V2State/V2CommandExecutor 的 409）：本地 baseServerRevision 已不可用，必须重建快照后重试。</summary>
    private const string EpochFloorMismatchCode = "sync.epoch_floor_mismatch";
    /// <summary>命令级同步冲突码（服务端 V2CommandExecutor 的 409 sync.conflict）：本地基准与服务端真实版本不一致，同样按重建快照收敛。</summary>
    private const string SyncConflictCode = "sync.conflict";
    /// <summary>迁移冲突码（服务端 V2CommandExecutor 的 409）：该键仍是待确认的迁移候选，服务端拒绝一切命令。</summary>
    private const string MigrationConflictCode = "sync.migration_conflict";
    /// <summary>附件快照冲突码：可恢复，必须先按服务端当前附件重建基线再重试一次。</summary>
    private static readonly HashSet<string> AttachmentConflictCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sync.attachment_conflict", "sync.attachment.conflict", "attachment.revision_conflict", "attachment.conflict",
    };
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
        // 恢复写 epoch/cursor 与同步循环共用同一把互斥锁：恢复期间到达的同步轮次排队等待，
        // 不得与恢复交叉写坐标；否则在途 pull 用旧游标落盘会覆盖刚恢复的 epoch/cursor。
        await _mutex.WaitAsync(token).ConfigureAwait(false);
        try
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
        finally
        {
            _mutex.Release();
        }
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
            var attachmentState = new AttachmentSyncState();
            var pushed = 0; var conflicts = 0;
            var conflicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 可恢复错误的延后失败：恢复动作本身失败（网络/服务端不可用）时保留队列项并按退避重试，
            // 本轮仍完整执行 pull；错误在同步状态（LastError）与运行摘要（Detail）里可见，不静默吞掉。
            OperationError? deferred = null;
            foreach (var item in pending.Value.ToArray())
            {
                if (conflicted.Contains(item.Key)) continue;
                // 冻结命令绑定创建时的账号（换号前预渲染的命令体）。换号后它无法再以当前账号上下文
                // 上传：按受控废弃落表——写可见冲突行并移出 outbox（本地任务投影保留，可在新账号下
                // 重新编辑上传），不整轮 Failed 阻塞后续队列项。store 不支持隔离时维持整轮停止，避免无声滞留。
                if (item.FrozenCommandJson is not null && item.FrozenAccount != account)
                {
                    var disposed = await StopConflictedKeyAsync(item,
                        $"冻结命令属于其他账号（{item.FrozenAccount ?? "未知"}），当前账号 {account} 不再上传；队列项 {item.Key} 已移出，本地任务数据保留。", token).ConfigureAwait(false);
                    if (!disposed.IsSuccess) return Failed<SyncRunSummary>(disposed.Error!);
                    if (!disposed.Value) return Failed<SyncRunSummary>(AccountChanged);
                    _retry.Remove(item.Key);
                    continue;
                }
                // 退避窗口内跳过该项：保持重试、不删除本地数据；不同 key 的后续项仍可继续推进。
                // 载荷已变化（用户再次编辑了同一任务）说明这是新命令而不是同一条命令的重试，不受退避限制。
                if (_retry.TryGetValue(item.Key, out var retryState) && retryState.Payload == item.PayloadJson
                    && clock.GetUtcNow() < retryState.NextAttemptAtUtc) continue;
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                var command = await BuildCommandAsync(item, account, endpoint, access.Value, attachmentState, token).ConfigureAwait(false);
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
                    // 上传阶段 409（附件 server_revision>0，但服务端已被其他设备删除，重新 PUT 同 id 得到
                    // attachment.revision_conflict）：必须进入与命令级附件 409 相同的 reconcile 流程，
                    // 不能再落入下方“存储瞬时错误”分支无限退避，否则永远到不了 ReconcileAttachmentsAfterConflictAsync。
                    if (AttachmentConflictCodes.Contains(command.Error!.Code))
                    {
                        var reconciled = await ReconcileAttachmentsAfterConflictAsync(item, endpoint, access.Value, attachmentState, token).ConfigureAwait(false);
                        if (reconciled.IsSuccess)
                        {
                            // 按服务端当前附件基线重建命令（不覆盖已冻结命令）；重建成功后落到下方
                            // 完整的发送/回执/终止冲突流程重试一次。
                            var rebuilt = await BuildCommandAsync(item, account, endpoint, access.Value, attachmentState, token, ignoreFrozen: true).ConfigureAwait(false);
                            if (rebuilt.IsSuccess)
                            {
                                command = rebuilt;
                            }
                            else
                            {
                                var rebuildStopped = await StopConflictedKeyAsync(item,
                                    $"附件冲突恢复后本地重建失败（{rebuilt.Error!.Code}）：{rebuilt.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                                if (!rebuildStopped.IsSuccess) return Failed<SyncRunSummary>(rebuildStopped.Error!);
                                if (!rebuildStopped.Value) return Failed<SyncRunSummary>(rebuilt.Error!);
                                _retry.Remove(item.Key);
                                continue;
                            }
                        }
                        else if (reconciled.Error!.Code == "sync.item_deleted")
                        {
                            var removed = await StopConflictedKeyAsync(item,
                                $"附件冲突恢复发现任务已在其他设备删除，队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                            if (!removed.IsSuccess) return Failed<SyncRunSummary>(removed.Error!);
                            if (!removed.Value) return Failed<SyncRunSummary>(reconciled.Error!);
                            _retry.Remove(item.Key);
                            continue;
                        }
                        else
                        {
                            // 拉取失败（网络/服务端不可用）：保留队列项，按可重试失败延后，不进入冲突死循环。
                            var reconcileBumped = await RecordRetryableFailureAsync(item, item.OperationId, token).ConfigureAwait(false);
                            if (!reconcileBumped.IsSuccess) return Failed<SyncRunSummary>(reconcileBumped.Error!);
                            return Failed<SyncRunSummary>(reconciled.Error!);
                        }
                    }
                    else
                    {
                        // 其余为存储瞬时错误：记一次尝试并按退避策略延后，保留队列项，继续后续项。
                        var buildBumped = await RecordRetryableFailureAsync(item, item.OperationId, token).ConfigureAwait(false);
                        if (!buildBumped.IsSuccess) return Failed<SyncRunSummary>(buildBumped.Error!);
                        continue;
                    }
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
                // 基准失效（409 sync.epoch_floor_mismatch）与命令级同步冲突（409 sync.conflict）：前者是服务端
                // floor/cursor 已推进（恢复或服务端重建 epoch），后者是本地 baseServerRevision 与服务端真实版本
                // 不一致。同步冲突先按键落表（epoch/期望/实际可诊断），两者再走同一条收敛路径：重建快照 →
                // 按新基线重建同一条命令 → 重发一次；不得整轮 Failed 并跳过 pull。重发仍失效时转为可见终止冲突。
                if (!result.IsSuccess && IsRebasableConflict(result.Error!))
                {
                    var operationId = command.Value.ClientOperationId;
                    if (result.Error!.Code == SyncConflictCode)
                    {
                        var recorded = await RecordSyncConflictAsync(item, command.Value, endpoint, access.Value, token).ConfigureAwait(false);
                        if (!recorded.IsSuccess) return Failed<SyncRunSummary>(recorded.Error!);
                    }
                    var rebased = await RebuildFromSnapshotAsync(endpoint, access.Value,
                        snapshot => store.ReplaceSnapshotAsync(snapshot.Records, snapshot.Epoch, snapshot.Cursor, token), token).ConfigureAwait(false);
                    if (!rebased.IsSuccess)
                    {
                        // 重建快照失败（网络/服务端不可用）：保留队列项，递增 attempts 退避，本轮继续 pull。
                        var rebaseBumped = await RecordRetryableFailureAsync(item, operationId, token).ConfigureAwait(false);
                        if (!rebaseBumped.IsSuccess) return Failed<SyncRunSummary>(rebaseBumped.Error!);
                        deferred ??= rebased.Error;
                        continue;
                    }
                    var rebuiltCommand = await BuildCommandAsync(item with { OperationId = operationId }, account, endpoint,
                        access.Value, attachmentState, token, ignoreFrozen: true).ConfigureAwait(false);
                    if (!rebuiltCommand.IsSuccess)
                    {
                        var rebuildError = rebuiltCommand.Error!;
                        if (rebuildError.Code == OrphanPendingCode || IsTerminalRejection(rebuildError))
                        {
                            var rebuildStopped = await StopConflictedKeyAsync(item with { OperationId = operationId },
                                $"推送被拒（{result.Error!.Code}）后重建命令失败（{rebuildError.Code}）：{rebuildError.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                            if (!rebuildStopped.IsSuccess) return Failed<SyncRunSummary>(rebuildStopped.Error!);
                            if (rebuildStopped.Value) { _retry.Remove(item.Key); continue; }
                            // store 不支持隔离：保留队列项按可重试失败退避，本轮仍继续 pull。
                        }
                        var rebuiltBumped = await RecordRetryableFailureAsync(item, operationId, token).ConfigureAwait(false);
                        if (!rebuiltBumped.IsSuccess) return Failed<SyncRunSummary>(rebuiltBumped.Error!);
                        deferred ??= rebuildError;
                        continue;
                    }
                    command = rebuiltCommand;
                    if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                    result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                    if (!result.IsSuccess && IsRebasableConflict(result.Error!))
                    {
                        // 重建快照并重试一次仍失效：本地基线无法由服务端快照收敛（例如待发任务在服务端已不存在）。
                        // 转为终止冲突（保留可诊断载荷）并继续本轮其余项与 pull，不整轮失败。
                        var unresolved = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                            $"推送被拒（{result.Error!.Code}）在重建快照并重试一次后仍未解决：{result.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                        if (!unresolved.IsSuccess) return Failed<SyncRunSummary>(unresolved.Error!);
                        if (unresolved.Value) { _retry.Remove(item.Key); continue; }
                        var unresolvedBumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                        if (!unresolvedBumped.IsSuccess) return Failed<SyncRunSummary>(unresolvedBumped.Error!);
                        deferred ??= result.Error;
                        continue;
                    }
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
                // 迁移冲突（409 sync.migration_conflict）：该键仍是服务端待确认的迁移候选，任何 v2 命令都会被拒。
                // 按既有迁移能力拉取冲突列表写入本地冲突表（用户可见、ConflictCount 可查），再把这一步转为
                // 可见终止冲突并继续本轮其余项与 pull，不再整轮 Failed 跳过 pull 形成死循环。
                if (!result.IsSuccess && result.Error!.Code == MigrationConflictCode)
                {
                    var recordedMigrationConflicts = await RecordMigrationConflictsAsync(endpoint, access.Value, token).ConfigureAwait(false);
                    if (!recordedMigrationConflicts.IsSuccess)
                    {
                        // 冲突列表拉取失败（网络/服务端不可用）：保留队列项，递增 attempts 退避，本轮继续 pull。
                        var conflictBumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                        if (!conflictBumped.IsSuccess) return Failed<SyncRunSummary>(conflictBumped.Error!);
                        deferred ??= recordedMigrationConflicts.Error;
                        continue;
                    }
                    var migrationStopped = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                        $"服务端拒绝 {command.Value.ClientOperationId}（{result.Error!.Code}）：{result.Error!.Message}；迁移冲突列表已写入本地，队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                    if (!migrationStopped.IsSuccess) return Failed<SyncRunSummary>(migrationStopped.Error!);
                    if (migrationStopped.Value) { _retry.Remove(item.Key); continue; }
                    // store 不支持隔离：保留队列项按可重试失败退避，错误写入可见状态，本轮仍继续 pull。
                    var keptBumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                    if (!keptBumped.IsSuccess) return Failed<SyncRunSummary>(keptBumped.Error!);
                    deferred ??= result.Error;
                    continue;
                }
                if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                if (!result.IsSuccess && AttachmentConflictCodes.Contains(result.Error!.Code))
                {
                    // 附件 409 不能进无限退避：按服务端当前附件重建本地基线，处置本地引用后重试一次。
                    var reconciled = await ReconcileAttachmentsAfterConflictAsync(item, endpoint, access.Value, attachmentState, token).ConfigureAwait(false);
                    if (reconciled.IsSuccess)
                    {
                        var operationId = command.Value.ClientOperationId;
                        var rebuilt = await BuildCommandAsync(item with { OperationId = operationId }, account, endpoint, access.Value, attachmentState, token, ignoreFrozen: true).ConfigureAwait(false);
                        if (rebuilt.IsSuccess)
                        {
                            command = rebuilt;
                            if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                            result = await transport.SendCommandAsync(endpoint, access.Value, DeviceId, command.Value, token).ConfigureAwait(false);
                        }
                        else
                        {
                            var rebuildStopped = await StopConflictedKeyAsync(item with { OperationId = operationId },
                                $"附件冲突恢复后本地重建失败（{rebuilt.Error!.Code}）：{rebuilt.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                            if (!rebuildStopped.IsSuccess) return Failed<SyncRunSummary>(rebuildStopped.Error!);
                            if (!rebuildStopped.Value) return Failed<SyncRunSummary>(rebuilt.Error!);
                            _retry.Remove(item.Key);
                            continue;
                        }
                    }
                    else if (reconciled.Error!.Code == "sync.item_deleted")
                    {
                        var removed = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                            $"附件冲突恢复发现任务已在其他设备删除，队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                        if (!removed.IsSuccess) return Failed<SyncRunSummary>(removed.Error!);
                        if (!removed.Value) return Failed<SyncRunSummary>(reconciled.Error!);
                        _retry.Remove(item.Key);
                        continue;
                    }
                    else
                    {
                        // 拉取失败（网络/服务端不可用）：保留队列项，按可重试失败延后，不进入冲突死循环。
                        var reconcileBumped = await RecordRetryableFailureAsync(item, command.Value.ClientOperationId, token).ConfigureAwait(false);
                        if (!reconcileBumped.IsSuccess) return Failed<SyncRunSummary>(reconcileBumped.Error!);
                        return Failed<SyncRunSummary>(reconciled.Error!);
                    }
                    if (!SameAccount(identity)) return Failed<SyncRunSummary>(AccountChanged);
                    if (!result.IsSuccess && AttachmentConflictCodes.Contains(result.Error!.Code))
                    {
                        // 重新拉取并重试一次仍冲突：终止该键并写入可见冲突状态，保留可诊断载荷。
                        var unresolved = await StopConflictedKeyAsync(item with { OperationId = command.Value.ClientOperationId },
                            $"附件冲突在按服务端重新拉取并重试一次后仍未解决（{result.Error!.Code}）：{result.Error!.Message}；队列项 {item.Key} 转为终止冲突。", token).ConfigureAwait(false);
                        if (!unresolved.IsSuccess) return Failed<SyncRunSummary>(unresolved.Error!);
                        if (!unresolved.Value) return Failed<SyncRunSummary>(result.Error!);
                        _retry.Remove(item.Key);
                        conflicts++;
                        conflicted.Add(item.Key);
                        continue;
                    }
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
                var marked = await store.MarkPushedAsync(command.Value.ClientOperationId, result.Value.Receipt.ServerRevision, token).ConfigureAwait(false);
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
                    // 本地已删除（墓碑）的任务不得被增量里的存活版本变更复活：应用前按本地删除标记过滤，
                    // 丢弃存活记录（游标照常推进，不阻塞后续页）；删除记录与仍有待发 outbox 的键交给
                    // store 既有墓碑/冲突语义处理，不覆盖尚未送达的本地编辑。
                    var guardedRecords = await FilterTombstoneRevivalsAsync(pageRecords.Value, pending.Value, token).ConfigureAwait(false);
                    if (!guardedRecords.IsSuccess) return Failed<SyncRunSummary>(guardedRecords.Error!);
                    var applied = await store.ApplyChangesAsync(guardedRecords.Value, page.Value.NextCursor, page.Value.Epoch, page.Value.SnapshotId, token).ConfigureAwait(false);
                    if (!applied.IsSuccess) return Failed<SyncRunSummary>(applied.Error!);
                    pulled += guardedRecords.Value.Count;
                    if (!page.Value.HasMore || page.Value.Items.Count == 0) break;
                }
            }
            string? attachmentIssue = null;
            if (!pushOnly && tasks is not null)
            {
                // 拉取后补齐缺失字节：恢复/增量只写附件元数据，视图打开仍需本地文件。
                var contents = await EnsureAttachmentContentsAsync(endpoint, access.Value, attachmentState, token).ConfigureAwait(false);
                if (!contents.IsSuccess) attachmentIssue = contents.Error!.Message;
            }
            var pendingAfter = await store.ListPendingAsync(token).ConfigureAwait(false);
            var conflictCount = await store.ConflictsAsync(token).ConfigureAwait(false);
            var currentCursor = await store.GetCursorAsync(token).ConfigureAwait(false);
            // 延后的可恢复错误必须进入可见状态：LastError 供状态面板展示，Detail 供本轮摘要展示；
            // 本轮 pull 已完整执行，队列项按退避保留，不会因整轮 Failed 而跳过 pull。
            var runIssue = deferred is { } deferredError ? $"{deferredError.Code}：{deferredError.Message}" : attachmentIssue;
            Publish(_status with { IsRunning = false, PendingOperations = pendingAfter.Value?.Count ?? pending.Value.Count, ConflictCount = conflictCount.IsSuccess ? conflictCount.Value + conflicts : conflicts, Cursor = currentCursor.IsSuccess ? currentCursor.Value : 0, LastSuccessAtUtc = clock.GetUtcNow(), LastError = deferred?.Code });
            return OperationResult<SyncRunSummary>.Success(new(pushed, pulled, conflicts, false, runIssue));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Publish(_status with { IsRunning = false, LastError = ErrorCodes.Canceled });
            State = State with { IsBusy = false }; StateChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult<SyncRunSummary>.Failure(new(ErrorCodes.Canceled, "同步已取消。"));
        }
        finally
        {
            // 未预期异常逃逸时的兜底：发布 IsRunning=false 并标记本机存储暂不可用，
            // 否则上传/恢复按钮会被 IsBusy 卡死。正常成功/失败/取消路径已自行发布，
            // 这里只在 IsRunning 仍为 true 时补一次；异常继续向上抛，不吞掉。
            if (_status.IsRunning)
                Publish(_status with { IsRunning = false, LastError = ErrorCodes.StorageUnavailable });
            _mutex.Release();
        }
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
    /// 需要按服务端快照重建收敛的 409：基准失效与命令级同步冲突都说明本地 baseServerRevision
    /// 不再可信，必须重建快照后按新基线重建同一条命令并重发一次，而不是只累计冲突计数。
    /// </summary>
    private static bool IsRebasableConflict(OperationError error) =>
        error.Code is EpochFloorMismatchCode or SyncConflictCode;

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
        return await store.MarkPushedAsync(command.ClientOperationId, receipt.ServerRevision, token).ConfigureAwait(false);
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
    /// 409 sync.conflict 的可诊断落表。服务端 409 只公开错误码与消息，期望基准取本命令的
    /// baseServerRevision，服务端当前版本与 epoch 按当前项读取（读不到时退回本地 epoch）。
    /// 与迁移冲突同一手法用固定前缀构造冲突行主键：本行只是诊断记录，QuarantinePendingAsync
    /// 不会删掉任何真实待发项——随后还要按重建后的快照重发同一条命令。
    /// </summary>
    private async Task<OperationResult> RecordSyncConflictAsync(TaskSyncPending item, SyncCommand command,
        ServerEndpoint endpoint, string accessToken, CancellationToken token)
    {
        if (store is not ISyncOutboxQuarantine quarantine) return OperationResult.Success();
        long? actual = null;
        string? epoch = null;
        if (TryTaskId(item.Key, out var taskId))
        {
            var current = await transport.GetTaskAsync(endpoint, accessToken, taskId, token).ConfigureAwait(false);
            if (current.IsSuccess)
            {
                actual = current.Value.Item.ServerRevision;
                epoch = current.Value.Epoch;
            }
        }
        if (string.IsNullOrEmpty(epoch))
        {
            var stored = await store.GetEpochAsync(token).ConfigureAwait(false);
            if (stored.IsSuccess) epoch = stored.Value;
        }
        var pending = new TaskSyncPending("sync-conflict:" + command.ClientOperationId, item.Kind, item.Key,
            item.PayloadJson, item.BaseProofJson, item.Attempts, clock.GetUtcNow(), item.Deleted);
        var reason = $"服务端同步冲突（{command.Key}）：期望基准 {command.BaseServerRevision}，" +
            $"服务端当前 {actual?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未知"}，epoch {epoch ?? "未知"}；" +
            "已按服务端快照重建并按新基准重发。";
        var recorded = await quarantine.QuarantinePendingAsync(pending, reason, token).ConfigureAwait(false);
        return recorded.IsSuccess ? OperationResult.Success() : OperationResult.Failure(recorded.Error!);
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
    /// 增量拉取应用前的墓碑守卫：本地投影已删除（墓碑）的任务收到存活版本时，仅当该存活记录的
    /// 服务端 revision 严格高于本地墓碑记录的 revision 才放行（跨设备合法撤销删除产生的更新），
    /// 相等、更旧或本地墓碑 revision 未知一律丢弃，旧版本变更不得复活本地已删任务；墓碑自己的
    /// 删除记录（同版本幂等或更新的删除）交给 store 的墓碑处理。仍有待发 outbox 的键不在丢弃之列：
    /// 由 store 的冲突表记录并保留尚未送达的本地编辑。
    /// 丢弃不阻塞游标——调用方仍按 NextCursor 提交整页。
    /// </summary>
    private async Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> FilterTombstoneRevivalsAsync(
        IReadOnlyList<TaskSyncRecord> records, IReadOnlyList<TaskSyncPending> pending, CancellationToken token)
    {
        if (records.Count == 0) return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(records);
        var pendingKeys = pending.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new List<TaskSyncRecord>(records.Count);
        foreach (var record in records)
        {
            if (!record.Deleted)
            {
                var key = "task." + record.Task.Id.ToString("D");
                if (!pendingKeys.Contains(key))
                {
                    var local = await store.GetItemAsync(SyncItemKinds.Task, key, token).ConfigureAwait(false);
                    if (!local.IsSuccess) return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(local.Error!);
                    // 只有服务端版本严格高于本地墓碑的存活变更才放行——跨设备撤销删除会产生
                    // 这样的新 revision；旧版本（<= 墓碑）或本地墓碑版本未知（<=0）一律丢弃，
                    // 继续保守拦截，避免旧变更复活已删任务。
                    if (local.Value is { Deleted: true } tombstone
                        && !(tombstone.ServerRevision > 0 && record.ServerRevision > tombstone.ServerRevision))
                        continue;
                }
            }
            kept.Add(record);
        }
        return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(kept);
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

    private async Task<OperationResult<SyncCommand>> BuildCommandAsync(TaskSyncPending pending, string account,
        ServerEndpoint endpoint, string accessToken, AttachmentSyncState attachmentState, CancellationToken token, bool ignoreFrozen = false)
    {
        if (!ignoreFrozen && pending.FrozenCommandJson is { } frozen)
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
        var prepared = pending.Kind == SyncItemKinds.Task
            ? await PrepareAttachmentsAsync(pending, payload.RootElement, record.Attachments, endpoint, accessToken, attachmentState, token).ConfigureAwait(false)
            : OperationResult<PreparedAttachments>.Success(PreparedAttachments.Empty);
        if (!prepared.IsSuccess) return OperationResult<SyncCommand>.Failure(prepared.Error!);
        JsonElement? body = pending.Deleted
            ? null
            : prepared.Value.HasPayload ? prepared.Value.Payload : payload.RootElement.Clone();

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
            record.ServerRevision, clientRevision, operationId, operationId, proof, prepared.Value.Changes);
        // 冲突恢复的重建不覆盖已冻结命令：本轮直接重发，崩溃后下一轮仍会从原冻结命令重试并再次对账。
        if (ignoreFrozen) return OperationResult<SyncCommand>.Success(command);
        var persisted = await store.FreezePendingCommandAsync(operationId, JsonSerializer.Serialize(command, SyncCanonicalJson.Options), account, token).ConfigureAwait(false);
        return persisted.IsSuccess ? OperationResult<SyncCommand>.Success(command) : OperationResult<SyncCommand>.Failure(persisted.Error!);
    }

    /// <summary>
    /// 附件 409 恢复：拉取服务端当前任务，按权威附件列表强制重投影本地基线。
    /// 服务端已删的本地投影被清除、已变的基线随 upsert 前进、本地未上传（revision 0）
    /// 的新附件保留；随后重试一次命令。任务已被对端删除时返回 sync.item_deleted。
    /// </summary>
    private async Task<OperationResult> ReconcileAttachmentsAfterConflictAsync(TaskSyncPending pending, ServerEndpoint endpoint,
        string accessToken, AttachmentSyncState attachmentState, CancellationToken token)
    {
        if (tasks is null || !TryTaskId(pending.Key, out var taskId))
            return OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "当前环境不支持附件冲突恢复。"));
        var current = await transport.GetTaskAsync(endpoint, accessToken, taskId, token).ConfigureAwait(false);
        if (!current.IsSuccess) return OperationResult.Failure(current.Error!);
        var parsed = Records([current.Value.Item]);
        if (!parsed.IsSuccess || parsed.Value.Count != 1)
            return OperationResult.Failure(parsed.IsSuccess ? new(SyncErrorCodes.InvalidResponse, "服务端任务响应无效。") : parsed.Error!);
        var remote = parsed.Value[0];
        if (remote.Deleted) return OperationResult.Failure(new("sync.item_deleted", "任务已在其他设备删除。"));
        var local = await store.GetItemAsync(pending.Kind, pending.Key, token).ConfigureAwait(false);
        if (!local.IsSuccess) return OperationResult.Failure(local.Error!);
        // 保持本地任务字段（待发编辑仍在 outbox 载荷里），只用服务端的附件与主版本更新基线。
        var record = local.Value is { } existing ? remote with { Task = existing.Task } : remote;
        var epoch = current.Value.Epoch;
        if (string.IsNullOrEmpty(epoch))
        {
            var storedEpoch = await store.GetEpochAsync(token).ConfigureAwait(false);
            if (!storedEpoch.IsSuccess) return OperationResult.Failure(storedEpoch.Error!);
            if (string.IsNullOrEmpty(storedEpoch.Value))
                return OperationResult.Failure(new(SyncErrorCodes.InvalidResponse, "服务端任务响应缺少同步基线。"));
            epoch = storedEpoch.Value!;
        }
        var applied = await store.ApplyCurrentTaskAsync(record, epoch!, token).ConfigureAwait(false);
        if (!applied.IsSuccess) return applied;
        // 服务端附件已变化：重试前丢弃缓存的清单，重新拉取。
        attachmentState.Loaded = false;
        attachmentState.Manifest = null;
        return OperationResult.Success();
    }

    /// <summary>
    /// 出站前把附件整理成服务端可校验的完整清单：本地新增先上传字节并按账号配额预检，
    /// 服务端已有附件直接引用其权威元数据，本地墓碑则补发带原 server_revision 的 deleted 变更。
    /// 未在清单中的服务端附件会让服务端以 409 sync.attachment_conflict 拒掉整条任务命令。
    /// </summary>
    private async Task<OperationResult<PreparedAttachments>> PrepareAttachmentsAsync(TaskSyncPending pending,
        JsonElement payload, IReadOnlyList<TaskSyncAttachment> recordAttachments, ServerEndpoint endpoint,
        string accessToken, AttachmentSyncState state, CancellationToken token)
    {
        if (tasks is null || !TryTaskId(pending.Key, out var taskId))
            return OperationResult<PreparedAttachments>.Success(PreparedAttachments.Empty);
        var manifestResult = await EnsureAttachmentManifestAsync(endpoint, accessToken, state, token).ConfigureAwait(false);
        if (!manifestResult.IsSuccess) return OperationResult<PreparedAttachments>.Failure(manifestResult.Error!);
        if (state.Manifest is not { } manifest)
            return OperationResult<PreparedAttachments>.Success(PreparedAttachments.Empty);

        var taskKey = taskId.ToString("D");
        var serverItems = manifest.Items.Where(item => IsTask(item.TaskId, taskId)).ToArray();
        var serverById = serverItems.ToDictionary(item => NormalizeId(item.Id), StringComparer.OrdinalIgnoreCase);
        // 本地墓碑保存了删除前的 server_revision，不依赖额外网络往返。
        var tombstoned = recordAttachments.Where(attachment => attachment.Deleted)
            .ToDictionary(attachment => NormalizeId(attachment.Id), attachment => attachment.ServerRevision, StringComparer.OrdinalIgnoreCase);
        var localRevisions = recordAttachments.Where(attachment => !attachment.Deleted)
            .ToDictionary(attachment => NormalizeId(attachment.Id), attachment => attachment.ServerRevision, StringComparer.OrdinalIgnoreCase);
        var local = pending.Deleted ? [] : ReadLocalAttachments(payload, taskId);
        // 墓碑 id 无论在 outbox 载荷里是否出现都必须排除，否则删除意图会被下一轮上传覆盖。
        local.RemoveAll(item => tombstoned.ContainsKey(NormalizeId(item.Id)));
        if (!pending.Deleted)
            foreach (var attachment in recordAttachments.Where(attachment => !attachment.Deleted))
                if (!local.Any(item => string.Equals(NormalizeId(item.Id), NormalizeId(attachment.Id), StringComparison.OrdinalIgnoreCase)))
                    local.Add(new SyncAttachmentManifestItem(NormalizeId(attachment.Id), taskKey, attachment.FileName,
                        attachment.SizeBytes, attachment.Sha256?.ToLowerInvariant() ?? "", attachment.AddedAtUtc));
        var effective = new List<SyncAttachmentManifestItem>();
        var uploaded = new List<SyncAttachmentManifestItem>();
        Dictionary<string, long>? serverRevisions = null;
        foreach (var item in local)
        {
            var id = NormalizeId(item.Id);
            if (serverById.TryGetValue(id, out var existing))
            {
                effective.Add(existing);
                // 上次运行已上传但命令未提交（本地基线仍为 0）：补发 base=0 变更完成归属提交。
                // 若服务端其实已提交过（例如上次回执后进程崩溃），先读权威版本，避免 base=0 被 409。
                if (localRevisions.TryGetValue(id, out var revision) && revision == 0)
                {
                    if (serverRevisions is null)
                    {
                        var fetched = await ServerAttachmentRevisionsAsync(endpoint, accessToken, taskId, token).ConfigureAwait(false);
                        if (!fetched.IsSuccess) return OperationResult<PreparedAttachments>.Failure(fetched.Error!);
                        serverRevisions = fetched.Value;
                    }
                    if (!serverRevisions.TryGetValue(id, out var serverRevision) || serverRevision == 0) uploaded.Add(existing);
                }
                continue;
            }
            var opened = await tasks.OpenAttachmentAsync(Guid.Parse(id), token).ConfigureAwait(false);
            // 只有元数据没有本地字节（例如恢复后尚未下载）的附件无法上传，先不引用它。
            if (!opened.IsSuccess)
            {
                if (opened.Error!.Code == ErrorCodes.NotFound) continue;
                return OperationResult<PreparedAttachments>.Failure(opened.Error!);
            }
            await using var content = opened.Value.Content;
            var sha = opened.Value.Sha256.ToLowerInvariant();
            var size = opened.Value.Attachment.SizeBytes;
            if (sha.Length != 64 || size < 0)
                return OperationResult<PreparedAttachments>.Failure(new(SyncErrorCodes.InvalidResponse, "本地附件哈希或大小无效，已停止上传。"));
            if (manifest.QuotaBytes > 0 && state.UsageBytes + size > manifest.QuotaBytes)
                return OperationResult<PreparedAttachments>.Failure(new("sync.attachment_quota_exceeded", "账号附件配额不足，任务尚未发送。"));
            var upload = await transport.UploadAttachmentAsync(endpoint, accessToken, Guid.Parse(id), taskId,
                opened.Value.Attachment.FileName, sha, size, content, token).ConfigureAwait(false);
            if (!upload.IsSuccess) return OperationResult<PreparedAttachments>.Failure(upload.Error!);
            if (!upload.Value.Duplicate) state.UsageBytes += size;
            var uploadedItem = new SyncAttachmentManifestItem(id, taskKey, opened.Value.Attachment.FileName, size, sha, opened.Value.Attachment.AddedAtUtc);
            effective.Add(uploadedItem);
            uploaded.Add(uploadedItem);
            // 同一轮里后续队列项会复用这份清单：不更新会让刚上传的附件再次 PUT，
            // 服务端按已提交 revision 回 409 attachment.revision_conflict。
            serverById[id] = uploadedItem;
            if (state.Manifest is { } cached)
                state.Manifest = cached with { Items = [.. cached.Items, uploadedItem] };
        }

        var changes = new List<SyncAttachmentChange>(uploaded.Count + tombstoned.Count);
        foreach (var item in uploaded)
            changes.Add(new SyncAttachmentChange(item.Id, 0, false, AttachmentPayload(item, taskKey)));

        var effectiveIds = effective.Select(item => NormalizeId(item.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!pending.Deleted)
        {
            foreach (var item in serverItems)
            {
                if (effectiveIds.Contains(NormalizeId(item.Id))) continue;
                // 有墓碑才代表用户删除了该附件；否则（例如旧安装未投影附件）必须继续引用，
                // 否则服务端会以缺少既有附件为由 409 拒掉整条任务。
                if (tombstoned.TryGetValue(NormalizeId(item.Id), out var revision))
                    changes.Add(new SyncAttachmentChange(item.Id, revision, true, null));
                else
                    effective.Add(item);
            }
        }

        if (pending.Deleted)
        {
            // 删除任务时一并删除其服务端附件；清单没有 revision 的条目再从当前任务权威项补齐。
            var revisions = await ServerAttachmentRevisionsAsync(endpoint, accessToken, taskId, token).ConfigureAwait(false);
            if (!revisions.IsSuccess) return OperationResult<PreparedAttachments>.Failure(revisions.Error!);
            foreach (var item in serverItems)
            {
                var id = NormalizeId(item.Id);
                var revision = tombstoned.TryGetValue(id, out var known) ? known : revisions.Value.GetValueOrDefault(id, -1);
                if (revision >= 0) changes.Add(new SyncAttachmentChange(item.Id, revision, true, null));
            }
            return OperationResult<PreparedAttachments>.Success(new(default, changes));
        }
        var fields = payload.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
        fields["attachments"] = JsonSerializer.SerializeToElement(effective.Select(item => new
        {
            id = item.Id,
            taskId = taskKey,
            fileName = item.FileName,
            sizeBytes = item.SizeBytes,
            sha256 = item.Sha256,
            addedAtUtc = WireDate(item.CreatedAtUtc),
        }).ToArray(), SyncCanonicalJson.Options);
        return OperationResult<PreparedAttachments>.Success(
            new(JsonSerializer.SerializeToElement(fields, SyncCanonicalJson.Options), changes));
    }

    private async Task<OperationResult<bool>> EnsureAttachmentManifestAsync(ServerEndpoint endpoint, string accessToken,
        AttachmentSyncState state, CancellationToken token)
    {
        if (state.Loaded) return OperationResult<bool>.Success(state.Manifest is not null);
        var manifest = await transport.GetAttachmentManifestAsync(endpoint, accessToken, token).ConfigureAwait(false);
        if (manifest.IsSuccess)
        {
            state.Manifest = manifest.Value;
            state.Loaded = true;
            state.UsageBytes = manifest.Value.UsageBytes;
            return OperationResult<bool>.Success(true);
        }
        // 传输实现不支持附件清单时维持旧行为；真实 HTTP 传输必须支持。
        if (manifest.Error!.Code == ErrorCodes.CapabilityUnavailable)
        {
            state.Loaded = true;
            return OperationResult<bool>.Success(false);
        }
        return OperationResult<bool>.Failure(manifest.Error!);
    }

    private async Task<OperationResult<Dictionary<string, long>>> ServerAttachmentRevisionsAsync(
        ServerEndpoint endpoint, string accessToken, Guid taskId, CancellationToken token)
    {
        var revisions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var current = await transport.GetTaskAsync(endpoint, accessToken, taskId, token).ConfigureAwait(false);
        if (!current.IsSuccess)
        {
            if (current.Error!.Code is "sync.item_not_found") return OperationResult<Dictionary<string, long>>.Success(revisions);
            return OperationResult<Dictionary<string, long>>.Failure(current.Error!);
        }
        foreach (var attachment in current.Value.Item.AttachmentList)
            if (!attachment.Deleted) revisions[NormalizeId(attachment.Id)] = attachment.ServerRevision;
        return OperationResult<Dictionary<string, long>>.Success(revisions);
    }

    /// <summary>逐项检查本地附件能否打开；缺失的按清单下载到临时文件，校验后导入受管附件库。</summary>
    private async Task<OperationResult> EnsureAttachmentContentsAsync(ServerEndpoint endpoint, string accessToken,
        AttachmentSyncState state, CancellationToken token)
    {
        if (tasks is null) return OperationResult.Success();
        var manifestResult = await EnsureAttachmentManifestAsync(endpoint, accessToken, state, token).ConfigureAwait(false);
        if (!manifestResult.IsSuccess) return OperationResult.Failure(manifestResult.Error!);
        if (state.Manifest is not { } manifest) return OperationResult.Success();
        var local = await tasks.ExportAttachmentsAsync(token).ConfigureAwait(false);
        if (!local.IsSuccess) return OperationResult.Failure(local.Error!);
        var available = manifest.Items.ToDictionary(item => NormalizeId(item.Id), StringComparer.OrdinalIgnoreCase);
        var directory = Path.Combine(Path.GetTempPath(), "Mosaic", "sync-attachments");
        string? firstError = null;
        foreach (var attachment in local.Value)
        {
            var opened = await tasks.OpenAttachmentAsync(attachment.Id, token).ConfigureAwait(false);
            if (opened.IsSuccess)
            {
                await opened.Value.Content.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            if (!available.TryGetValue(attachment.Id.ToString("D"), out var item) || string.IsNullOrEmpty(item.Sha256)) continue;
            Directory.CreateDirectory(directory);
            var destination = Path.Combine(directory, attachment.Id.ToString("N") + "-" + Guid.NewGuid().ToString("N"));
            var downloaded = await transport.DownloadAttachmentAsync(endpoint, accessToken, attachment.Id,
                destination, item.Sha256, item.SizeBytes, token).ConfigureAwait(false);
            if (!downloaded.IsSuccess)
            {
                firstError ??= downloaded.Error!.Message;
                continue;
            }
            try
            {
                var imported = await tasks.ImportAttachmentAsync(attachment, destination, token).ConfigureAwait(false);
                if (!imported.IsSuccess) firstError ??= imported.Error!.Message;
            }
            finally
            {
                try { if (File.Exists(destination)) File.Delete(destination); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return firstError is null
            ? OperationResult.Success()
            : OperationResult.Failure(new("sync.attachment_download_failed", "部分附件未能下载：" + firstError));
    }

    private static List<SyncAttachmentManifestItem> ReadLocalAttachments(JsonElement payload, Guid taskId)
    {
        if (!payload.TryGetProperty("attachments", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var result = new List<SyncAttachmentManifestItem>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var id) || !Guid.TryParse(id.GetString(), out var attachmentId)) continue;
            var fileName = item.TryGetProperty("fileName", out var name) ? name.GetString() ?? "" : "";
            var size = item.TryGetProperty("sizeBytes", out var bytes) && bytes.TryGetInt64(out var parsedSize) ? parsedSize : 0;
            var sha = item.TryGetProperty("sha256", out var hash) ? (hash.GetString() ?? "").ToLowerInvariant() : "";
            var addedAt = item.TryGetProperty("addedAtUtc", out var time) && DateTimeOffset.TryParse(time.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : DateTimeOffset.UnixEpoch;
            result.Add(new SyncAttachmentManifestItem(attachmentId.ToString("D"), taskId.ToString("D"), fileName, size, sha, addedAt));
        }
        return result;
    }

    private static JsonElement AttachmentPayload(SyncAttachmentManifestItem item, string taskKey) =>
        JsonSerializer.SerializeToElement(new
        {
            id = item.Id,
            taskId = taskKey,
            fileName = item.FileName,
            sizeBytes = item.SizeBytes,
            sha256 = item.Sha256,
            addedAtUtc = WireDate(item.CreatedAtUtc),
        }, SyncCanonicalJson.Options);

    private static bool TryTaskId(string key, out Guid id)
    {
        id = Guid.Empty;
        return key.StartsWith("task.", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(key[5..], out id);
    }

    private static bool IsTask(string? value, Guid taskId) => Guid.TryParse(value, out var parsed) && parsed == taskId;

    private static string NormalizeId(string value) => Guid.TryParse(value, out var id) ? id.ToString("D") : value;

    private static string WireDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record PreparedAttachments(JsonElement Payload, IReadOnlyList<SyncAttachmentChange> Changes)
    {
        public static readonly PreparedAttachments Empty = new(default, []);
        public bool HasPayload => Payload.ValueKind != JsonValueKind.Undefined;
    }

    private sealed class AttachmentSyncState
    {
        public bool Loaded;
        public SyncAttachmentManifest? Manifest;
        public long UsageBytes;
    }
    private static OperationResult<IReadOnlyList<TaskSyncRecord>> Records(IReadOnlyList<SyncAuthoritative> items)
    {
        var attachmentRevisions = AttachmentRevisions(items);
        var records = new List<TaskSyncRecord>();
        foreach (var item in items.Where(i => i.Kind == "task"))
        {
            try
            {
                var rawKey = item.Key.StartsWith("task.", StringComparison.OrdinalIgnoreCase) ? item.Key[5..] : item.Key;
                var id = Guid.Parse(rawKey);
                var task = item.Deleted || item.Payload is null ? new TaskItemDto(id, "", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1) : ParseTask(item.Payload.Value);
                if (task.Id != id) throw new JsonException("Task identifier differs from its item key.");
                IReadOnlyList<TaskSyncAttachment> attachments;
                bool authoritative;
                if (item.Attachments is { Count: > 0 } wire)
                {
                    // 快照/服务端当前项逐附件带真实 server_revision，优先使用。
                    attachments = wire.Select(a => new TaskSyncAttachment(a.Id, a.FileName, "", a.SizeBytes, ParseDateOrEpoch(a.AddedAtUtc), a.Sha256, a.Deleted, a.ServerRevision)).ToArray();
                    authoritative = true;
                }
                else
                {
                    // 增量页没有独立 attachments 字段时，任务载荷 attachments 是完整清单；
                    // 每个附件的版本取元素 serverRevision，否则取同页 kind=attachment 变更，
                    // 仍未知记 0（新行），绝不能用任务主版本冒充。
                    var payloadAttachments = PayloadAttachments(item.Payload, attachmentRevisions);
                    attachments = payloadAttachments.Items;
                    authoritative = payloadAttachments.Known;
                }
                records.Add(new(task, item.Deleted, item.ServerRevision, null, attachments)
                {
                    AttachmentsAuthoritative = authoritative,
                });
            }
            catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
            { return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(new(SyncErrorCodes.SnapshotInvalid, "快照包含无效任务（" + item.Key + "：" + e.GetType().Name + "），旧数据未修改。")); }
        }
        return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(records.GroupBy(record => record.Task.Id)
            .Select(group => group.OrderByDescending(record => record.ServerRevision).First())
            .OrderBy(record => record.ServerRevision).ToArray());
    }

    /// <summary>同一 pull 页里 kind=attachment 变更的 id→server_revision：附件变更随所属任务命令写入。</summary>
    private static Dictionary<string, long> AttachmentRevisions(IReadOnlyList<SyncAuthoritative> items)
    {
        var revisions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(i => i.Kind == "attachment"))
        {
            var key = item.Key.StartsWith("attachment.", StringComparison.OrdinalIgnoreCase) ? item.Key["attachment.".Length..] : item.Key;
            if (Guid.TryParse(key, out var id)) revisions[id.ToString("D")] = item.ServerRevision;
        }
        return revisions;
    }

    /// <summary>
    /// 任务载荷里的完整附件清单（payload.attachments）。字段缺失时返回 Known=false：
    /// 历史/迁移载荷没有该数组，不能据此收缩本地投影。元素畸形时同样返回 Known=false，
    /// 记录诊断但不让整页拉取失败。
    /// </summary>
    private static (IReadOnlyList<TaskSyncAttachment> Items, bool Known) PayloadAttachments(JsonElement? payload, IReadOnlyDictionary<string, long> revisions)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } root
            || !TryProperty(root, "attachments", out var array)
            || array.ValueKind != JsonValueKind.Array)
            return ([], false);
        var items = new List<TaskSyncAttachment>();
        try
        {
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) throw new JsonException("附件载荷元素必须是对象。");
                if (!TryProperty(element, "id", out var idElement) || idElement.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(idElement.GetString(), out var id))
                    throw new JsonException("附件载荷缺少有效的 id。");
                if (!TryProperty(element, "fileName", out var name) || name.ValueKind != JsonValueKind.String)
                    throw new JsonException("附件载荷缺少 fileName。");
                if (!TryProperty(element, "sizeBytes", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var sizeBytes) || sizeBytes < 0)
                    throw new JsonException("附件载荷缺少有效的 sizeBytes。");
                var sha256 = TryProperty(element, "sha256", out var hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
                var addedAt = TryProperty(element, "addedAtUtc", out var added) && added.ValueKind == JsonValueKind.String
                    ? ParseDateOrEpoch(added.GetString())
                    : DateTimeOffset.UnixEpoch;
                var deleted = TryProperty(element, "deleted", out var deletedElement) && deletedElement.ValueKind == JsonValueKind.True;
                var normalized = id.ToString("D");
                var revision = TryProperty(element, "serverRevision", out var revisionElement) && revisionElement.TryGetInt64(out var parsedRevision)
                    ? parsedRevision
                    : revisions.TryGetValue(normalized, out var mapped) ? mapped : 0;
                items.Add(new TaskSyncAttachment(normalized, name.GetString()!, "", sizeBytes, addedAt, sha256, deleted, revision));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("附件载荷无法解析（" + e.GetType().Name + "：" + e.Message + "），本次记录按非权威清单处理。");
            return ([], false);
        }
        return (items, true);
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        value = default;
        return false;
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
