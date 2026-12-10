using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Sync.Core.Tests;

internal sealed class Gate : IModuleExecutionGate, IDisposable
{
    private bool _active;
    public void Activate() => _active = true;
    public IDisposable? TryEnter() => _active ? this : null;
    public Task StopAsync() { _active = false; return Task.CompletedTask; }
    public void Dispose() { }
}

/// <summary>计数信号：测试等待假组件累计到第 N 次事件，不需要靠真实时间轮询。</summary>
internal sealed class CountSignal
{
    private readonly object _sync = new();
    private readonly List<(int Threshold, TaskCompletionSource Completion)> _waiters = [];
    private int _count;

    public int Count
    {
        get { lock (_sync) return _count; }
    }

    public void Increment()
    {
        List<TaskCompletionSource> ready = [];
        lock (_sync)
        {
            _count++;
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                if (_waiters[index].Threshold > _count) continue;
                ready.Add(_waiters[index].Completion);
                _waiters.RemoveAt(index);
            }
        }
        foreach (var completion in ready) completion.TrySetResult();
    }

    /// <summary>等到计数达到阈值；已达成时同步返回。调用方负责加超时作为失败边界。</summary>
    public Task WaitForAsync(int threshold)
    {
        lock (_sync)
        {
            if (_count >= threshold) return Task.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((threshold, completion));
            return completion.Task;
        }
    }
}

internal sealed class Diagnostics : IDiagnosticSink
{
    public List<Exception> Reported { get; } = [];
    public void Report(string correlationId, Exception exception) => Reported.Add(exception);
}

