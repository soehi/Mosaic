using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;
using Mosaic.Server.Storage;

namespace Mosaic.Server.Attachments;

public sealed record AttachmentItem(string Id, string TaskId, string FileName, long SizeBytes, string Sha256, long CreatedAt, long UpdatedAt);
public sealed record AttachmentManifest(IReadOnlyList<AttachmentItem> Items, long UsageBytes);
public sealed record AttachmentWriteResult(AttachmentItem Item, bool Duplicate);
public sealed record AttachmentFile(AttachmentItem Item, string Path);
internal sealed record CommittedRow(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, bool Deleted, long Revision);

/// <summary>Two-phase blob store. Final paths are immutable by (id, sha256), preserving old versions.</summary>
public sealed class AttachmentService(
    Database database, ServerOptions options, TimeProvider clock,
    ILogger<AttachmentService> logger, UserStorageQuota storageQuota) : IAttachmentStagingStore
{
    private const string MarkerVersion = "1";
    public long MaxBytes => options.AttachmentMaxBytes;
    public long QuotaBytes => options.AttachmentQuotaBytes;
    private string StagingRoot => Path.Combine(options.DataDirectory, "attachment-staging");

    public async Task<AttachmentManifest> ListAsync(string userId, CancellationToken ct)
    {
        var rows = await database.ReadAsync(async (connection, token) =>
            (IReadOnlyList<(string Id, string Task, string Name, long Size, string Hash, long Created, long Updated)>)
            await connection.QueryAsync(null, "SELECT id, task_id, file_name, size_bytes, sha256, created_at, updated_at FROM attachments WHERE user_id=$user AND deleted=0 ORDER BY created_at,id",
                reader => (reader.Str("id"), reader.Str("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Long("created_at"), reader.Long("updated_at")), token, ("$user", userId)).ConfigureAwait(false), ct).ConfigureAwait(false);
        return new(rows.Select(row => new AttachmentItem(row.Id, row.Task, row.Name, row.Size, row.Hash, row.Created, row.Updated)).ToArray(), rows.Sum(row => row.Size));
    }

    /// <summary>
    /// Quota published on GET /v1/attachments: the attachment category cap reduced
    /// by the bytes backup archives and snapshots already hold (never below zero).
    /// </summary>
    public async Task<long> EffectiveQuotaBytesAsync(string userId, CancellationToken ct)
    {
        var auxiliary = await database.ReadAsync(async (connection, token) =>
            await storageQuota.GetAuxiliaryUsageAsync(connection, null, userId, token).ConfigureAwait(false), ct).ConfigureAwait(false);
        return storageQuota.AttachmentAllowanceBytes(auxiliary);
    }

    public async Task<AttachmentWriteResult> SaveAsync(string userId, string id, string? taskId, string? fileName, Stream body, long? length, string? expectedHash, CancellationToken ct)
    {
        if (length is null or <= 0) throw new ApiException(411, "attachment.size_required", "附件必须包含已知且大于零的 Content-Length。");
        var staged = await PrepareAsync(userId, id, taskId ?? "", fileName ?? "", length.Value, expectedHash, body, ct).ConfigureAwait(false);
        var duplicate = await FindMetadataAsync(userId, staged.Id, ct).ConfigureAwait(false) is not null;
        try
        {
            var item = await CommitForSyncAsync(staged.StagingId, 0, 0, "", ct).ConfigureAwait(false);
            return new(item, duplicate);
        }
        catch { await AbortAsync(staged.StagingId, ct).ConfigureAwait(false); throw; }
    }

    public async Task<AttachmentStaged> PrepareAsync(string userId, string id, string taskId, string fileName, long sizeBytes, string? sha256, Stream content, CancellationToken ct = default)
    {
        id = NormalizeAttachmentId(id);
        if (sizeBytes <= 0 || sizeBytes > MaxBytes) throw new ApiException(413, "attachment.too_large", "附件大小必须大于零且不超过单文件限制。");
        if (!Guid.TryParse(taskId, out var task) || task == Guid.Empty || fileName is "." or ".." ||
            fileName.Length is 0 or > 260 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ApiException(400, "attachment.invalid", "附件任务或文件名无效。");
        if (sha256 is not null && !IsHash(sha256)) throw new ApiException(400, "attachment.invalid", "SHA-256 必须是 64 位十六进制。");
        var stagingId = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(StagingRoot, stagingId);
        Directory.CreateDirectory(directory);
        var bytesPath = Path.Combine(directory, "payload.bin");
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var output = new FileStream(bytesPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > MaxBytes || total > sizeBytes) throw new ApiException(413, "attachment.size_mismatch", "附件字节数与声明长度不一致。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                if (total != sizeBytes) throw new ApiException(400, "attachment.size_mismatch", "附件字节数与声明长度不一致。");
                await output.FlushAsync(ct).ConfigureAwait(false);
                var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (sha256 is not null && actual != sha256.ToLowerInvariant()) throw new ApiException(400, "attachment.hash_mismatch", "附件内容哈希不匹配。");
                sha256 = actual;
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "metadata.json"), System.Text.Json.JsonSerializer.Serialize(new StagingMetadata(userId, id, taskId, fileName, sizeBytes, sha256!, clock.GetUtcNow().ToUnixTimeSeconds())), ct).ConfigureAwait(false);
            File.WriteAllText(Path.Combine(directory, "complete"), MarkerVersion);
            return new(stagingId, id, sizeBytes, sha256);
        }
        catch { TryDeleteDirectory(directory); throw; }
    }

    public async Task<AttachmentStaged?> FindStagedAsync(string userId, string id, string sha256, CancellationToken ct = default)
    {
        if (!IsHash(sha256) || !Directory.Exists(StagingRoot)) return null;
        var normalizedId = Guid.TryParse(id, out var parsed) ? parsed.ToString("D") : id;
        var matches = new List<AttachmentStaged>();
        foreach (var directory in Directory.GetDirectories(StagingRoot))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try
            {
                // A committed staging directory may keep marker/metadata while its bytes have
                // already been moved to blobs. Such a phantom must not be returned as a token.
                if (!File.Exists(Path.Combine(directory, "payload.bin"))) continue;
                var metadata = System.Text.Json.JsonSerializer.Deserialize<StagingMetadata>(
                    await File.ReadAllTextAsync(Path.Combine(directory, "metadata.json"), ct).ConfigureAwait(false));
                if (metadata is null || metadata.UserId != userId || metadata.Id != normalizedId || metadata.Sha256 != sha256.ToLowerInvariant()) continue;
                if (await File.ReadAllTextAsync(Path.Combine(directory, "complete"), ct).ConfigureAwait(false) != MarkerVersion) continue;
                matches.Add(new(Path.GetFileName(directory), metadata.Id, metadata.SizeBytes, metadata.Sha256));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // An incomplete or unreadable staging entry is never a valid commit token.
            }
        }
        return matches.OrderByDescending(item => item.StagingId).FirstOrDefault();
    }

    public async Task<(string StagingId, long CommittedRevision)?> FindCommittedAsync(
        string attachmentId, string sha256, long sizeBytes, CancellationToken ct = default)
    {
        var owner = await database.ReadAsync<CommittedOwner?>(async (connection, token) =>
        {
            var row = await connection.SingleAsync(null, "SELECT user_id,sha256,size_bytes FROM attachments WHERE id=$id AND deleted=0",
                reader => new CommittedOwner(reader.Str("user_id"), reader.Str("sha256"), reader.Long("size_bytes")), token, ("$id", NormalizeAttachmentId(attachmentId))).ConfigureAwait(false);
            return row;
        }, ct).ConfigureAwait(false);
        if (owner?.UserId is null || owner.Sha256 != sha256.ToLowerInvariant() || owner.SizeBytes != sizeBytes) return null;
        var committed = await FindCommittedAsync(owner.UserId, attachmentId, sha256, sizeBytes, ct).ConfigureAwait(false);
        return committed ?? (null as (string StagingId, long CommittedRevision)?);
    }

    /// <summary>
    /// Transaction-bound lookup for the sync aggregate: never opens its own database
    /// session, so it is safe to call while the caller holds a write transaction.
    /// </summary>
    public async Task<(string StagingId, long CommittedRevision)?> FindCommittedInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string userId, string attachmentId, string sha256, long sizeBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        var staged = await FindStagedAsync(userId, attachmentId, sha256, ct).ConfigureAwait(false);
        if (staged is null || staged.SizeBytes != sizeBytes) return null;
        var row = await connection.SingleAsync(transaction, "SELECT id,task_id,file_name,size_bytes,sha256,deleted,server_revision FROM attachments WHERE user_id=$user AND id=$id",
            reader => new CommittedRow(reader.Str("id"), reader.NullableStr("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Flag("deleted"), reader.Long("server_revision")), ct,
            ("$user", userId), ("$id", staged.Id)).ConfigureAwait(false);
        if (row is null || row.Deleted || row.Sha256 != staged.Sha256 || row.SizeBytes != sizeBytes) return null;
        try { await VerifyAsync(staged.StagingId, ct).ConfigureAwait(false); }
        catch (ApiException) { return null; }
        return (staged.StagingId, row.Revision);
    }

    public async Task<(string StagingId, long CommittedRevision)?> FindCommittedAsync(
        string userId, string attachmentId, string sha256, long sizeBytes, CancellationToken ct = default)
    {
        var staged = await FindStagedAsync(userId, attachmentId, sha256, ct).ConfigureAwait(false);
        if (staged is null || staged.SizeBytes != sizeBytes) return null;
        var metadata = await FindMetadataAsync(userId, staged.Id, ct).ConfigureAwait(false);
        if (metadata is null || metadata.Value.Item.Sha256 != staged.Sha256 || metadata.Value.Item.SizeBytes != sizeBytes) return null;
        try { await VerifyAsync(staged.StagingId, ct).ConfigureAwait(false); }
        catch (ApiException) { return null; }
        return (staged.StagingId, metadata.Value.Revision);
    }

    public async Task<AttachmentStaged> VerifyAsync(string stagingId, CancellationToken ct = default)
    {
        var (directory, metadata) = await ReadStagedAsync(stagingId, ct).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(Path.Combine(directory, "payload.bin"), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0) { hash.AppendData(buffer, 0, read); total += read; }
        if (total != metadata.SizeBytes || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != metadata.Sha256)
            throw new ApiException(409, "attachment.staging_invalid", "暂存字节校验失败，请重新上传。");
        return new(stagingId, metadata.Id, metadata.SizeBytes, metadata.Sha256);
    }

    public async Task<AttachmentItem> CommitAsync(string stagingId, CancellationToken ct = default) =>
        await CommitForSyncAsync(stagingId, 0, 0, "", ct).ConfigureAwait(false);

    public async Task<AttachmentItem> CommitForSyncAsync(string stagingId, long expectedAttachmentRevision, long serverRevision, string taskId, CancellationToken ct = default)
    {
        var (directory, staged) = await ReadStagedAsync(stagingId, ct).ConfigureAwait(false);
        await VerifyAsync(stagingId, ct).ConfigureAwait(false);
        var metadata = await FindMetadataAsync(staged.UserId, staged.Id, ct).ConfigureAwait(false);
        if (metadata is null && expectedAttachmentRevision != 0)
            throw new ApiException(409, "attachment.revision_conflict", "附件版本已变化，请重新读取后再提交。");
        if (metadata is not null && metadata.Value.Revision != expectedAttachmentRevision)
            throw new ApiException(409, "attachment.revision_conflict", "附件版本已变化，请重新读取后再提交。");
        var effectiveTaskId = string.IsNullOrEmpty(taskId) ? staged.TaskId : taskId;
        if (metadata is not null && metadata.Value.Item.TaskId != effectiveTaskId)
            throw new ApiException(409, "attachment.task_mismatch", "附件任务绑定不一致。");
        if (metadata is not null && (metadata.Value.Item.Sha256 != staged.Sha256 || metadata.Value.Item.SizeBytes != staged.SizeBytes || metadata.Value.Item.FileName != staged.FileName))
            throw new ApiException(409, "attachment.metadata_conflict", "附件元数据与已提交版本不一致，请通过同步命令创建新版本。");
        var finalDirectory = Path.Combine(AttachmentPaths.UserDirectory(options, staged.UserId), "blobs");
        Directory.CreateDirectory(finalDirectory);
        var finalPath = Path.Combine(finalDirectory, staged.Id + "-" + staged.Sha256 + ".bin");
        try
        {
            File.Move(Path.Combine(directory, "payload.bin"), finalPath);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            if (new FileInfo(finalPath).Length != staged.SizeBytes) throw;
        }
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var created = metadata?.Item.CreatedAt ?? now;
        try
        {
            await database.WriteAsync<int>(async (connection, transaction, token) =>
            {
                var existing = await connection.SingleAsync(transaction, "SELECT id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision FROM attachments WHERE id=$id",
                    reader => new Existing(reader.Str("id"), reader.Str("user_id"), reader.Str("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Long("created_at"), reader.Long("updated_at"), reader.Long("server_revision")), token, ("$id", staged.Id)).ConfigureAwait(false);
                if (existing is not null && existing.UserId != staged.UserId)
                    throw new ApiException(409, "attachment.conflict", "附件标识已被占用。");
                if (existing is not null && existing.Revision != expectedAttachmentRevision)
                    throw new ApiException(409, "attachment.revision_conflict", "附件版本已变化，请重新读取后再提交。");
                var existingHash = await connection.SingleAsync(transaction, "SELECT sha256 FROM attachments WHERE id=$id AND deleted=0",
                    reader => reader.Str("sha256"), token, ("$id", staged.Id)).ConfigureAwait(false);
                if (existingHash is not null) return 1;
                var used = await connection.ScalarInt64Async(transaction, "SELECT COALESCE(SUM(size_bytes),0) FROM attachments WHERE user_id=$user AND deleted=0", token, ("$user", staged.UserId)).ConfigureAwait(false);
                if (used + staged.SizeBytes > QuotaBytes) throw new ApiException(413, "attachment.quota_exceeded", "账号附件配额不足。");
                var replaced = await connection.ScalarInt64Async(transaction, "SELECT COALESCE(SUM(size_bytes),0) FROM attachments WHERE user_id=$user AND id=$id AND deleted=0", token, ("$user", staged.UserId), ("$id", staged.Id)).ConfigureAwait(false);
                await storageQuota.EnsureCanAddAsync(connection, transaction, staged.UserId, staged.SizeBytes, replaced, token).ConfigureAwait(false);
                await connection.ExecuteAsync(transaction, """
                    INSERT INTO attachments(id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision,deleted)
                    VALUES($id,$user,$task,$name,$size,$hash,$created,$updated,$revision,0)
                    ON CONFLICT(id) DO UPDATE SET file_name=excluded.file_name,size_bytes=excluded.size_bytes,sha256=excluded.sha256,updated_at=excluded.updated_at,server_revision=excluded.server_revision,deleted=0
                    """, token, ("$id", staged.Id), ("$user", staged.UserId), ("$task", effectiveTaskId), ("$name", staged.FileName), ("$size", staged.SizeBytes), ("$hash", staged.Sha256), ("$created", created), ("$updated", now), ("$revision", serverRevision)).ConfigureAwait(false);
                return 0;
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            // The previous content-addressed blob is deliberately never deleted. If this was a new
            // blob, an unreferenced final file is preferable to a metadata row with missing bytes.
            throw;
        }
        TryDeleteDirectory(directory);
        return new(staged.Id, effectiveTaskId, staged.FileName, staged.SizeBytes, staged.Sha256, created, now);
    }

    public Task AbortAsync(string stagingId, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(stagingId, "N", out _)) return Task.CompletedTask;
        TryDeleteDirectory(Path.Combine(StagingRoot, stagingId));
        return Task.CompletedTask;
    }

    public Task<AttachmentItem> CommitForSyncAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string stagingId, long expectedAttachmentRevision, long serverRevision, string taskId, CancellationToken ct = default) =>
        CommitInTransactionAsync(connection, transaction, stagingId, expectedAttachmentRevision, serverRevision, taskId, ct);

    private async Task<AttachmentItem> CommitInTransactionAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string stagingId, long expectedAttachmentRevision, long serverRevision, string taskId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        var (directory, staged) = await ReadStagedAsync(stagingId, ct).ConfigureAwait(false);
        await VerifyAsync(stagingId, ct).ConfigureAwait(false);
        var existing = await connection.SingleAsync(transaction, "SELECT id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision FROM attachments WHERE id=$id",
            reader => new Existing(reader.Str("id"), reader.Str("user_id"), reader.Str("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Long("created_at"), reader.Long("updated_at"), reader.Long("server_revision")), ct, ("$id", staged.Id)).ConfigureAwait(false);
        if (existing is null && expectedAttachmentRevision != 0 || existing is not null && existing.Revision != expectedAttachmentRevision)
            throw new ApiException(409, "attachment.revision_conflict", "附件版本已变化，请重新读取后再提交。");
        if (existing is not null && (existing.Hash != staged.Sha256 || existing.Size != staged.SizeBytes || existing.Name != staged.FileName || existing.Task != taskId))
            throw new ApiException(409, "attachment.metadata_conflict", "附件元数据与已提交版本不一致，请通过同步命令创建新版本。");
        var replaced = await connection.ScalarInt64Async(transaction, "SELECT COALESCE(SUM(size_bytes),0) FROM attachments WHERE user_id=$user AND id=$id AND deleted=0", ct, ("$user", staged.UserId), ("$id", staged.Id)).ConfigureAwait(false);
        await storageQuota.EnsureCanAddAsync(connection, transaction, staged.UserId, staged.SizeBytes, replaced, ct).ConfigureAwait(false);
        var finalDirectory = Path.Combine(AttachmentPaths.UserDirectory(options, staged.UserId), "blobs");
        Directory.CreateDirectory(finalDirectory);
        var finalPath = Path.Combine(finalDirectory, staged.Id + "-" + staged.Sha256 + ".bin");
        try
        {
            File.Move(Path.Combine(directory, "payload.bin"), finalPath);
        }
        catch (IOException) when (File.Exists(finalPath) && new FileInfo(finalPath).Length == staged.SizeBytes)
        {
            // Same content-addressed blob already survived a prior aggregate attempt.
        }
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        await connection.ExecuteAsync(transaction, """
            INSERT INTO attachments(id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision,deleted)
            VALUES($id,$user,$task,$name,$size,$hash,$created,$updated,$revision,0)
            ON CONFLICT(id) DO UPDATE SET file_name=excluded.file_name,size_bytes=excluded.size_bytes,sha256=excluded.sha256,updated_at=excluded.updated_at,server_revision=excluded.server_revision,deleted=0
            """, ct, ("$id", staged.Id), ("$user", staged.UserId), ("$task", taskId), ("$name", staged.FileName), ("$size", staged.SizeBytes), ("$hash", staged.Sha256), ("$created", existing?.Created ?? now), ("$updated", now), ("$revision", serverRevision)).ConfigureAwait(false);
        return new(staged.Id, taskId, staged.FileName, staged.SizeBytes, staged.Sha256, existing?.Created ?? now, now);
    }

    public async Task<AttachmentItem> PublishForSyncAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction,
        string userId,
        string id,
        string expectedSha256,
        long expectedSizeBytes,
        string taskId,
        long expectedAttachmentRevision,
        long serverRevision,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!IsHash(expectedSha256) || expectedSizeBytes <= 0)
            throw new ApiException(400, "attachment.invalid", "附件 hash/size 无效。");
        var attachmentId = NormalizeAttachmentId(id);
        var existing = await connection.SingleAsync(transaction, "SELECT id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision FROM attachments WHERE id=$id AND user_id=$user AND deleted=0",
            reader => new Existing(reader.Str("id"), reader.Str("user_id"), reader.Str("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Long("created_at"), reader.Long("updated_at"), reader.Long("server_revision")), ct, ("$id", attachmentId), ("$user", userId)).ConfigureAwait(false);
        if (existing is null || existing.UserId != userId || existing.Revision != expectedAttachmentRevision)
            throw new ApiException(409, "attachment.revision_conflict", "附件不存在或版本已变化。");
        if (existing.Task != taskId || existing.Hash != expectedSha256.ToLowerInvariant() || existing.Size != expectedSizeBytes)
            throw new ApiException(409, "attachment.metadata_conflict", "附件元数据与同步命令不一致。");
        var item = new AttachmentItem(attachmentId, taskId, existing.Name, existing.Size, existing.Hash, existing.Created, clock.GetUtcNow().ToUnixTimeSeconds());
        await VerifyFileAsync(userId, item, ct).ConfigureAwait(false);
        await connection.ExecuteAsync(transaction, "UPDATE attachments SET server_revision=$revision,updated_at=$now WHERE id=$id AND user_id=$user AND server_revision=$expected",
            ct, ("$revision", serverRevision), ("$now", item.UpdatedAt), ("$id", attachmentId), ("$user", userId), ("$expected", expectedAttachmentRevision)).ConfigureAwait(false);
        return item;
    }

    public async Task<AttachmentFile> OpenVerifiedAsync(string userId, string attachmentId, CancellationToken ct)
    {
        var metadata = await FindMetadataAsync(userId, NormalizeAttachmentId(attachmentId), ct).ConfigureAwait(false);
        if (metadata is null) throw new ApiException(404, "attachment.not_found", "附件不存在。");
        var item = metadata.Value.Item;
        return new(item, await VerifyFileAsync(userId, item, ct).ConfigureAwait(false));
    }

    private async Task<string> VerifyFileAsync(string userId, AttachmentItem item, CancellationToken ct)
    {
        var path = Path.Combine(AttachmentPaths.UserDirectory(options, userId), "blobs", item.Id + "-" + item.Sha256 + ".bin");
        if (!File.Exists(path))
            path = AttachmentPaths.FileFor(options, userId, item.Id, item.FileName);
        if (!File.Exists(path) || new FileInfo(path).Length != item.SizeBytes)
            throw new ApiException(409, "attachment.blob_missing", "附件元数据存在但字节不可用，请重新上传。");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (actual != item.Sha256)
            throw new ApiException(409, "attachment.blob_corrupt", "附件字节哈希与元数据不一致，请重新上传。");
        return path;
    }

    public async Task DeleteAsync(string userId, string attachmentId, CancellationToken ct) =>
        throw new ApiException(409, "attachment.version_required", "镜像删除已禁用；请通过带版本的同步命令提交附件删除。");

    public Task DeleteUserFilesAsync(string userId, CancellationToken ct)
    {
        try { Directory.Delete(AttachmentPaths.UserDirectory(options, userId), recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { logger.LogError(exception, "Attachment deletion failed for user {UserId}", userId); }
        return Task.CompletedTask;
    }

    public Task<int> CleanupAsync(CancellationToken ct = default)
    {
        var removed = 0;
        if (!Directory.Exists(StagingRoot)) return Task.FromResult(0);
        var cutoff = clock.GetUtcNow().ToUnixTimeSeconds() - 86400;
        foreach (var directory in Directory.GetDirectories(StagingRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            long created;
            try { created = new DirectoryInfo(directory).CreationTimeUtc.ToFileTimeUtc() / TimeSpan.TicksPerSecond - 11644473600; }
            catch (IOException) { continue; }
            if (created < cutoff) { TryDeleteDirectory(directory); removed++; }
        }
        return Task.FromResult(removed);
    }

    private async Task<(AttachmentItem Item, long Revision)?> FindMetadataAsync(string userId, string id, CancellationToken ct) => await database.ReadAsync<(AttachmentItem Item, long Revision)?>(async (connection, token) =>
    {
        var row = await connection.SingleAsync(null, "SELECT id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision FROM attachments WHERE user_id=$user AND id=$id AND deleted=0",
            reader => new Existing(reader.Str("id"), reader.Str("user_id"), reader.Str("task_id"), reader.Str("file_name"), reader.Long("size_bytes"), reader.Str("sha256"), reader.Long("created_at"), reader.Long("updated_at"), reader.Long("server_revision")), token, ("$user", userId), ("$id", id)).ConfigureAwait(false);
        return row is null ? null : (new AttachmentItem(row.Id, row.Task, row.Name, row.Size, row.Hash, row.Created, row.Updated), row.Revision);
    }, ct).ConfigureAwait(false);

    private async Task<(string Directory, StagingMetadata Metadata)> ReadStagedAsync(string stagingId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(stagingId, "N", out _)) throw new ApiException(404, "attachment.staging_not_found", "附件暂存不存在。");
        var directory = Path.Combine(StagingRoot, stagingId);
        try
        {
            if (await File.ReadAllTextAsync(Path.Combine(directory, "complete"), ct).ConfigureAwait(false) != MarkerVersion) throw new IOException("incomplete");
            var metadata = System.Text.Json.JsonSerializer.Deserialize<StagingMetadata>(await File.ReadAllTextAsync(Path.Combine(directory, "metadata.json"), ct).ConfigureAwait(false));
            return metadata is null ? throw new IOException("missing metadata") : (directory, metadata);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new ApiException(409, "attachment.staging_invalid", "附件暂存不存在或不完整，请重新上传。"); }
    }

    private static string NormalizeAttachmentId(string value) => Guid.TryParse(value, out var id) ? id.ToString("D") : throw new ApiException(400, "attachment.id_invalid", "附件标识必须是 UUID。");
    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static void TryDeleteDirectory(string directory)
    { try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } }
    private sealed record CommittedOwner(string UserId, string Sha256, long SizeBytes);
    private sealed record StagingMetadata(string UserId, string Id, string TaskId, string FileName, long SizeBytes, string Sha256, long CreatedAt);
    private sealed record Existing(string Id, string UserId, string Task, string Name, long Size, string Hash, long Created, long Updated, long Revision);
}
