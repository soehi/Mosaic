using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Storage;

/// <summary>
/// Per-user storage accounting across every persisted payload category:
/// live task attachments plus the UTF-8 byte size of legacy backup archives and
/// v2 snapshots. Sync items, the change log and command receipts are bounded by
/// their own retention policies and deliberately excluded (see server/README.md).
/// Every method accepts the caller's connection/transaction so a quota check can
/// run inside the same write transaction without opening a competing session.
/// </summary>
public sealed class UserStorageQuota(ServerOptions options)
{
    public long LimitBytes => options.UserStorageQuotaBytes;

    /// <summary>Attachments (<c>deleted=0</c>) + legacy backup archive bodies + v2 snapshot bodies.</summary>
    public Task<long> GetUsageAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string userId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.ScalarInt64Async(transaction, """
            SELECT
                (SELECT COALESCE(SUM(size_bytes),0) FROM attachments WHERE user_id=$user AND deleted=0)
              + (SELECT COALESCE(SUM(length(CAST(body_json AS BLOB))),0) FROM legacy_backup_archives WHERE user_id=$user)
              + (SELECT COALESCE(SUM(length(CAST(body_json AS BLOB))),0) FROM sync_snapshots WHERE user_id=$user)
            """, cancellationToken, ("$user", userId));
    }

    /// <summary>Backup archive and snapshot bytes only: the part of the quota attachments cannot use.</summary>
    public Task<long> GetAuxiliaryUsageAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string userId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.ScalarInt64Async(transaction, """
            SELECT
                (SELECT COALESCE(SUM(length(CAST(body_json AS BLOB))),0) FROM legacy_backup_archives WHERE user_id=$user)
              + (SELECT COALESCE(SUM(length(CAST(body_json AS BLOB))),0) FROM sync_snapshots WHERE user_id=$user)
            """, cancellationToken, ("$user", userId));
    }

    /// <summary>
    /// Manifest quota published to clients: the category attachment cap, further reduced by
    /// the bytes already held by backup archives and snapshots. Negative remains stay at zero.
    /// </summary>
    public long AttachmentAllowanceBytes(long auxiliaryBytes) =>
        Math.Min(options.AttachmentQuotaBytes, Math.Max(0, LimitBytes - auxiliaryBytes));

    /// <summary>
    /// Enforces the aggregate cap for one write. <paramref name="replacedBytes"/> is the size
    /// of the live row this write supersedes (zero for inserts). Throws
    /// <c>413 storage.quota_exceeded</c> with the projected usage and cap in whole MiB.
    /// </summary>
    public async Task EnsureCanAddAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string userId,
        long addedBytes,
        long replacedBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        var used = await GetUsageAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);
        var projected = used + addedBytes - replacedBytes;
        if (projected > LimitBytes)
        {
            throw QuotaExceeded(projected);
        }
    }

    public ApiException QuotaExceeded(long projectedBytes)
    {
        var usedMb = Math.Max(0, projectedBytes) / (1024 * 1024);
        var limitMb = LimitBytes / (1024 * 1024);
        return new ApiException(413, "storage.quota_exceeded",
            $"账号存储配额不足：已用 {usedMb} MB（{Math.Max(0, projectedBytes)} 字节），上限 {limitMb} MB（{LimitBytes} 字节）。");
    }
}