internal sealed class FakeAuthApi : IAuthApi
{
    public AuthState State { get; set; } = new(AuthStatus.SignedIn,
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "user@example.com", "用户"),
        new Uri("https://sync.example.com/"));

    public Guid DeviceId { get; set; } = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public event EventHandler? StateChanged;

    public void Raise() => StateChanged?.Invoke(this, EventArgs.Empty);

    public Task<OperationResult<AuthPolicyDto>> GetPolicyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<AuthPolicyDto>.Success(new(true, true, "Mosaic")));

    public Task<OperationResult> SetServerAsync(string serverUrl, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> RequestEmailCodeAsync(string email, AuthEmailCodePurpose purpose, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> RegisterAsync(string email, string code, string password, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> LoginAsync(string email, string password, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> LoginWithCodeAsync(string email, string code, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> ResetPasswordAsync(string email, string code, string newPassword, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult<DeviceAuthorizationDto>> StartDeviceAuthorizationAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<DeviceAuthorizationDto>.Failure(new(AuthErrorCodes.ServerRequired, "请先填写服务器地址。")));

    public Task<OperationResult<DevicePollDto>> PollDeviceAuthorizationAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<DevicePollDto>.Success(new(DeviceAuthorizationStatus.Pending, null)));

    public Task<OperationResult> CancelDeviceAuthorizationAsync() => Task.FromResult(OperationResult.Success());

    public Task<OperationResult> LogoutAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());

    public Task<OperationResult<string>> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        TokenRequests++;
        return Task.FromResult(OperationResult<string>.Success("access-token"));
    }

    public int TokenRequests { get; private set; }

    public Task<OperationResult<IReadOnlyList<AuthSessionInfoDto>>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<AuthSessionInfoDto>>.Success([]));

    public Task<OperationResult> RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> RevokeAllSessionsAsync(bool keepCurrent, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> DeleteAccountAsync(string? password, string? code, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult<ClientUpdateDto?>> CheckForUpdateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<ClientUpdateDto?>.Success(null));
}

/// <summary>v2 传输假实现：记录命令与调用顺序，可预置能力/命令/拉取/快照结果；同时提供实时通道。</summary>
internal sealed class FakeSyncTransport : ISyncTransport, ISyncStreamClient
{
    public int Runs { get; private set; }
    public int Pushes { get; private set; }
    public int Pulls { get; private set; }
    public CountSignal PullSignal { get; } = new();
    public int Snapshots { get; private set; }
    public List<string> Calls { get; } = [];
    public List<SyncCommand> Commands { get; } = [];
    public string LastDeviceId { get; private set; } = "";
    public string LastToken { get; private set; } = "";
    public string Outcome { get; set; } = "applied";
    public int MinClientProtocol { get; set; } = 2;
    public OperationError? CapabilitiesFailure { get; set; }
    public OperationError? CommandFailure { get; set; }
    public OperationError? StateFailure { get; set; }
    public SyncServerState State { get; set; } = new(2, "epoch", "0", null);
    public int StateQueries { get; private set; }
    public CountSignal StateSignal { get; } = new();
    public OperationError? PullFailure { get; set; }
    public OperationError? SnapshotFailure { get; set; }
    public SyncPage PullPage { get; set; } = new([], 1000, false, 0, "epoch");
    public SyncSnapshot Snapshot { get; set; } = new("snap-1", 1, "epoch", "0", "0", [], []);

    public static string Sha256(Stream content)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        }
        finally
        {
            if (content.CanSeek) content.Position = 0;
        }
    }

    public static string Sha256(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    public static SyncSnapshot SnapshotWith(string id, string cursor, string floor, string epoch = "epoch") =>
        new(id, 1, epoch, cursor, floor, [], []);

    public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        Runs++;
        LastToken = accessToken;
        return CapabilitiesFailure is { } failure
            ? Task.FromResult(OperationResult<SyncCapabilities>.Failure(failure))
            : Task.FromResult(OperationResult<SyncCapabilities>.Success(new(2, MinClientProtocol, Snapshot.Epoch, "ready", [], false, "test")));
    }

    public Task<OperationResult<SyncServerState>> GetStateAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        StateQueries++;
        StateSignal.Increment();
        Calls.Add("state");
        LastToken = accessToken;
        return Task.FromResult(StateFailure is { } failure
            ? OperationResult<SyncServerState>.Failure(failure)
            : OperationResult<SyncServerState>.Success(State));
    }

    public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint endpoint, string accessToken, string deviceId, SyncCommand command, CancellationToken cancellationToken = default)
    {
        Pushes++;
        LastToken = accessToken;
        LastDeviceId = deviceId;
        Commands.Add(command);
        Calls.Add("push");
        if (CommandFailure is { } failure) return Task.FromResult(OperationResult<SyncCommandResult>.Failure(failure));
        var revision = command.BaseServerRevision + 1;
        var item = new SyncAuthoritative(command.Kind, command.Key, revision, command.Deleted, command.Payload, []);
        return Task.FromResult(OperationResult<SyncCommandResult>.Success(new(
            2, Outcome, false, new(command.ClientOperationId, "digest", Outcome, revision, Snapshot.Cursor, Snapshot.Cursor, null, []),
            Snapshot.Cursor, Snapshot.Cursor, [item], null, Snapshot.Epoch)));
    }

    public Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint endpoint, string accessToken, string deviceId, string after, string epoch, int limit, CancellationToken cancellationToken = default)
    {
        Pulls++;
        PullSignal.Increment();
        Calls.Add("pull");
        return PullOutcomeAsync();
    }

    private async Task<OperationResult<SyncPage>> PullOutcomeAsync()
    {
        // 测试可在此拦住一轮同步，模拟“同步进行中又收到 change”。
        if (BeforePull is { } barrier) await barrier();
        return PullFailure is { } failure
            ? OperationResult<SyncPage>.Failure(failure)
            : OperationResult<SyncPage>.Success(PullPage);
    }

    /// <summary>每轮拉取前的可选闸门；用于制造同步进行中的并发窗口。</summary>
    public Func<Task>? BeforePull { get; set; }

    public Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, CancellationToken cancellationToken = default)
    {
        Snapshots++;
        Calls.Add("snapshot");
        return SnapshotFailure is { } failure
            ? Task.FromResult(OperationResult<SyncSnapshot>.Failure(failure))
            : Task.FromResult(OperationResult<SyncSnapshot>.Success(Snapshot));
    }

    public Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint endpoint, string accessToken, string snapshotId, CancellationToken cancellationToken = default) =>
        SnapshotFailure is { } failure
            ? Task.FromResult(OperationResult<SyncSnapshot>.Failure(failure))
            : Task.FromResult(OperationResult<SyncSnapshot>.Success(Snapshot));

    public Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint endpoint, string accessToken, string archiveId, CancellationToken cancellationToken = default)
    {
        Calls.Add("import");
        return Task.FromResult(OperationResult<SyncMigrationResult>.Success(new(Snapshot.Epoch, 0, 0, 0, false)));
    }

    public Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, object[] items, CancellationToken cancellationToken = default)
    {
        Calls.Add("archive");
        return Task.FromResult(OperationResult<string>.Success("archive-1"));
    }

    // ── 实时通道（ISyncStreamClient）────────────────────────────────────
    public bool StreamDeclared { get; set; }
    public bool StreamConnectFails { get; set; }
    public int StreamSupportsChecks { get; private set; }
    public int StreamConnects { get; private set; }
    public List<string> StreamTokens { get; } = [];
    public FakeSyncStreamConnection? LastStream { get; private set; }

    public Task<OperationResult<bool>> SupportsStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        StreamSupportsChecks++;
        StreamTokens.Add(accessToken);
        return Task.FromResult(OperationResult<bool>.Success(StreamDeclared));
    }

    public Task<OperationResult<ISyncStreamConnection>> ConnectStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        StreamConnects++;
        StreamTokens.Add(accessToken);
        if (StreamConnectFails)
            return Task.FromResult(OperationResult<ISyncStreamConnection>.Failure(
                new(SyncErrorCodes.NetworkUnavailable, "stream offline")));
        LastStream = new FakeSyncStreamConnection();
        return Task.FromResult(OperationResult<ISyncStreamConnection>.Success(LastStream));
    }
}

