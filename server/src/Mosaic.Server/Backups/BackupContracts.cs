using System.Text.Json;

namespace Mosaic.Server.Backups;

public sealed record BackupItemRequest(string? Kind, string? Key, long Revision, JsonElement Payload);

public sealed record BackupUploadRequest(
    string? DeviceId,
    string? BaseSnapshotId,
    string? ContentSha256,
    List<BackupItemRequest>? Items);

public sealed record BackupManifest(
    string SnapshotId,
    string CreatedAt,
    string? BaseSnapshotId,
    string ContentSha256,
    long SizeBytes,
    long ItemCount,
    long ServerRevision,
    long Cursor);

public sealed record BackupItem(string Kind, string Key, long Revision, JsonElement Payload);
public sealed record BackupSnapshot(BackupManifest Manifest, IReadOnlyList<BackupItem> Items);
internal sealed record LegacyArchiveRow(string DeviceId, string Body);
