using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Projection;

/// <summary>
/// Owner-isolated SQLite store. Authoritative tasks, tombstones, attachment
/// metadata, command intent, render version and cursor commit in one transaction.
/// </summary>
public sealed class TaskProjection : IAsyncDisposable
{
    public const int CurrentSchemaVersion = 2;
    public const string DirectoryName = "projections-v4";

    private const string SchemaSql = """
        PRAGMA user_version = 2;
        CREATE TABLE projection_meta(
            singleton INTEGER PRIMARY KEY CHECK(singleton=1),
            owner_key TEXT NOT NULL,
            schema_version INTEGER NOT NULL CHECK(schema_version=2),
            baseline_snapshot_id TEXT NULL,
            baseline_server_revision INTEGER NULL,
            baseline_created_at TEXT NULL,
            epoch TEXT NULL,
            cursor TEXT NULL,
            restored_at_utc TEXT NOT NULL,
            render_version INTEGER NOT NULL DEFAULT 0,
            last_successful_sync_at_utc TEXT NULL,
            migration_state TEXT NOT NULL DEFAULT 'restoring',
            blocked_error TEXT NULL);
        CREATE TABLE tasks(
            owner_key TEXT NOT NULL,
            id TEXT NOT NULL,
            title TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            authoritative_payload_json TEXT NOT NULL,
            revision INTEGER NOT NULL,
            server_revision INTEGER NOT NULL CHECK(server_revision>0),
            is_completed INTEGER NOT NULL,
            archived_at_utc TEXT NULL,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            base_proof_json TEXT NULL,
            PRIMARY KEY(owner_key,id));
        CREATE INDEX tasks_visible ON tasks(owner_key,archived_at_utc,is_completed,updated_at_utc DESC,id);
        CREATE TABLE task_tombstones(
            owner_key TEXT NOT NULL,
            id TEXT NOT NULL,
            server_revision INTEGER NOT NULL CHECK(server_revision>0),
            deleted_at_utc TEXT NULL,
            PRIMARY KEY(owner_key,id));
        CREATE TABLE attachments(
            owner_key TEXT NOT NULL,
            id TEXT NOT NULL,
            task_id TEXT NOT NULL,
            file_name TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            added_at_utc TEXT NOT NULL,
            server_revision INTEGER NOT NULL,
            payload_json TEXT NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(owner_key,id));
        CREATE INDEX attachments_task ON attachments(owner_key,task_id,deleted,id);
        CREATE TABLE command_queue(
            owner_key TEXT NOT NULL,
            item_key TEXT NOT NULL,
            intent_generation INTEGER NOT NULL,
            intent_kind TEXT NOT NULL,
            intent_json TEXT NOT NULL,
            operation_id TEXT NULL,
            request_json TEXT NULL,
            request_sha256 TEXT NULL,
            base_server_revision INTEGER NOT NULL,
            client_revision INTEGER NOT NULL,
            base_proof_json TEXT NULL,
            state TEXT NOT NULL,
            attempt_count INTEGER NOT NULL DEFAULT 0,
            next_attempt_at_utc TEXT NULL,
            last_error_code TEXT NULL,
            dispatch_stage TEXT NOT NULL DEFAULT 'not_sent',
            next_intent_json TEXT NULL,
            next_base_proof_json TEXT NULL,
            next_base_server_revision INTEGER NULL,
            next_client_revision INTEGER NULL,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            PRIMARY KEY(owner_key,item_key));
        CREATE TABLE sync_conflicts(
            owner_key TEXT NOT NULL,
            conflict_id TEXT NOT NULL,
            item_key TEXT NOT NULL,
            base_server_revision INTEGER NOT NULL,
            authoritative_json TEXT NULL,
            local_intent_json TEXT NOT NULL,
            reason TEXT NOT NULL,
            status TEXT NOT NULL,
            operation_id TEXT NULL,
            created_at_utc TEXT NOT NULL,
            resolved_at_utc TEXT NULL,
            PRIMARY KEY(owner_key,conflict_id));
        CREATE INDEX conflicts_item ON sync_conflicts(owner_key,item_key,status);
        CREATE TABLE legacy_tasks(
            owner_key TEXT NOT NULL,
            id TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            server_revision INTEGER NOT NULL,
            PRIMARY KEY(owner_key,id));
        """;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SqliteConnection _connection;
    private readonly string _ownerKey;

    private TaskProjection(SqliteConnection connection, string ownerKey)
    {
        _connection = connection;
        _ownerKey = ownerKey;
    }

    public string OwnerKey => _ownerKey;
    public ProjectionBaseline? Baseline { get; private set; }
    public string? Cursor { get; private set; }
    public string? Epoch { get; private set; }
    public long RenderVersion { get; private set; }
    public string MigrationState { get; private set; } = "restoring";

