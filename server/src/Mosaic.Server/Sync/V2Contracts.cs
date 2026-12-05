using System.Text.Json;

namespace Mosaic.Server.Sync;

/// <summary>Flat v2 command body for POST /v1/sync/changes (plan §3.4).</summary>
public sealed record V2SyncCommand(
    int? Protocol,
    string? DeviceId,
    string? Kind,
    string? Key,
    JsonElement Payload,
    bool Deleted,
    long? BaseServerRevision,
    long? ClientRevision,
    string? ClientOperationId,
    string? IdempotencyKey,
    V2BaseProof? BaseProof,
    IReadOnlyList<V2AttachmentChange>? Attachments);

public sealed record V2BaseProof(string? SnapshotId, long? ItemServerRevision, string? SourceOperation);
public sealed record V2AttachmentChange(string? Id, long? BaseServerRevision, bool? Deleted, JsonElement Payload);
public sealed record AttachmentRef(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, string AddedAtUtc, long ServerRevision, bool Deleted);
public sealed record CurrentItemDto(string Kind, string Key, long ServerRevision, bool Deleted, JsonElement? Payload, IReadOnlyList<AttachmentRef> Attachments, long? TaskVersion = null);
public sealed record SyncConflict(string Kind, string Key, long BaseServerRevision, CurrentItemDto? Current, string? Source = null, string? Provenance = null, string? ConflictId = null, JsonElement? LocalIntent = null, long? LocalClientRevision = null);
public sealed record PageChange(string Cursor, long ServerRevision, string Kind, string Key, bool Deleted, JsonElement? Payload, string DeviceId, string CreatedAt, string? OriginOperationId, string Epoch, long? TaskVersion = null);
public sealed record SyncStateSnapshot(string Epoch, string MigrationState, long Floor, long Cursor, IReadOnlyDictionary<string, CurrentState> Items, IReadOnlyList<AttachmentRef> Attachments);
public sealed record CurrentState(long ServerRevision, string? OriginOperationId);
/// <summary>Real per-user epoch and migration state exposed by GET /v1/sync/capabilities.</summary>
public sealed record SyncCapabilityState(string Epoch, string MigrationState);

public sealed record V2Receipt(
    string OperationId,
    string RequestSha256,
    string Outcome,
    long ServerRevision,
    string Cursor,
    string AckCursor,
    CurrentItemDto Change,
    IReadOnlyList<PageChange> Changes,
    bool Replayed = false,
    string? Epoch = null);