/// <summary>可编程的实时连接：测试按需推帧/关闭，并记录 pong 与释放。</summary>
internal sealed class FakeSyncStreamConnection : ISyncStreamConnection
{
    private readonly Channel<SyncStreamFrame> _frames = Channel.CreateUnbounded<SyncStreamFrame>(new UnboundedChannelOptions { SingleReader = true });

    public int? CloseCode { get; private set; }
    public int Pongs { get; private set; }
    public int Disposals { get; private set; }
    /// <summary>订阅循环已从通道取走的帧数；用于确认某条 change 之后的帧已被处理。</summary>
    public CountSignal ReceivedSignal { get; } = new();

    public void Push(SyncStreamFrame frame) => _frames.Writer.TryWrite(frame);

    public void PushHello(string epoch = "epoch", long cursor = 1000, params string[] features) =>
        Push(new SyncStreamFrame.Hello(1, epoch, cursor, features.Length == 0 ? ["stream"] : features, "test"));

    public void PushChange(string originDeviceId, long cursor, string epoch = "epoch") =>
        Push(new SyncStreamFrame.Change(epoch, cursor, ["task.task.1"], originDeviceId, "2026-12-05T00:00:00Z"));

    public void Close(int code)
    {
        CloseCode = code;
        _frames.Writer.TryComplete();
    }

