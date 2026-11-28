using System.Text.Json;

namespace Mosaic.Server.Sync;

/// <summary>One v2 change, including an atomic task-and-attachment aggregate.</summary>
public sealed record V2SyncCommand(
    string? OperationId,
    string? SourceOperation,
    string? Kind,
    string? Key,
    JsonElement Payload,
    bool Deleted,
    long? BaseServerRevision,
    long? ClientRevision,
    string? SchemaVersion,
    V2BaseProof? BaseProof,
    IReadOnlyList<V2AttachmentChange>? Attachments);

public sealed record V2BaseProof(
    string? SourceKind,
    string? SourceOperation,
    string? SourceDeviceId,
    string? SourceSnapshotId,
    long? SourceServerRevision,
    long? SourceSnapshotSequence,
    string? SourceItemKey);

public sealed record V2AttachmentChange(
    string? Operation,
    string? Id,
    string? Sha256,
    long? SizeBytes,
    string? FileName,
    DateTimeOffset? AddedAtUtc);

public sealed record SyncStateSnapshot(
    string Epoch,
    string MigrationState,
    long Floor,
    long Cursor,
    IReadOnlyDictionary<string, CurrentState> Items,
    IReadOnlyList<AttachmentState> Attachments);

public sealed record CurrentState(long ServerRevision, string? OriginOperationId);
public sealed record AttachmentState(string Id, string? TaskId, string Sha256, long SizeBytes, bool Deleted, long Revision);

public sealed record V2Receipt(
    string Outcome,
    long? ServerRevision,
    CurrentItemDto? Authoritative,
    IReadOnlyList<SyncConflict>? Conflicts,
    long? Cursor,
    string? MigrationState);

public sealed record CurrentItemDto(string Kind, string Key, long ServerRevision, bool Deleted, JsonElement? Payload, IReadOnlyList<AttachmentState> Attachments);
public sealed record SyncConflict(string Kind, string Key, long BaseServerRevision, CurrentItemDto Authoritative, JsonElement? LocalPayload, long LocalClientRevision, string? Source, string? Provenance);
public sealed record PageChange(long Seq, long ServerRevision, string Kind, string Key, bool Deleted, JsonElement? Payload, string Epoch, long CreatedAt);