    public static async Task<ProjectionOpenResult> OpenAsync(
        ProjectionIdentity identity,
        string rootDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var directory = Path.Combine(rootDirectory, DirectoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, identity.OwnerKey + ".db");
        var exists = File.Exists(path);
        if (!exists && HasRecoveryMarker(directory, identity.OwnerKey))
        {
            exists = false;
        }
        else if (exists && HasRecoveryMarker(directory, identity.OwnerKey))
        {
            // A recovery marker means this is a fresh v2 database after quarantine.
            // Validate it as an ordinary database; do not quarantine repeatedly.
        }

        SqliteConnection? connection = null;
        try
        {
            connection = await OpenConnectionAsync(path, cancellationToken).ConfigureAwait(false);
            var version = await ReadUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (exists && version != CurrentSchemaVersion)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return ProjectionOpenResult.Failed(ProjectionOpenStatus.SchemaMismatch, "projection.schema");
            }

            if (!exists)
            {
                await CreateAsync(connection, identity, cancellationToken).ConfigureAwait(false);
                await TryMigrateLegacyAsync(connection, identity, rootDirectory, cancellationToken).ConfigureAwait(false);
            }

            var projection = new TaskProjection(connection, identity.OwnerKey);
            await projection.LoadMetaAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(projection._ownerKey, identity.OwnerKey, StringComparison.Ordinal))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return ProjectionOpenResult.Failed(ProjectionOpenStatus.OwnerMismatch, "projection.owner");
            }

            return ProjectionOpenResult.Opened(projection);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidOperationException or FormatException)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            var status = ClassifyOpenFailure(exception);
            if (status == ProjectionOpenStatus.Corrupt && !exists && HasRecoveryMarker(directory, identity.OwnerKey))
            {
                // A failed create may leave a partial database; retrying it is safe
                // only while it is still explicitly in the restoring state.
                try { if (File.Exists(path)) { File.Delete(path); } } catch (IOException) { }
            }
            if (status == ProjectionOpenStatus.Corrupt && exists && !HasRecoveryMarker(directory, identity.OwnerKey))
            {
                SqliteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                QuarantineOnce(directory, identity.OwnerKey);
                if (File.Exists(path))
                {
                    return ProjectionOpenResult.Failed(ProjectionOpenStatus.Io, "projection.quarantine_pending");
                }
                return ProjectionOpenResult.Failed(ProjectionOpenStatus.Corrupt, "projection.recovery_required");
            }

            return ProjectionOpenResult.Failed(status, status switch
            {
                ProjectionOpenStatus.OwnerMismatch => "projection.owner",
                ProjectionOpenStatus.SchemaMismatch => "projection.schema",
                ProjectionOpenStatus.Busy => "projection.busy",
                ProjectionOpenStatus.Io => "projection.io",
                _ => "projection.corrupt",
            });
        }
    }

    /// <summary>Atomically records the latest user intent and its display payload.</summary>
    public Task<CommandResult> EnqueueIntentAsync(
        Guid taskId, TaskAction action, string deviceId, DateTimeOffset now, CancellationToken cancellationToken) =>
        EnqueueIntentAsync(taskId, action, deviceId, now, desiredCompletion: null, cancellationToken);

    public async Task<CommandResult> EnqueueIntentAsync(
        Guid taskId, TaskAction action, string deviceId, DateTimeOffset now, bool? desiredCompletion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var result = await EnqueueIntentCoreAsync(taskId, action, now, transaction, cancellationToken, desiredCompletion).ConfigureAwait(false);
            if (result.Outcome == CommandOutcome.Queued)
            {
                await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("write_intent", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CommandQueueView?> GetQueueAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetQueueCoreAsync(taskId, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Drops every queued local intent after an authoritative snapshot has
    /// replaced the task rows. The mobile app is read-only; keeping old intents
    /// would otherwise leave optimistic wording in the queue forever.
    /// </summary>
    private async Task<CommandResult> EnqueueIntentCoreAsync(Guid taskId, TaskAction action, DateTimeOffset now,
        System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken, bool? desiredCompletion = null)
    {
        var task = await FindCoreAsync(taskId, transaction, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return new CommandResult(CommandOutcome.NotFound, "任务不在当前账号投影中，请刷新");
        }

        var queue = await GetQueueCoreAsync(task.Id, transaction, cancellationToken).ConfigureAwait(false);
        if (queue?.State == "conflict")
        {
            return new CommandResult(CommandOutcome.Conflict, "任务存在同步冲突，请先处理");
        }

        if (action == TaskAction.Complete && task.IsCompleted && desiredCompletion != false
            && (queue is null || queue.State == "pending"))
        {
            return new CommandResult(CommandOutcome.AlreadyApplied, "任务已完成");
        }

        if (action == TaskAction.Archive && task.IsArchived
            && (queue is null || queue.State == "pending"))
        {
            return new CommandResult(CommandOutcome.AlreadyApplied, "任务已归档");
        }

        var source = queue?.NextIntentJson ?? queue?.IntentJson ?? task.PayloadJson;
        var targetCompletion = action == TaskAction.Complete ? true
            : action == TaskAction.ToggleComplete ? desiredCompletion ?? !TaskPayload.IsCompleted(source) : (bool?)null;
        var payload = action switch
        {
            TaskAction.Complete => TaskPayload.SetComplete(source, true, now),
            TaskAction.ToggleComplete => TaskPayload.SetComplete(source, targetCompletion!.Value, now),
            TaskAction.Archive => TaskPayload.SetArchived(source, now),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        if (string.Equals(payload, source, StringComparison.Ordinal))
        {
            return new CommandResult(CommandOutcome.AlreadyApplied, "操作已保存");
        }

        var generation = (queue?.IntentGeneration ?? 0) + 1;
        var intentKind = action == TaskAction.Archive ? "archive" : "complete";
        var clientRevision = TaskPayload.ReadRevision(payload);
        if (queue is null)
        {
            await ExecuteAsync("""
                INSERT INTO command_queue(owner_key,item_key,intent_generation,intent_kind,intent_json,
                    operation_id,base_server_revision,client_revision,base_proof_json,state,created_at_utc,updated_at_utc)
                VALUES($owner,$key,$generation,$kind,$intent,$operation,$base,$clientRevision,$proof,'pending',$now,$now);
                """, transaction, cancellationToken,
                ("$key", Key(task.Id)), ("$generation", generation),
                ("$kind", intentKind), ("$intent", payload),
                ("$operation", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)),
                ("$base", task.ServerRevision), ("$clientRevision", clientRevision),
                ("$proof", task.BaseProofJson), ("$now", WireTime(now))).ConfigureAwait(false);
        }
        else if (queue.State == "pending")
        {
            // A request that has not been materialized can be replaced in place.
            // The placeholder key is stable, and a later materialization computes
            // the final immutable body and digest once.
            await ExecuteAsync("""
                UPDATE command_queue SET intent_generation=$generation,intent_kind=$kind,intent_json=$intent,
                    client_revision=$clientRevision,request_json=NULL,request_sha256=NULL,
                    last_error_code=NULL,updated_at_utc=$now
                WHERE owner_key=$owner AND item_key=$key AND state='pending';
                """, transaction, cancellationToken,
                ("$key", Key(task.Id)), ("$generation", generation),
                ("$kind", intentKind), ("$intent", payload),
                ("$clientRevision", clientRevision), ("$now", WireTime(now))).ConfigureAwait(false);
        }
        else
        {
            // ready/in_flight/unknown requests are immutable. Only the successor
            // intent changes; its key/base are generated after acknowledgement.
            await ExecuteAsync("""
                UPDATE command_queue SET intent_generation=$generation,intent_kind=$kind,
                    next_intent_json=$intent,next_base_proof_json=NULL,next_base_server_revision=NULL,
                    next_client_revision=$clientRevision,updated_at_utc=$now
                WHERE owner_key=$owner AND item_key=$key;
                """, transaction, cancellationToken,
                ("$key", Key(task.Id)), ("$generation", generation),
                ("$kind", intentKind), ("$intent", payload),
                ("$clientRevision", clientRevision), ("$now", WireTime(now))).ConfigureAwait(false);
        }

        await UpdateDisplayPayloadAsync(task.Id, payload, transaction, cancellationToken).ConfigureAwait(false);
        return new CommandResult(CommandOutcome.Queued, "已保存，待同步");
    }

    public async Task DiscardCommandsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("DELETE FROM command_queue WHERE owner_key=$owner;", transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("discard_commands", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CommandQueueView>> ListCommandsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = new List<CommandQueueView>();
            await using var command = CreateCommand("""
                SELECT item_key,intent_generation,intent_kind,intent_json,operation_id,request_json,request_sha256,
                    base_server_revision,client_revision,state,attempt_count,next_attempt_at_utc,last_error_code,base_proof_json,
                    next_intent_json,next_base_proof_json,next_base_server_revision,next_client_revision
                FROM command_queue WHERE owner_key=$owner ORDER BY created_at_utc,item_key;
                """, null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(MapQueue(reader));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CommandMaterialization> MaterializeNextAsync(string deviceId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var command = CreateCommand("""
                SELECT item_key FROM command_queue
                WHERE owner_key=$owner AND state IN('pending','ready')
                    AND (next_attempt_at_utc IS NULL OR next_attempt_at_utc<=$now)
                ORDER BY created_at_utc,item_key LIMIT 1;
                """, transaction);
            command.Parameters.AddWithValue("$now", WireTime(DateTimeOffset.UtcNow));
            var key = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (key is null || !Guid.TryParse(key, out var id))
            {
                throw new InvalidOperationException("sync.no_ready_command");
            }

            var queue = await GetQueueCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("sync.command_missing");
            var task = await FindCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false);
            if (task is null)
            {
                await SetQueueBlockedAsync(id, "task_deleted", queue.NextIntentJson ?? queue.IntentJson, DateTimeOffset.UtcNow, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("sync.task_deleted");
            }

            if (!await HasCompleteAttachmentMetadataAsync(task with { PayloadJson = queue.IntentJson }, transaction, cancellationToken).ConfigureAwait(false))
            {
                await SetQueueBlockedAsync(id, "attachment_metadata_required", queue.IntentJson, DateTimeOffset.UtcNow, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("sync.attachment_metadata_required");
            }

            if (queue.BaseServerRevision <= 0)
            {
                await SetQueueBlockedAsync(id, "sync.base_revision_missing", queue.IntentJson, DateTimeOffset.UtcNow, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("sync.base_revision_missing");
            }

            ChangePushRequestDto request;
            string requestJson;
            string digest;
            if (queue.RequestJson is not null && queue.RequestSha256 is not null)
            {
                request = WireJson.Deserialize<ChangePushRequestDto>(queue.RequestJson)
                    ?? throw new InvalidOperationException("sync.request_invalid");
                requestJson = queue.RequestJson;
                digest = queue.RequestSha256;
                if (!string.Equals(digest, CanonicalJsonV2.RequestDigest(request), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("sync.request_digest_mismatch");
                }
            }
            else
            {
                // The placeholder was generated at intent time as a random 128-bit
                // lowercase N Guid. Materialization keeps it immutable.
                var operationId = queue.OperationId
                    ?? throw new InvalidOperationException("sync.operation_id_missing");

                request = new ChangePushRequestDto
                {
                    Protocol = 2,
                    DeviceId = deviceId,
                    Kind = SyncKinds.Task,
                    Key = Key(id),
                    Payload = Parse(queue.IntentJson),
                    Deleted = false,
                    BaseServerRevision = queue.BaseServerRevision,
                    BaseProof = ParseNullable(queue.BaseProofJson),
                    ClientRevision = queue.ClientRevision,
                    ClientOperationId = operationId,
                    IdempotencyKey = operationId,
                    Attachments = [],
                };
                requestJson = WireJson.Serialize(request);
                digest = CanonicalJsonV2.RequestDigest(request);
            }

            await ExecuteAsync("""
                UPDATE command_queue SET request_json=$request,request_sha256=$digest,operation_id=$operation,state='in_flight',
                    dispatch_stage='not_sent',attempt_count=attempt_count+1,updated_at_utc=$now
                WHERE owner_key=$owner AND item_key=$key AND state IN('pending','ready');
                """, transaction, cancellationToken,
                ("$key", Key(id)), ("$request", requestJson), ("$digest", digest),
                ("$operation", request.ClientOperationId), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new CommandMaterialization(request.ClientOperationId, request, requestJson, digest);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("materialize", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkDispatchAsync(string operationId, CommandDispatchStage stage, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("""
                UPDATE command_queue SET dispatch_stage=$stage,state=CASE WHEN $stage='sent' THEN 'unknown' ELSE state END,
                    updated_at_utc=$now WHERE owner_key=$owner AND operation_id=$operation;
                """, transaction, cancellationToken,
                ("$stage", stage == CommandDispatchStage.Sent ? "sent" : "not_sent"),
                ("$operation", operationId), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecoverInFlightAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // dispatch_stage is the durable proof of whether the request could
            // have left the device. Only sent requests become Unknown; a crash
            // before send returns to the pending queue with the same key/body.
            await ExecuteAsync("""
                UPDATE command_queue SET state=CASE WHEN dispatch_stage='sent' THEN 'unknown' ELSE 'pending' END,
                    last_error_code=CASE WHEN dispatch_stage='sent' THEN 'sync.process_recovered' ELSE last_error_code END,
                    updated_at_utc=$now
                WHERE owner_key=$owner AND state='in_flight';
                """, transaction, cancellationToken, ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkUnknownAsync(string operationId, string errorCode, DateTimeOffset? retryAt, CancellationToken cancellationToken) =>
        await MarkStateAsync(operationId, "unknown", errorCode, retryAt, cancellationToken).ConfigureAwait(false);

    public async Task MarkRateLimitedAsync(string operationId, DateTimeOffset? retryAt, CancellationToken cancellationToken) =>
        await MarkStateAsync(operationId, "unknown", "sync.rate_limited", retryAt, cancellationToken).ConfigureAwait(false);

    public async Task MarkBlockedAsync(string operationId, string errorCode, CancellationToken cancellationToken) =>
        await MarkStateAsync(operationId, "blocked", errorCode, null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Returns an <c>unknown</c> queue row to <c>ready</c> so the same immutable
    /// operation can be sent again. The row is never deleted; <c>operation_id</c>,
    /// <c>request_json</c>, <c>request_sha256</c> and <c>attempt_count</c> are kept
    /// untouched. Only the retry window is rewritten, using the caller's backoff.
    /// </summary>
    public async Task ReturnUnknownToReadyAsync(string operationId, DateTimeOffset retryAt, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("""
                UPDATE command_queue SET state='ready',last_error_code=NULL,next_attempt_at_utc=$retry,updated_at_utc=$now
                WHERE owner_key=$owner AND operation_id=$operation AND state='unknown';
                """, transaction, cancellationToken,
                ("$operation", operationId), ("$retry", WireTime(retryAt)), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("return_unknown", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkCapabilityUnsupportedAsync(string errorCode, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("UPDATE projection_meta SET blocked_error=$error WHERE owner_key=$owner;", transaction, cancellationToken, ("$error", errorCode)).ConfigureAwait(false);
            await ExecuteAsync("""
                UPDATE command_queue SET state='pending',last_error_code=$error,updated_at_utc=$now
                WHERE owner_key=$owner AND state IN('pending','ready');
                """, transaction, cancellationToken, ("$error", errorCode), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkConflictAsync(
        string operationId,
        string reason,
        SyncConflictCurrentDto? current,
        string epoch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var queue = await GetQueueByOperationCoreAsync(operationId, transaction, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("sync.command_missing");
            var currentJson = current is null ? null : WireJson.Serialize(current);
            await ExecuteAsync("""
                INSERT INTO sync_conflicts(owner_key,conflict_id,item_key,base_server_revision,authoritative_json,
                    local_intent_json,reason,status,operation_id,created_at_utc)
                VALUES($owner,$conflict,$key,$base,$current,$intent,$reason,'pending',$operation,$now);
                """, transaction, cancellationToken,
                ("$conflict", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)),
                ("$key", queue.ItemKey), ("$base", queue.BaseServerRevision), ("$current", currentJson),
                ("$intent", queue.NextIntentJson ?? queue.IntentJson), ("$reason", reason),
                ("$operation", operationId), ("$now", WireTime(now))).ConfigureAwait(false);
            if (current is not null)
            {
                await ApplyChangeCoreAsync(AuthoritativeChange.From(current), transaction, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync("""
                UPDATE command_queue SET state='conflict',last_error_code=$reason,updated_at_utc=$now
                WHERE owner_key=$owner AND operation_id=$operation;
                """, transaction, cancellationToken, ("$operation", operationId), ("$reason", reason), ("$now", WireTime(now))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncConflictRecord>> ListConflictsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = new List<SyncConflictRecord>();
            await using var command = CreateCommand("""
                SELECT conflict_id,item_key,base_server_revision,authoritative_json,local_intent_json,reason,status,operation_id,created_at_utc
                FROM sync_conflicts WHERE owner_key=$owner ORDER BY created_at_utc,conflict_id;
                """, null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new SyncConflictRecord(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), ParseWireTime(reader.GetString(8))));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Shared push/pull/conflight entry point: per-item CAS and epoch/cursor validation.</summary>
    public async Task ApplyAuthoritativeAsync(
        string epoch,
        IReadOnlyList<AuthoritativeChange> changes,
        string? nextCursor,
        bool advanceCursor,
        DateTimeOffset successfulAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (!IsEpoch(epoch))
        {
            throw new InvalidOperationException("sync.epoch_invalid");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var knownEpoch = await ReadStringMetaAsync("epoch", transaction, cancellationToken).ConfigureAwait(false);
            if (knownEpoch is not null && !string.Equals(knownEpoch, epoch, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("sync.epoch_changed");
            }

            if (advanceCursor)
            {
                ValidateCursor(Cursor, nextCursor);
            }

            foreach (var change in changes)
            {
                await ApplyChangeCoreAsync(change, transaction, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync("""
                UPDATE projection_meta SET epoch=$epoch,cursor=CASE WHEN $advance=1 THEN $cursor ELSE cursor END,
                    last_successful_sync_at_utc=$successfulAt,migration_state='ready',blocked_error=NULL
                WHERE owner_key=$owner;
                """, transaction, cancellationToken,
                ("$epoch", epoch), ("$advance", advanceCursor ? 1 : 0), ("$cursor", nextCursor),
                ("$successfulAt", WireTime(successfulAt))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Epoch = epoch;
            MigrationState = "ready";
            if (advanceCursor)
            {
                Cursor = nextCursor;
            }

            await LoadMetaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("apply_authoritative", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ConfirmCommandAsync(
        string operationId,
        string requestSha256,
        string epoch,
        IReadOnlyList<AuthoritativeChange> changes,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var queue = await GetQueueByOperationCoreAsync(operationId, transaction, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("sync.command_missing");
            if (!string.Equals(queue.RequestSha256, requestSha256, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("sync.receipt_digest_mismatch");
            }

            var knownEpoch = await ReadStringMetaAsync("epoch", transaction, cancellationToken).ConfigureAwait(false);
            if (knownEpoch is not null && !string.Equals(knownEpoch, epoch, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("sync.epoch_changed");
            }

            var taskChange = changes.LastOrDefault(change => change.Kind == SyncKinds.Task && change.Key == queue.ItemKey)
                ?? throw new InvalidOperationException("sync.receipt_task_missing");
            foreach (var change in changes)
            {
                await ApplyChangeCoreAsync(change, transaction, cancellationToken).ConfigureAwait(false);
            }

            if (queue.NextIntentJson is null)
            {
                await ExecuteAsync("DELETE FROM command_queue WHERE owner_key=$owner AND operation_id=$operation;",
                    transaction, cancellationToken, ("$operation", operationId)).ConfigureAwait(false);
                if (Guid.TryParse(queue.ItemKey, out var id))
                {
                    var current = await FindCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false);
                    if (current is not null)
                    {
                        await UpdateDisplayPayloadAsync(id, current.AuthoritativePayloadJson, transaction, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                var task = Guid.TryParse(queue.ItemKey, out var id)
                    ? await FindCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false)
                    : null;
                if (task is null || task.ServerRevision != taskChange.ServerRevision)
                {
                    // A late receipt is still confirmation. A newer authoritative row
                    // requires a fresh snapshot/source proof before a successor write.
                    await ExecuteAsync("""
                        UPDATE command_queue SET intent_json=$intent,next_intent_json=NULL,
                            request_json=NULL,request_sha256=NULL,base_server_revision=0,client_revision=$clientRevision,
                            base_proof_json=NULL,next_base_proof_json=NULL,next_base_server_revision=NULL,next_client_revision=NULL,
                            state='blocked',last_error_code='sync.fresh_snapshot_required',updated_at_utc=$now
                        WHERE owner_key=$owner AND operation_id=$operation;
                        """, transaction, cancellationToken,
                        ("$intent", queue.NextIntentJson), ("$clientRevision", queue.NextClientRevision ?? queue.ClientRevision),
                        ("$operation", operationId), ("$now", WireTime(now))).ConfigureAwait(false);
                }
                else
                {
                    var proof = WireJson.Serialize(new { sourceOperation = operationId });
                    await ExecuteAsync("""
                        UPDATE command_queue SET intent_json=$intent,next_intent_json=NULL,
                            operation_id=$newOperation,request_json=NULL,request_sha256=NULL,
                            base_server_revision=$base,client_revision=$clientRevision,base_proof_json=$proof,
                            next_base_proof_json=NULL,next_base_server_revision=NULL,next_client_revision=NULL,
                            state='pending',attempt_count=0,next_attempt_at_utc=NULL,last_error_code=NULL,
                            dispatch_stage='not_sent',updated_at_utc=$now
                        WHERE owner_key=$owner AND operation_id=$operation;
                        """, transaction, cancellationToken,
                        ("$intent", queue.NextIntentJson),
                        ("$newOperation", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)),
                        ("$base", taskChange.ServerRevision),
                        ("$clientRevision", queue.NextClientRevision ?? queue.ClientRevision),
                        ("$proof", proof), ("$operation", operationId), ("$now", WireTime(now))).ConfigureAwait(false);
                }
            }

            await ExecuteAsync("""
                UPDATE projection_meta SET epoch=$epoch,last_successful_sync_at_utc=$now,migration_state='ready',blocked_error=NULL
                WHERE owner_key=$owner;
                """, transaction, cancellationToken, ("$epoch", epoch), ("$now", WireTime(now))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await LoadMetaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("confirm_command", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Lifts the queue rows parked as <c>blocked</c> by a snapshot-dependent condition
    /// (<c>sync.fresh_snapshot_required</c>, <c>sync.base_revision_missing</c>,
    /// <c>attachment_metadata_required</c>) so a successful snapshot can rebuild their base.
    /// The rows are removed here and re-applied from their stored intent payload once the
    /// fresh task rows exist. Permanent blocks (<c>task_deleted</c>, server rejections) are
    /// left untouched. The payload — not the kind alone — carries the toggle direction.
    /// </summary>
    private async Task<List<(Guid TaskId, string IntentKind, string? IntentJson)>> TakeSnapshotBlockedIntentsAsync(
        System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var captured = new List<(Guid TaskId, string IntentKind, string? IntentJson)>();
        await using (var command = CreateCommand("""
            SELECT item_key,intent_kind,COALESCE(next_intent_json,intent_json) FROM command_queue
            WHERE owner_key=$owner AND state='blocked' AND intent_kind IN('complete','archive')
                AND last_error_code IN('sync.fresh_snapshot_required','sync.base_revision_missing','attachment_metadata_required');
            """, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Guid.TryParse(reader.GetString(0), out var taskId))
                {
                    captured.Add((taskId, reader.GetString(1), reader.GetString(2)));
                }
            }
        }

        if (captured.Count > 0)
        {
            await ExecuteAsync("""
                DELETE FROM command_queue
                WHERE owner_key=$owner AND state='blocked' AND intent_kind IN('complete','archive')
                    AND last_error_code IN('sync.fresh_snapshot_required','sync.base_revision_missing','attachment_metadata_required');
                """, transaction, cancellationToken).ConfigureAwait(false);
        }

        return captured;
    }

    /// <summary>
    /// Rebuilds a queued write from its stored intent instead of deducing it from the kind.
    /// A <c>complete</c> kind only records the dimension, so the payload decides whether the
    /// toggle went to completed or back to open; the kind's old reading applies only when the
    /// payload is missing or unreadable. <c>archive</c> keeps its archive direction.
    /// </summary>
    private static bool TryReplayIntent(string intentKind, string? intentJson, out TaskAction action, out bool? desiredCompletion)
    {
        desiredCompletion = null;
        if (string.Equals(intentKind, "archive", StringComparison.OrdinalIgnoreCase))
        {
            action = TaskAction.Archive;
            return true;
        }

        if (string.Equals(intentKind, "complete", StringComparison.OrdinalIgnoreCase))
        {
            if (TaskPayload.TryRead(intentJson, out var fields, out _) && !fields.IsCompleted)
            {
                action = TaskAction.ToggleComplete;
                desiredCompletion = false;
            }
            else
            {
                // Missing payload, or a payload that was completed: Complete keeps the
                // old already-applied dedupe for the forward direction.
                action = TaskAction.Complete;
            }

            return true;
        }

        return Enum.TryParse(intentKind, ignoreCase: true, out action);
    }

    public async Task ReplaceSnapshotAsync(SnapshotV2Dto snapshot, DateTimeOffset restoredAt, CancellationToken cancellationToken,
        bool preserveIntents = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Items is null || snapshot.Protocol != 2
            || snapshot.Format != "mosaic-sync-snapshot-v2" || !snapshot.SelfContained
            || !IsEpoch(snapshot.Epoch) || !IsCursor(snapshot.Cursor)
            || snapshot.StartCursor != snapshot.Cursor || !IsCursor(snapshot.Floor)
            || CursorValue(snapshot.Floor!) > CursorValue(snapshot.Cursor!)
            || string.IsNullOrWhiteSpace(snapshot.SnapshotId)
            || !string.Equals(snapshot.ContentSha256, CanonicalJsonV2.SnapshotDigest(snapshot), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("sync.snapshot_invalid");
        }

        var ordered = snapshot.Items.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
        foreach (var item in ordered)
        {
            ValidateChange(AuthoritativeChange.From(item));
            if (item.Revision != item.ServerRevision)
            {
                throw new InvalidOperationException("sync.snapshot_revision_alias");
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("DELETE FROM tasks WHERE owner_key=$owner;", transaction, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("DELETE FROM task_tombstones WHERE owner_key=$owner;", transaction, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("DELETE FROM attachments WHERE owner_key=$owner;", transaction, cancellationToken).ConfigureAwait(false);
            var revivedIntents = preserveIntents
                ? await TakeSnapshotBlockedIntentsAsync(transaction, cancellationToken).ConfigureAwait(false)
                : new List<(Guid TaskId, string IntentKind, string? IntentJson)>();
            var intents = new List<(Guid TaskId, string IntentKind, string? IntentJson)>();
            var preserveRequests = preserveIntents && string.Equals(Epoch, snapshot.Epoch, StringComparison.Ordinal);
            if (preserveIntents && !preserveRequests)
            {
                await using var command = CreateCommand("""
                    SELECT item_key,intent_kind,COALESCE(next_intent_json,intent_json)
                    FROM command_queue WHERE owner_key=$owner AND state IN('pending','ready','in_flight','unknown');
                    """, transaction);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (Guid.TryParse(reader.GetString(0), out var taskId))
                    {
                        intents.Add((taskId, reader.GetString(1), reader.GetString(2)));
                    }
                }
            }
            if (!preserveRequests)
            {
                // A snapshot can replace or converge rows this device owns, but a server
                // rejection block (e.g. sync.task_locked) cannot be rebuilt from authoritative
                // data: dropping it here would lose both the visible failure and its count
                // silently. Keep those blocked rows in command_queue until the user discards
                // them; snapshot-dependent blocks were already captured and removed above.
                await ExecuteAsync("""
                    DELETE FROM command_queue WHERE owner_key=$owner AND state<>'blocked';
                    """, transaction, cancellationToken).ConfigureAwait(false);
            }
            foreach (var item in ordered)
            {
                var proof = WireJson.Serialize(new { snapshotId = snapshot.SnapshotId, itemServerRevision = item.ServerRevision });
                await ApplyChangeCoreAsync(AuthoritativeChange.From(item), transaction, cancellationToken,
                    item.ServerRevision <= 0 ? null : proof).ConfigureAwait(false);
            }

            // Reapply intents inside the snapshot transaction, including taps made during its download.
            foreach (var (taskId, intentKind, intentJson) in intents)
            {
                if (TryReplayIntent(intentKind, intentJson, out var action, out var desiredCompletion))
                {
                    await EnqueueIntentCoreAsync(taskId, action, restoredAt, transaction, cancellationToken, desiredCompletion).ConfigureAwait(false);
                }
            }

            // A successful snapshot removes the condition that parked these rows: the fresh
            // task revision and source proof are now known, so the successor write is retried
            // automatically instead of staying blocked until the user discards it.
            foreach (var (taskId, intentKind, intentJson) in revivedIntents)
            {
                if (TryReplayIntent(intentKind, intentJson, out var action, out var desiredCompletion))
                {
                    await EnqueueIntentCoreAsync(taskId, action, restoredAt, transaction, cancellationToken, desiredCompletion).ConfigureAwait(false);
                }
            }

            await ExecuteAsync("""
                UPDATE projection_meta SET baseline_snapshot_id=$snapshot,baseline_server_revision=$revision,
                    baseline_created_at=$createdAt,epoch=$epoch,cursor=$cursor,restored_at_utc=$restoredAt,
                    last_successful_sync_at_utc=$restoredAt,migration_state='ready',blocked_error=NULL
                WHERE owner_key=$owner;
                """, transaction, cancellationToken,
                ("$snapshot", snapshot.SnapshotId), ("$revision", snapshot.Sequence),
                ("$createdAt", snapshot.CreatedAt is { } created ? WireTime(created) : WireTime(restoredAt)),
                ("$epoch", snapshot.Epoch), ("$cursor", snapshot.Cursor), ("$restoredAt", WireTime(restoredAt))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await LoadMetaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw StorageFailure("replace_snapshot", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Compatibility fixture entry; production bootstrap uses ReplaceSnapshotAsync.</summary>
    public async Task ReplaceAsync(IReadOnlyList<SyncedTask> tasks, ProjectionBaseline baseline, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(baseline);
        var items = tasks.Select(task => new SnapshotItemDto
        {
            Kind = SyncKinds.Task,
            Key = Key(task.Id),
            ServerRevision = Math.Max(task.ServerRevision, baseline.ServerRevision),
            Revision = Math.Max(task.ServerRevision, baseline.ServerRevision),
            Deleted = false,
            Payload = Parse(string.IsNullOrWhiteSpace(task.AuthoritativePayloadJson) ? task.PayloadJson : task.AuthoritativePayloadJson),
            Attachments = [],
        }).ToList();
        var snapshot = new SnapshotV2Dto
        {
            Protocol = 2,
            Format = "mosaic-sync-snapshot-v2",
            SnapshotId = baseline.SnapshotId,
            Sequence = baseline.ServerRevision,
            Epoch = baseline.Epoch ?? "0123456789abcdef0123456789abcdef",
            Floor = "0",
            Cursor = baseline.Cursor ?? "0",
            StartCursor = baseline.Cursor ?? "0",
            SelfContained = true,
            CreatedAt = baseline.SnapshotCreatedAt,
            Items = items,
        };
        snapshot = snapshot with { ContentSha256 = CanonicalJsonV2.SnapshotDigest(snapshot) };
        await ReplaceSnapshotAsync(snapshot, baseline.RestoredAtUtc, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncedTask?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return MigrationState == "ready" || MigrationState == "restoring"
                ? await FindCoreAsync(id, null, cancellationToken).ConfigureAwait(false) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncedTask>> ListForWidgetAsync(WidgetTaskGroup group, int limit, CancellationToken cancellationToken)
    {
        if (limit <= 0)
        {
            return [];
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (MigrationState is not ("ready" or "restoring"))
            {
                return [];
            }

            var where = group switch
            {
                WidgetTaskGroup.Pending => "archived_at_utc IS NULL AND is_completed=0",
                WidgetTaskGroup.Completed => "archived_at_utc IS NULL AND is_completed=1",
                WidgetTaskGroup.Archived => "archived_at_utc IS NOT NULL",
                _ => "archived_at_utc IS NULL",
            };
            var order = group == WidgetTaskGroup.Archived ? "archived_at_utc DESC,updated_at_utc DESC,id ASC" : "updated_at_utc DESC,id ASC";
            await using var command = CreateCommand($"""
                SELECT id,title,payload_json,authoritative_payload_json,revision,server_revision,is_completed,
                    archived_at_utc,created_at_utc,updated_at_utc,base_proof_json FROM tasks
                WHERE owner_key=$owner AND {where} ORDER BY {order} LIMIT $limit;
                """, null);
            command.Parameters.AddWithValue("$limit", limit);
            return await ReadTasksAsync(command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CardTaskRow>> ListWidgetRowsAsync(CancellationToken cancellationToken) =>
        await ListWidgetRowsAsync(archived: false, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<CardTaskRow>> ListWidgetRowsAsync(bool archived, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (MigrationState is not ("ready" or "restoring"))
            {
                return [];
            }

            await using var command = CreateCommand(archived ? """
                SELECT id,title,is_completed,payload_json FROM tasks
                WHERE owner_key=$owner AND archived_at_utc IS NOT NULL
                ORDER BY archived_at_utc DESC,updated_at_utc DESC,id ASC;
                """ : """
                SELECT id,title,is_completed,payload_json FROM tasks
                WHERE owner_key=$owner AND archived_at_utc IS NULL
                ORDER BY updated_at_utc DESC,id ASC;
                """, null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<CardTaskRow>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new CardTaskRow(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2) != 0,
                    TaskPayload.ReadNotes(reader.GetString(3)) is not null));
            }

            return rows;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncedTask>> ListForWidgetAsync(int limit, CancellationToken cancellationToken)
    {
        // Keep the compatibility read bounded but independent from every group's cap.
        return await ListForWidgetAsync(WidgetTaskGroup.All, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SyncedTask>> ListVisibleAsync(int limit, CancellationToken cancellationToken) =>
        await ListForWidgetAsync(WidgetTaskGroup.All, limit, cancellationToken).ConfigureAwait(false);

    public async Task<ProjectionCounts> CountAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (MigrationState is not ("ready" or "restoring"))
            {
                return new ProjectionCounts(0, 0, 0);
            }

            await using var command = CreateCommand("""
                SELECT COALESCE(SUM(CASE WHEN archived_at_utc IS NULL THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN archived_at_utc IS NULL AND is_completed=0 THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN archived_at_utc IS NOT NULL THEN 1 ELSE 0 END),0)
                FROM tasks WHERE owner_key=$owner;
                """, null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new ProjectionCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2))
                : new ProjectionCounts(0, 0, 0);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProjectionDisplay> ReadDisplayAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tasks = await ListCoreAsync(null, null, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand("""
                SELECT COALESCE(SUM(CASE WHEN archived_at_utc IS NULL THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN archived_at_utc IS NULL AND is_completed=0 THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN archived_at_utc IS NOT NULL THEN 1 ELSE 0 END),0)
                FROM tasks WHERE owner_key=$owner;
                """, null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var counts = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new ProjectionCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2))
                : new ProjectionCounts(0, 0, 0);
            var last = await ReadStringMetaAsync("last_successful_sync_at_utc", null, cancellationToken).ConfigureAwait(false);
            var blocked = await ReadStringMetaAsync("blocked_error", null, cancellationToken).ConfigureAwait(false);
            return new ProjectionDisplay(tasks, counts, RenderVersion, _ownerKey, Epoch, Cursor,
                last is null ? null : ParseWireTime(last), blocked);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AttachmentMetadata>> GetAttachmentsAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetAttachmentsCoreAsync(taskId, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads one live attachment row by its server id. Owner isolation and the
    /// tombstone filter are part of the query, so a deleted or foreign
    /// attachment is simply absent.
    /// </summary>
    public async Task<AttachmentMetadata?> GetAttachmentAsync(string attachmentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = CreateCommand("""
                SELECT id,task_id,file_name,size_bytes,sha256,added_at_utc,server_revision FROM attachments
                WHERE owner_key=$owner AND id=$id AND deleted=0;
                """, null);
            command.Parameters.AddWithValue("$id", attachmentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new AttachmentMetadata(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6))
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    public Task RestoreAsync(IReadOnlyList<SyncedTask> tasks, ProjectionBaseline baseline, CancellationToken cancellationToken)
    {
        var snapshot = new SnapshotV2Dto
        {
            Protocol = 2, Format = "mosaic-sync-snapshot-v2", SnapshotId = baseline.SnapshotId,
            Sequence = baseline.ServerRevision, Epoch = baseline.Epoch ?? "0123456789abcdef0123456789abcdef",
            Floor = "0", Cursor = baseline.Cursor ?? "0", StartCursor = baseline.Cursor ?? "0", SelfContained = true,
            CreatedAt = baseline.SnapshotCreatedAt,
            Items = tasks.Select(task => new SnapshotItemDto
            {
                Kind = SyncKinds.Task, Key = Key(task.Id), ServerRevision = task.ServerRevision, Revision = task.ServerRevision,
                Payload = Parse(string.IsNullOrWhiteSpace(task.AuthoritativePayloadJson) ? task.PayloadJson : task.AuthoritativePayloadJson), Attachments = [],
            }).ToList(),
        };
        snapshot = snapshot with { ContentSha256 = CanonicalJsonV2.SnapshotDigest(snapshot) };
        return ReplaceSnapshotAsync(snapshot, baseline.RestoredAtUtc, cancellationToken);
    }

    public Task ApplyChangesAsync(IReadOnlyList<SyncChangeDto> changes, string? cursor, CancellationToken cancellationToken) =>
        ApplyAuthoritativeAsync(Epoch ?? "0123456789abcdef0123456789abcdef", changes.Select(AuthoritativeChange.From).ToArray(), cursor, true, DateTimeOffset.UtcNow, cancellationToken);

    private async Task LoadMetaAsync(CancellationToken cancellationToken)
    {
        await using var command = CreateCommand("""
            SELECT owner_key,baseline_snapshot_id,baseline_server_revision,baseline_created_at,epoch,cursor,
                restored_at_utc,render_version,migration_state FROM projection_meta WHERE singleton=1;
            """, null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || !string.Equals(reader.GetString(0), _ownerKey, StringComparison.Ordinal))
        {
            throw new ProjectionStorageException("projection.owner", new InvalidOperationException("owner mismatch"));
        }

        Baseline = reader.IsDBNull(1) ? null : new ProjectionBaseline(reader.GetString(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? ParseWireTime(reader.GetString(6)) : ParseWireTime(reader.GetString(3)),
            reader.IsDBNull(5) ? null : reader.GetString(5), ParseWireTime(reader.GetString(6)),
            reader.IsDBNull(4) ? null : reader.GetString(4));
        Epoch = reader.IsDBNull(4) ? null : reader.GetString(4);
        Cursor = reader.IsDBNull(5) ? null : reader.GetString(5);
        RenderVersion = reader.GetInt64(7);
        MigrationState = reader.GetString(8);
    }

    private async Task ApplyChangeCoreAsync(
        AuthoritativeChange change,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken,
        string? snapshotProof = null)
    {
        ValidateChange(change);
        if (change.Kind == SyncKinds.Setting)
        {
            return;
        }

        if (!Guid.TryParseExact(change.Key, "D", out var id) && change.Kind == SyncKinds.Task)
        {
            throw new InvalidOperationException("sync.task_key_invalid");
        }

        if (change.Kind == SyncKinds.Attachment)
        {
            await ApplyAttachmentAsync(change, transaction, cancellationToken).ConfigureAwait(false);
            return;
        }

        var known = Math.Max(await KnownTaskRevisionAsync(id, transaction, cancellationToken).ConfigureAwait(false),
            await KnownTombstoneRevisionAsync(id, transaction, cancellationToken).ConfigureAwait(false));
        if (change.ServerRevision < known)
        {
            return;
        }

        if (change.Deleted)
        {
            await ExecuteAsync("DELETE FROM tasks WHERE owner_key=$owner AND id=$id;", transaction, cancellationToken, ("$id", Key(id))).ConfigureAwait(false);
            await ExecuteAsync("""
                INSERT INTO task_tombstones(owner_key,id,server_revision,deleted_at_utc) VALUES($owner,$id,$revision,$now)
                ON CONFLICT(owner_key,id) DO UPDATE SET server_revision=excluded.server_revision,deleted_at_utc=excluded.deleted_at_utc
                WHERE excluded.server_revision>=task_tombstones.server_revision;
                """, transaction, cancellationToken, ("$id", Key(id)), ("$revision", change.ServerRevision), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            var queue = await GetQueueCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false);
            if (queue is not null && queue.State is "pending" or "ready")
            {
                await SetQueueBlockedAsync(id, "task_deleted", queue.NextIntentJson ?? queue.IntentJson, DateTimeOffset.UtcNow, transaction, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        var payloadJson = change.Payload?.GetRawText();
        if (!TaskPayload.TryRead(payloadJson, out var fields, out var error) || fields.Id != id)
        {
            throw new InvalidOperationException($"sync.payload_invalid:{error ?? "id"}");
        }

        var queueForDisplay = await GetQueueCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false);
        var display = queueForDisplay is not null && queueForDisplay.State != "conflict"
            ? queueForDisplay.NextIntentJson ?? queueForDisplay.IntentJson
            : payloadJson!;
        if (!TaskPayload.TryRead(display, out var displayFields, out _))
        {
            display = payloadJson!;
            displayFields = fields;
        }

        await ExecuteAsync("""
            INSERT INTO tasks(owner_key,id,title,payload_json,authoritative_payload_json,revision,server_revision,
                is_completed,archived_at_utc,created_at_utc,updated_at_utc,base_proof_json)
            VALUES($owner,$id,$title,$payload,$authoritative,$revision,$serverRevision,$completed,$archived,$created,$updated,$proof)
            ON CONFLICT(owner_key,id) DO UPDATE SET title=excluded.title,payload_json=excluded.payload_json,
                authoritative_payload_json=excluded.authoritative_payload_json,revision=excluded.revision,
                server_revision=excluded.server_revision,is_completed=excluded.is_completed,
                archived_at_utc=excluded.archived_at_utc,created_at_utc=excluded.created_at_utc,
                updated_at_utc=excluded.updated_at_utc,base_proof_json=excluded.base_proof_json;
            """, transaction, cancellationToken,
            ("$id", Key(id)), ("$title", displayFields.Title), ("$payload", display),
            ("$authoritative", payloadJson), ("$revision", fields.Revision),
            ("$serverRevision", change.ServerRevision), ("$completed", displayFields.IsCompleted ? 1 : 0),
            ("$archived", displayFields.ArchivedAtUtc is { } archived ? WireTime(archived) : null),
            ("$created", WireTime(fields.CreatedAtUtc)), ("$updated", WireTime(displayFields.UpdatedAtUtc)),
            ("$proof", snapshotProof)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM task_tombstones WHERE owner_key=$owner AND id=$id AND server_revision<$revision;",
            transaction, cancellationToken, ("$id", Key(id)), ("$revision", change.ServerRevision)).ConfigureAwait(false);
        await MergePayloadAttachmentMetadataAsync(id, payloadJson!, change.Attachments, change.ServerRevision, transaction, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAttachmentAsync(AuthoritativeChange change, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(change.Key, out _))
        {
            throw new InvalidOperationException("sync.attachment_key_invalid");
        }

        var existingRevision = await ScalarLongAsync("SELECT server_revision FROM attachments WHERE owner_key=$owner AND id=$id;", transaction, cancellationToken, ("$id", change.Key)).ConfigureAwait(false);
        if (change.ServerRevision < existingRevision)
        {
            return;
        }

        if (change.Deleted)
        {
            await ExecuteAsync("UPDATE attachments SET deleted=1,server_revision=$revision,payload_json='' WHERE owner_key=$owner AND id=$id;",
                transaction, cancellationToken, ("$id", change.Key), ("$revision", change.ServerRevision)).ConfigureAwait(false);
            return;
        }

        var json = change.Payload?.GetRawText() ?? throw new InvalidOperationException("sync.attachment_payload_missing");
        var metadata = ReadAttachment(change.Key, json, change.ServerRevision);
        await UpsertAttachmentAsync(metadata, false, transaction, cancellationToken).ConfigureAwait(false);
    }

    private async Task MergePayloadAttachmentMetadataAsync(
        Guid taskId,
        string payloadJson,
        IReadOnlyList<AttachmentChangeDto>? explicitMetadata,
        long taskRevision,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var references = ReadPayloadAttachments(taskId, payloadJson);
        if (explicitMetadata is not null)
        {
            foreach (var item in explicitMetadata)
            {
                if (item.Id is null || item.Payload is null || item.Deleted)
                {
                    continue;
                }

                await UpsertAttachmentAsync(ReadAttachment(item.Id, item.Payload.Value.GetRawText(), item.ServerRevision ?? 0), false, transaction, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var reference in references)
        {
            var existing = await GetAttachmentCoreAsync(reference.Id, transaction, cancellationToken).ConfigureAwait(false);
            var revision = reference.ServerRevision > 0
                ? reference.ServerRevision
                : existing?.ServerRevision ?? 0;
            if (existing is null || revision > existing.ServerRevision)
            {
                await UpsertAttachmentAsync(reference with { ServerRevision = revision }, false, transaction, cancellationToken).ConfigureAwait(false);
            }
        }
        // No deletion is inferred from an empty task or top-level attachment array.
    }

    private async Task<SyncedTask?> FindCoreAsync(Guid id, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand("""
            SELECT id,title,payload_json,authoritative_payload_json,revision,server_revision,is_completed,
                archived_at_utc,created_at_utc,updated_at_utc,base_proof_json FROM tasks WHERE owner_key=$owner AND id=$id;
            """, transaction);
        command.Parameters.AddWithValue("$id", Key(id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapTask(reader) : null;
    }

    private async Task<IReadOnlyList<SyncedTask>> ListCoreAsync(WidgetTaskGroup? group, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand("""
            SELECT id,title,payload_json,authoritative_payload_json,revision,server_revision,is_completed,
                archived_at_utc,created_at_utc,updated_at_utc,base_proof_json FROM tasks
            WHERE owner_key=$owner ORDER BY updated_at_utc DESC,id ASC;
            """, transaction);
        return await ReadTasksAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SyncedTask>> ReadTasksAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var result = new List<SyncedTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(MapTask(reader));
        }

        return result;
    }

    private async Task<CommandQueueView?> GetQueueCoreAsync(Guid id, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(QueueSelect + " WHERE owner_key=$owner AND item_key=$key;", transaction);
        command.Parameters.AddWithValue("$key", Key(id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapQueue(reader) : null;
    }

    private async Task<CommandQueueView?> GetQueueByOperationCoreAsync(string operationId, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(QueueSelect + " WHERE owner_key=$owner AND operation_id=$operation;", transaction);
        command.Parameters.AddWithValue("$operation", operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapQueue(reader) : null;
    }

    private const string QueueSelect = """
        SELECT item_key,intent_generation,intent_kind,intent_json,operation_id,request_json,request_sha256,
            base_server_revision,client_revision,state,attempt_count,next_attempt_at_utc,last_error_code,base_proof_json,
            next_intent_json,next_base_proof_json,next_base_server_revision,next_client_revision FROM command_queue
        """;

    private async Task<bool> HasCompleteAttachmentMetadataAsync(SyncedTask task, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var references = ReadPayloadAttachments(task.Id, task.PayloadJson);
        var declared = ReadAttachmentCount(task.PayloadJson);
        if (declared != references.Count)
        {
            return false;
        }

        foreach (var reference in references)
        {
            if (reference.ServerRevision <= 0)
            {
                return false;
            }

            var stored = await GetAttachmentCoreAsync(reference.Id, transaction, cancellationToken).ConfigureAwait(false);
            var payloadJson = WireJson.Serialize(new { taskId = reference.TaskId, fileName = reference.FileName, sizeBytes = reference.SizeBytes, sha256 = reference.Sha256, addedAtUtc = reference.AddedAtUtc });
            if (stored is null || stored.ServerRevision <= 0 || stored.PayloadJson != payloadJson)
            {
                return false;
            }
        }

        return true;
    }

    private async Task UpdateDisplayPayloadAsync(Guid id, string payload, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (!TaskPayload.TryRead(payload, out var fields, out _))
        {
            throw new InvalidOperationException("sync.intent_invalid");
        }

        await ExecuteAsync("""
            UPDATE tasks SET title=$title,payload_json=$payload,is_completed=$completed,archived_at_utc=$archived,updated_at_utc=$updated
            WHERE owner_key=$owner AND id=$id;
            """, transaction, cancellationToken,
            ("$id", Key(id)), ("$title", fields.Title), ("$payload", payload),
            ("$completed", fields.IsCompleted ? 1 : 0),
            ("$archived", fields.ArchivedAtUtc is { } archived ? WireTime(archived) : null),
            ("$updated", WireTime(fields.UpdatedAtUtc))).ConfigureAwait(false);
    }

    private async Task SetQueueBlockedAsync(Guid id, string error, string intent, DateTimeOffset now, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var existing = await GetQueueCoreAsync(id, transaction, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            await ExecuteAsync("""
                INSERT INTO command_queue(owner_key,item_key,intent_generation,intent_kind,intent_json,base_server_revision,
                    client_revision,state,last_error_code,created_at_utc,updated_at_utc)
                VALUES($owner,$key,1,'blocked',$intent,0,0,'blocked',$error,$now,$now);
                """, transaction, cancellationToken,
                ("$key", Key(id)), ("$intent", intent), ("$error", error), ("$now", WireTime(now))).ConfigureAwait(false);
        }
        else
        {
            await ExecuteAsync("""
                UPDATE command_queue SET state='blocked',last_error_code=$error,updated_at_utc=$now
                WHERE owner_key=$owner AND item_key=$key;
                """, transaction, cancellationToken, ("$key", Key(id)), ("$error", error), ("$now", WireTime(now))).ConfigureAwait(false);
        }

        await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkStateAsync(string operationId, string state, string error, DateTimeOffset? retryAt, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync("""
                UPDATE command_queue SET state=$state,last_error_code=$error,next_attempt_at_utc=$retry,updated_at_utc=$now
                WHERE owner_key=$owner AND operation_id=$operation;
                """, transaction, cancellationToken,
                ("$operation", operationId), ("$state", state), ("$error", error),
                ("$retry", retryAt is { } retry ? WireTime(retry) : null), ("$now", WireTime(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await BumpRenderAsync(transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<AttachmentMetadata>> GetAttachmentsCoreAsync(Guid taskId, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand("""
            SELECT id,task_id,file_name,size_bytes,sha256,added_at_utc,server_revision FROM attachments
            WHERE owner_key=$owner AND task_id=$task AND deleted=0 ORDER BY id;
            """, transaction);
        command.Parameters.AddWithValue("$task", Key(taskId));
        var result = new List<AttachmentMetadata>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AttachmentMetadata(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6)));
        }

        return result;
    }

    private async Task<AttachmentRecord?> GetAttachmentCoreAsync(string id, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand("SELECT server_revision,payload_json,deleted FROM attachments WHERE owner_key=$owner AND id=$id;", transaction);
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AttachmentRecord(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0)
            : null;
    }

    private async Task UpsertAttachmentAsync(AttachmentMetadata metadata, bool deleted, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        var payload = WireJson.Serialize(new
        {
            taskId = metadata.TaskId,
            fileName = metadata.FileName,
            sizeBytes = metadata.SizeBytes,
            sha256 = metadata.Sha256,
            addedAtUtc = metadata.AddedAtUtc,
        });
        await ExecuteAsync("""
            INSERT INTO attachments(owner_key,id,task_id,file_name,size_bytes,sha256,added_at_utc,server_revision,payload_json,deleted)
            VALUES($owner,$id,$task,$name,$size,$hash,$added,$revision,$payload,$deleted)
            ON CONFLICT(owner_key,id) DO UPDATE SET task_id=excluded.task_id,file_name=excluded.file_name,
                size_bytes=excluded.size_bytes,sha256=excluded.sha256,added_at_utc=excluded.added_at_utc,
                server_revision=excluded.server_revision,payload_json=excluded.payload_json,deleted=excluded.deleted;
            """, transaction, cancellationToken,
            ("$id", metadata.Id), ("$task", metadata.TaskId), ("$name", metadata.FileName),
            ("$size", metadata.SizeBytes), ("$hash", metadata.Sha256), ("$added", metadata.AddedAtUtc),
            ("$revision", metadata.ServerRevision), ("$payload", payload), ("$deleted", deleted ? 1 : 0)).ConfigureAwait(false);
    }

    private async Task<long> KnownTaskRevisionAsync(Guid id, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken) =>
        await ScalarLongAsync("SELECT server_revision FROM tasks WHERE owner_key=$owner AND id=$id;", transaction, cancellationToken, ("$id", Key(id))).ConfigureAwait(false);

    private async Task<long> KnownTombstoneRevisionAsync(Guid id, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken) =>
        await ScalarLongAsync("SELECT server_revision FROM task_tombstones WHERE owner_key=$owner AND id=$id;", transaction, cancellationToken, ("$id", Key(id))).ConfigureAwait(false);

    private async Task<long> ScalarLongAsync(string sql, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = CreateCommand(sql, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private async Task BumpRenderAsync(System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteAsync("UPDATE projection_meta SET render_version=render_version+1 WHERE owner_key=$owner;", transaction, cancellationToken).ConfigureAwait(false);
        RenderVersion++;
    }

    private async Task<string?> ReadStringMetaAsync(string column, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (column is not ("epoch" or "last_successful_sync_at_utc" or "blocked_error"))
        {
            throw new ArgumentOutOfRangeException(nameof(column));
        }

        await using var command = CreateCommand($"SELECT {column} FROM projection_meta WHERE owner_key=$owner;", transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? null : (string)result;
    }

    private static void ValidateChange(AuthoritativeChange change)
    {
        if (change.ServerRevision <= 0 || change.ServerRevision > 9007199254740991
            || string.IsNullOrWhiteSpace(change.Kind) || string.IsNullOrWhiteSpace(change.Key)
            || change.Kind is not (SyncKinds.Task or SyncKinds.Attachment or SyncKinds.Setting)
            || change.Deleted && change.Payload is not null)
        {
            throw new InvalidOperationException("sync.change_invalid");
        }
    }

    private static void ValidateCursor(string? local, string? next)
    {
        if (!IsCursor(next) || local is not null && (!IsCursor(local) || CursorValue(next!) < CursorValue(local)))
        {
            throw new InvalidOperationException("sync.cursor_regression");
        }
    }

    private static bool IsEpoch(string? epoch) => epoch is { Length: 32 } && epoch.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IsCursor(string? cursor) => cursor is not null && cursor.All(char.IsAsciiDigit) && System.Numerics.BigInteger.TryParse(cursor, out _);
    private static System.Numerics.BigInteger CursorValue(string cursor) => System.Numerics.BigInteger.Parse(cursor, CultureInfo.InvariantCulture);

    private static IReadOnlyList<AttachmentMetadata> ReadPayloadAttachments(Guid taskId, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        if (!document.RootElement.TryGetProperty("attachments", out var attachments) || attachments.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AttachmentMetadata>();
        if (attachments.GetArrayLength() == 0 && ReadAttachmentCount(payloadJson) == 0)
        {
            return [];
        }

        foreach (var attachment in attachments.EnumerateArray())
        {
            var id = RequiredString(attachment, "id");
            var owner = RequiredString(attachment, "taskId");
            if (!Guid.TryParse(id, out _) || !string.Equals(owner, Key(taskId), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("sync.attachment_owner_invalid");
            }

            var size = attachment.GetProperty("sizeBytes").GetInt64();
            var hash = RequiredString(attachment, "sha256");
            if (size < 0 || hash.Length != 64 || !hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                throw new InvalidOperationException("sync.attachment_invalid");
            }

            var revision = attachment.TryGetProperty("serverRevision", out var serverRevision) && serverRevision.TryGetInt64(out var parsed) ? parsed : 0;
            result.Add(new AttachmentMetadata(id, owner, RequiredString(attachment, "fileName"), size, hash, RequiredString(attachment, "addedAtUtc"), revision));
        }

        if (result.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != result.Count)
        {
            throw new InvalidOperationException("sync.attachment_duplicate");
        }

        return result;
    }

    private static int ReadAttachmentCount(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.TryGetProperty("attachmentCount", out var count) && count.TryGetInt32(out var parsed) ? parsed : 0;
    }

    private static AttachmentMetadata ReadAttachment(string id, string payloadJson, long revision)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        var taskId = RequiredString(root, "taskId");
        if (!Guid.TryParseExact(taskId, "D", out var task))
        {
            throw new InvalidOperationException("sync.attachment_task_invalid");
        }

        var size = root.GetProperty("sizeBytes").GetInt64();
        var hash = RequiredString(root, "sha256");
        if (size < 0 || hash.Length != 64 || !hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new InvalidOperationException("sync.attachment_invalid");
        }

        return new AttachmentMetadata(id, taskId, RequiredString(root, "fileName"), size, hash, RequiredString(root, "addedAtUtc"), revision);
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            ? text
            : throw new InvalidOperationException("sync.field_missing:" + name);

    private static ProjectionOpenStatus ClassifyOpenFailure(Exception exception)
    {
        if (exception is ProjectionStorageException storage && storage.Code == "projection.owner")
        {
            return ProjectionOpenStatus.OwnerMismatch;
        }

        if (exception is IOException or UnauthorizedAccessException)
        {
            return ProjectionOpenStatus.Io;
        }

        if (exception is SqliteException sqlite)
        {
            return sqlite.SqliteErrorCode switch
            {
                5 or 6 => ProjectionOpenStatus.Busy,
                10 or 13 => ProjectionOpenStatus.Io,
                _ => ProjectionOpenStatus.Corrupt,
            };
        }

        return ProjectionOpenStatus.Corrupt;
    }

    private static ProjectionStorageException StorageFailure(string operation, Exception exception) =>
        new("projection." + operation + "." + (exception is SqliteException sqlite
            ? sqlite.SqliteErrorCode switch { 5 or 6 => "busy", 10 or 13 => "io", _ => "sqlite" }
            : "io"), exception);

    private static async Task<SqliteConnection> OpenConnectionAsync(string path, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 2,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;PRAGMA synchronous=FULL;PRAGMA foreign_keys=ON;PRAGMA busy_timeout=2000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task CreateAsync(SqliteConnection connection, ProjectionIdentity identity, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = SchemaSql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "INSERT INTO projection_meta(singleton,owner_key,schema_version,restored_at_utc) VALUES(1,$owner,2,$now);";
            command.Parameters.AddWithValue("$owner", identity.OwnerKey);
            command.Parameters.AddWithValue("$now", WireTime(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TryMigrateLegacyAsync(SqliteConnection connection, ProjectionIdentity identity, string rootDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(rootDirectory, "projections-v3", identity.OwnerKey + ".db");
        if (!File.Exists(path))
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            ATTACH DATABASE $path AS legacy;
            INSERT INTO legacy_tasks(owner_key,id,payload_json,server_revision)
                SELECT $owner,id,payload_json,server_revision FROM legacy.tasks;
            DETACH DATABASE legacy;
            """;
        command.Parameters.AddWithValue("$owner", identity.OwnerKey);
        command.Parameters.AddWithValue("$path", path);
        try
        {
            // Owner is verified by reading the source before copying. SharedPreferences
            // snapshots are deliberately absent: they cannot become queue entries.
            await using var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await verify.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var ownerCommand = verify.CreateCommand();
            ownerCommand.CommandText = "SELECT owner_key FROM projection_meta WHERE singleton=1;";
            var owner = await ownerCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (!string.Equals(owner, identity.OwnerKey, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<System.Data.Common.DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        return _connection.BeginTransaction(deferred: false);
    }

    private SqliteCommand CreateCommand(string sql, System.Data.Common.DbTransaction? transaction)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = (SqliteTransaction?)transaction;
        command.Parameters.AddWithValue("$owner", _ownerKey);
        return command;
    }

    private async Task ExecuteAsync(string sql, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = CreateCommand(sql, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static SyncedTask MapTask(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        Title = reader.GetString(1),
        PayloadJson = reader.GetString(2),
        AuthoritativePayloadJson = reader.GetString(3),
        Revision = reader.GetInt64(4),
        ServerRevision = reader.GetInt64(5),
        IsCompleted = reader.GetInt64(6) != 0,
        ArchivedAtUtc = reader.IsDBNull(7) ? null : ParseWireTime(reader.GetString(7)),
        CreatedAtUtc = ParseWireTime(reader.GetString(8)),
        UpdatedAtUtc = ParseWireTime(reader.GetString(9)),
        BaseProofJson = reader.IsDBNull(10) ? null : reader.GetString(10),
    };

    private static CommandQueueView MapQueue(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetString(9),
        reader.GetInt32(10), reader.IsDBNull(11) ? null : ParseWireTime(reader.GetString(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetInt64(16), reader.IsDBNull(17) ? null : reader.GetInt64(17));

    private static string Key(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);
    private static string WireTime(DateTimeOffset value) => TaskPayload.Format(value);
    private static DateTimeOffset ParseWireTime(string value) => DateTimeOffset.ParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    private static JsonElement Parse(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
    private static JsonElement? ParseNullable(string? json) => json is null ? null : Parse(json);

    private static bool HasRecoveryMarker(string directory, string owner) => File.Exists(Path.Combine(directory, owner + ".recovered"));

    private static void QuarantineOnce(string directory, string owner)
    {
        if (HasRecoveryMarker(directory, owner))
        {
            return;
        }

        try
        {
            var quarantine = Path.Combine(directory, "quarantine");
            Directory.CreateDirectory(quarantine);
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            foreach (var suffix in new[] { ".db", ".db-wal", ".db-shm" })
            {
                var source = Path.Combine(directory, owner + suffix);
                if (File.Exists(source))
                {
                    File.Move(source, Path.Combine(quarantine, owner + "-" + stamp + suffix));
                }
            }

            File.WriteAllText(Path.Combine(directory, owner + ".recovered"), "original retained; explicit v2 snapshot restore required");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keep the original path refused. No silent empty database is presented as recovered.
        }
    }

    private sealed record AttachmentRecord(long ServerRevision, string PayloadJson, bool Deleted);
}