    public async ValueTask<SyncStreamFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await _frames.Reader.WaitToReadAsync(cancellationToken)) return null;
            var frame = await _frames.Reader.ReadAsync(cancellationToken);
            ReceivedSignal.Increment();
            return frame;
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public Task SendPongAsync(CancellationToken cancellationToken = default)
    {
        Pongs++;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;
        _frames.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>内存版 v2 本地存储：记录 cursor/epoch/outbox，用于断言重建与恢复不丢待发操作。</summary>
internal sealed class FakeSyncStore : ILocalSyncStore
{
    public List<TaskSyncRecord> Records { get; } = [];
    public List<TaskSyncPending> Pending { get; } = [];
    public long Cursor { get; set; }
    public string? Epoch { get; set; }
    public int ConflictCount { get; set; }
    public int ReplaceCalls { get; private set; }
    public int CommitCalls { get; private set; }
    /// <summary>change 过滤读取本地游标的次数；用于判定订阅循环已处理到指定帧之后。</summary>
    public CountSignal CursorReadSignal { get; } = new();
    /// <summary>拉取结果落盘的次数；用于确认一轮同步已提交游标再推 change。</summary>
    public CountSignal ApplySignal { get; } = new();
    public List<TaskSyncRecord> Staged { get; } = [];
    public bool FailCommit { get; set; }
    private string? _stagedEpoch;
    private long _stagedCursor;

    public void AddTask(TaskItemDto task, bool pending = true, long baseRevision = 0)
    {
        Records.RemoveAll(record => record.Task.Id == task.Id);
        Records.Add(new(task, false, baseRevision, null, []));
        if (!pending) return;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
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
        }, SyncCanonicalJson.Options));
        Pending.RemoveAll(item => item.Key == "task." + task.Id);
        Pending.Add(new("op-" + task.Id.ToString("N"), "task", "task." + task.Id, document.RootElement.GetRawText(), null, 0, DateTimeOffset.UnixEpoch));
    }

    public Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(Records.ToArray()));

    public Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ListPendingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<TaskSyncPending>>.Success(Pending.ToArray()));

    public Task<OperationResult<TaskSyncRecord?>> GetItemAsync(string kind, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<TaskSyncRecord?>.Success(Records.FirstOrDefault(record => kind == "task" && "task." + record.Task.Id == key)));

    public Task<OperationResult<long>> GetCursorAsync(CancellationToken cancellationToken = default)
    {
        CursorReadSignal.Increment();
        return Task.FromResult(OperationResult<long>.Success(Cursor));
    }

    public Task<OperationResult<string?>> GetEpochAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<string?>.Success(Epoch));

    public Task<OperationResult> FreezePendingCommandAsync(string operationId, string commandJson, string account, CancellationToken cancellationToken = default)
    {
        var index = Pending.FindIndex(item => item.OperationId == operationId);
        if (index >= 0) Pending[index] = Pending[index] with { FrozenCommandJson = commandJson, FrozenAccount = account };
        return Task.FromResult(OperationResult.Success());
    }
    public Task<OperationResult> MarkPushedAsync(string operationId, long revision, CancellationToken cancellationToken = default)
    {
        var pending = Pending.FirstOrDefault(item => item.OperationId == operationId);
        if (pending is null) return Task.FromResult(OperationResult.Success());
        Pending.RemoveAll(item => item.OperationId == operationId);
        var index = Records.FindIndex(record => "task." + record.Task.Id == pending.Key);
        if (index >= 0) Records[index] = Records[index] with { ServerRevision = revision };
        Cursor = revision;
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult> RenamePendingAsync(string oldOperationId, string newOperationId, CancellationToken cancellationToken = default)
    {
        var index = Pending.FindIndex(item => item.OperationId == oldOperationId);
        if (index >= 0) Pending[index] = Pending[index] with { OperationId = newOperationId };
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult> UpdatePendingPayloadAsync(string operationId, string payloadJson, CancellationToken cancellationToken = default)
    {
        var index = Pending.FindIndex(item => item.OperationId == operationId);
        if (index >= 0) Pending[index] = Pending[index] with { PayloadJson = payloadJson };
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken = default)
    {
        foreach (var record in records)
        {
            Records.RemoveAll(existing => existing.Task.Id == record.Task.Id);
            if (!record.Deleted) Records.Add(record);
        }
        Cursor = cursor;
        Epoch = epoch;
        ApplySignal.Increment();
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default)
    {
        ReplaceCalls++;
        Records.Clear();
        Records.AddRange(records);
        Epoch = epoch;
        Cursor = cursor;
        // 待发队列按契约保留。
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult<int>> ConflictsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<int>.Success(ConflictCount));

    public Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default)
    {
        Staged.Clear();
        Staged.AddRange(records);
        _stagedEpoch = epoch;
        _stagedCursor = cursor;
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, SettingsRestoreOperation? settings, ISettingsRestoreTransaction? settingsRestore, CancellationToken cancellationToken = default)
    {
        if (FailCommit) return Task.FromResult(OperationResult.Failure(new(ErrorCodes.StorageUnavailable, "提交失败。")));
        if (epoch != _stagedEpoch || cursor != _stagedCursor)
            return Task.FromResult(OperationResult.Failure(new(ErrorCodes.ValidationFailed, "epoch/cursor 与暂存不一致。")));
        CommitCalls++;
        Records.Clear();
        Records.AddRange(records);
        Epoch = epoch;
        Cursor = cursor;
        // sync_outbox 在恢复后仍保留。
        return Task.FromResult(OperationResult.Success());
    }
}

internal sealed class FakeTaskChangeSource : ITaskChangeSource
{
    private readonly List<Action<TaskChange>> _observers = [];

    public int Subscribers => _observers.Count;

    public IDisposable Subscribe(Action<TaskChange> observer)
    {
        _observers.Add(observer);
        return new Subscription(this, observer);
    }

    public void Publish(TaskChange change)
    {
        foreach (var observer in _observers.ToArray()) observer(change);
    }

    private sealed class Subscription(FakeTaskChangeSource owner, Action<TaskChange> observer) : IDisposable
    {
        public void Dispose() => owner._observers.Remove(observer);
    }
}

internal sealed class FakeTaskTransferApi : ITaskTransferApi
{
    public List<TaskItemDto> Tasks { get; } = [];
    public List<TaskAttachmentDto> Attachments { get; } = [];
    public Dictionary<Guid, byte[]> Blobs { get; } = [];
    public IReadOnlyList<TaskItemDto>? Replaced { get; private set; }
    public List<Guid> ImportedAttachments { get; } = [];
    public List<Guid> DeletedAttachments { get; } = [];
    public int Sweeps { get; private set; }
    public OperationResult ReplaceResult { get; set; } = OperationResult.Success();
    public OperationResult? ImportResult { get; set; }

    public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ExportAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));

    public Task<OperationResult> ReplaceAllAsync(IReadOnlyList<TaskItemDto> tasks, CancellationToken cancellationToken = default)
    {
        if (!ReplaceResult.IsSuccess) return Task.FromResult(ReplaceResult);
        Replaced = tasks;
        Tasks.Clear();
        Tasks.AddRange(tasks);
        // 真实实现先在一个事务里清空 tasks 表，task_attachments 的 ON DELETE CASCADE 因此删掉全部附件行，
        // 备份里的附件随后由 ImportAttachmentAsync 重新落库；磁盘文件由 SweepOrphanAttachmentsAsync 收尾。
        Attachments.Clear();
        Blobs.Clear();
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ExportAttachmentsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(
            Attachments.OrderBy(item => item.AddedAtUtc).ThenBy(item => item.Id).ToArray()));

    public Task<OperationResult<TaskAttachmentExportDto>> OpenAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var attachment = Attachments.FirstOrDefault(item => item.Id == attachmentId);
        if (attachment is null || !Blobs.TryGetValue(attachmentId, out var bytes))
            return Task.FromResult(OperationResult<TaskAttachmentExportDto>.Failure(new(SyncErrorCodes.SnapshotInvalid, "附件不存在。")));
        return Task.FromResult(OperationResult<TaskAttachmentExportDto>.Success(
            new(attachment, new MemoryStream(bytes, writable: false), FakeSyncTransport.Sha256(bytes))));
    }

    public async Task<OperationResult> ImportAttachmentAsync(
        TaskAttachmentDto attachment, string sourcePath, CancellationToken cancellationToken = default)
    {
        if (ImportResult is { IsSuccess: false } failure) return failure;
        Blobs[attachment.Id] = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        if (Attachments.All(item => item.Id != attachment.Id)) Attachments.Add(attachment);
        ImportedAttachments.Add(attachment.Id);
        return OperationResult.Success();
    }

    public Task<OperationResult> DeleteAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        Remove(attachmentId);
        DeletedAttachments.Add(attachmentId);
        return Task.FromResult(OperationResult.Success());
    }

    public Task<OperationResult<int>> RemoveAttachmentsNotInAsync(
        IReadOnlyCollection<Guid> keepIds, CancellationToken cancellationToken = default)
    {
        var keep = keepIds.ToHashSet();
        var stale = Attachments.Where(item => !keep.Contains(item.Id)).ToArray();
        foreach (var attachment in stale) Remove(attachment.Id);
        return Task.FromResult(OperationResult<int>.Success(stale.Length));
    }

    public Task<OperationResult<int>> SweepOrphanAttachmentsAsync(CancellationToken cancellationToken = default)
    {
        Sweeps++;
        return Task.FromResult(OperationResult<int>.Success(0));
    }

    private void Remove(Guid attachmentId)
    {
        Attachments.RemoveAll(item => item.Id == attachmentId);
        Blobs.Remove(attachmentId);
    }
}

internal sealed class FakeSettings : ISettingsCore
{
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
    public List<SettingDefinition> Definitions { get; } = [];
    public List<ISettingSource> Sources { get; } = [];
    public List<IReadOnlyDictionary<string, object?>> Commits { get; } = [];
    public bool FailEdit { get; set; }

    public static SettingDefinition Definition(string id, SettingPersistence persistence, SettingValueKind kind = SettingValueKind.String) =>
        new(id, "test", id, id, kind, null, null, null, null, SettingsGroup.Tasks, SettingCategory.Normal,
            SettingApplyMode.Immediate, persistence, DisplayNameKey: "Settings.Setting." + id);

    public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success(Definitions.ToArray()));

    public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?>(Values, StringComparer.Ordinal)));

    public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) =>
        FailEdit
            ? Task.FromResult(OperationResult<ISettingsEditSession>.Failure(new(ErrorCodes.CapabilityUnavailable, "设置编辑不可用。")))
            : Task.FromResult(OperationResult<ISettingsEditSession>.Success(new Session(this)));

    public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
        IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));

    public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());

    public IDisposable Register(ISettingSource source)
    {
        Sources.Add(source);
        Definitions.AddRange(source.Definitions.Where(definition => Definitions.All(existing => existing.Id != definition.Id)));
        return new Registration(() =>
        {
            Sources.Remove(source);
            Definitions.RemoveAll(definition => definition.ModuleId == source.ModuleId);
        });
    }

    public async Task ApplySourcesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = new Dictionary<string, object?>(Values, StringComparer.Ordinal);
        foreach (var source in Sources.ToArray()) await source.ApplyAsync(snapshot, cancellationToken);
    }

    private sealed class Registration(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
    }

    private sealed class Session(FakeSettings owner) : ISettingsEditSession
    {
        private readonly Dictionary<string, object?> _pending = new(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, object?> SavedValues => owner.Values;

        public Task<OperationResult<SettingPreviewResult>> PreviewAsync(
            IReadOnlyDictionary<string, object?> cumulativeChanges, long revision, CancellationToken cancellationToken = default)
        {
            foreach (var (key, value) in cumulativeChanges) _pending[key] = value;
            return Task.FromResult(OperationResult<SettingPreviewResult>.Success(new(
                revision,
                new Dictionary<string, OperationError>(),
                new Dictionary<string, OperationError>(),
                [],
                [])));
        }

        public Task<OperationResult<SettingsCommitResult>> CommitAsync(long expectedRevision, CancellationToken cancellationToken = default)
        {
            owner.Commits.Add(new Dictionary<string, object?>(_pending, StringComparer.Ordinal));
            foreach (var (key, value) in _pending) owner.Values[key] = value;
            _pending.Clear();
            return Task.FromResult(OperationResult<SettingsCommitResult>.Success(new(new Dictionary<string, OperationError>())));
        }

        public Task<OperationResult> DiscardAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>手动推进的时钟：后台循环里的 <c>Task.Delay(间隔, TimeProvider)</c> 只有调用方推进时才到点。</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync) return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal void Advance(TimeSpan delta)
    {
        List<ManualTimer> due = [];
        lock (_sync)
        {
            _now += delta;
            due.AddRange(_timers.Where(timer => timer.DueUtc is { } dueUtc && dueUtc <= _now));
        }
        // 回调在锁外同步执行：回调内部可能再次读取时钟或注册计时器。
        foreach (var timer in due) timer.Fire(_now);
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private DateTimeOffset? _dueUtc;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private bool _disposed;

        internal ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            lock (owner._sync) owner._timers.Add(this);
        }

        internal DateTimeOffset? DueUtc
        {
            get { lock (_owner._sync) return _dueUtc; }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._sync)
            {
                if (_disposed) return false;
                _period = period;
                _dueUtc = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._now + dueTime;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._sync)
            {
                _disposed = true;
                _dueUtc = null;
                _owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Fire(DateTimeOffset now)
        {
            lock (_owner._sync)
            {
                if (_disposed || _dueUtc is null) return;
                if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                {
                    _dueUtc = null;
                    _owner._timers.Remove(this);
                }
                else
                {
                    _dueUtc = now + _period;
                }
            }
            _callback(_state);
        }
    }
}
