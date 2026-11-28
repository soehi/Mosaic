using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;
using Mosaic.Server.RateLimiting;
using Mosaic.Server.Security;

namespace Mosaic.Server.Auth;

internal sealed class MobilePairingService(
    Database database, SessionService sessions, SecretHasher hasher, WindowLimiter limiter, TimeProvider clock,
    SecretProtector protector)
{
    private const int LifetimeSeconds = 300;
    private const int IntervalSeconds = 2;
    private const int RecoverySeconds = 300;

    public Task<string> StartAsync(SessionPrincipal principal, string? requestKey, CancellationToken ct)
    {
        Limit("start:" + principal.FamilyId, 10);
        var reference = requestKey is { Length: >= 32 and <= 128 } && requestKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("mobile-pairing/" + principal.FamilyId),
                System.Text.Encoding.UTF8.GetBytes(requestKey)))
            : Tokens.Create();
        var referenceHash = Hash(reference);
        return database.WriteAsync(async (connection, transaction, token) =>
        {
            var now = Now();
            await RequireActiveAsync(connection, transaction, principal.User.Id, principal.FamilyId, now, token);
            var existing = await connection.ScalarInt64Async(transaction,
                "SELECT COUNT(*) FROM mobile_pairings WHERE reference_hash=$reference AND user_id=$user AND family_id=$family AND cancelled_at IS NULL AND expires_at>$now",
                token, ("$reference", referenceHash), ("$user", principal.User.Id), ("$family", principal.FamilyId), ("$now", now)).ConfigureAwait(false);
            if (existing > 0) return reference;
            await connection.ExecuteAsync(transaction,
                """
                DELETE FROM device_auth WHERE id IN (SELECT device_id FROM mobile_pairings WHERE expires_at <= $now);
                DELETE FROM mobile_pairings WHERE expires_at <= $now;
                UPDATE mobile_pairings SET cancelled_at = $now
                WHERE user_id = $user AND family_id = $family AND cancelled_at IS NULL
                    AND COALESCE((SELECT state FROM device_auth WHERE id = device_id), 'pending') <> 'consumed';
                INSERT INTO mobile_pairings(reference_hash, user_id, family_id, expires_at)
                VALUES($reference, $user, $family, $expires);
                """, token, ("$reference", referenceHash), ("$user", principal.User.Id),
                ("$family", principal.FamilyId), ("$now", now), ("$expires", now + LifetimeSeconds));
            return reference;
        }, ct);
    }

    public Task<MobileClaim> ClaimAsync(string? reference, string? label, string? version, string ipHash, CancellationToken ct)
    {
        Limit("claim:" + ipHash, 30);
        var hash = Hash(reference);
        var deviceCode = Tokens.Create();
        var shortCode = Tokens.CreateEmailCode();
        return database.WriteAsync(async (connection, transaction, token) =>
        {
            var row = await FindAsync(connection, transaction, "p.reference_hash", hash, token) ?? throw Invalid();
            var now = Now();
            if (row.ClaimReference == reference && row.DeviceCodeCipher is not null && row.ShortCode is not null)
                return new MobileClaim(protector.Decrypt(row.DeviceCodeCipher), row.ShortCode, Math.Max(1, row.ExpiresAt - now), IntervalSeconds);
            if (!row.Active(now) || row.State != "waiting")
            {
                throw Invalid();
            }

            await RequireActiveAsync(connection, transaction, row.User.Id, row.FamilyId, now, token);
            var id = Guid.NewGuid().ToString("N");
            await connection.ExecuteAsync(transaction,
                """
                INSERT INTO device_auth(id, user_code_hash, device_code_hash, state, user_id,
                    device_label, platform, app_version, created_at, expires_at)
                VALUES($id, $unused, $code, 'pending', $user, $label, 'android', $version, $now, $expires);
                UPDATE mobile_pairings SET device_id = $id, short_code = $short,
                    claim_reference = $claimReference, device_code_cipher = $deviceCipher WHERE reference_hash = $ref;
                """, token, ("$id", id), ("$unused", Tokens.Hash(Tokens.Create())),
                ("$code", hasher.DeviceCodeHash(deviceCode)), ("$user", row.User.Id),
                ("$label", AuthSupport.SanitizeDeviceLabel(label)), ("$version", AuthSupport.SanitizeShort(version)),
                ("$now", now), ("$expires", row.ExpiresAt), ("$short", shortCode), ("$ref", hash),
                ("$claimReference", reference), ("$deviceCipher", protector.Encrypt(deviceCode)));
            return new MobileClaim(deviceCode, shortCode, row.ExpiresAt - now, IntervalSeconds);
        }, ct);
    }

    public Task<MobilePairingStatus> StatusAsync(SessionPrincipal principal, string? reference, CancellationToken ct)
    {
        var hash = Hash(reference);
        return database.ReadAsync(async (connection, token) =>
        {
            var row = Owned(await FindAsync(connection, null, "p.reference_hash", hash, token), principal);
            return new MobilePairingStatus(row.Cancelled ? "cancelled" : row.ExpiresAt <= Now() ? "expired" : row.State,
                row.DeviceLabel, row.AppVersion);
        }, ct);
    }

    public Task ApproveAsync(SessionPrincipal principal, string? reference, string? shortCode, CancellationToken ct)
    {
        Limit("approve:" + principal.FamilyId, 15);
        var hash = Hash(reference);
        return database.WriteAsync(async (connection, transaction, token) =>
        {
            var row = Owned(await FindAsync(connection, transaction, "p.reference_hash", hash, token), principal);
            var now = Now();
            if (!row.Active(now) || row.State != "pending" || row.ShortCode != shortCode)
            {
                throw new ApiException(409, "mobile.approval_invalid", "配对状态已变更或配对码不匹配。");
            }

            await RequireActiveAsync(connection, transaction, principal.User.Id, principal.FamilyId, now, token);
            return await connection.ExecuteAsync(transaction,
                "UPDATE device_auth SET state = 'approved', approved_at = $now WHERE id = $id",
                token, ("$now", now), ("$id", row.DeviceId));
        }, ct);
    }

    public Task CancelAsync(SessionPrincipal principal, string? reference, CancellationToken ct)
    {
        var hash = Hash(reference);
        return database.WriteAsync(async (connection, transaction, token) =>
        {
            var row = Owned(await FindAsync(connection, transaction, "p.reference_hash", hash, token), principal);
            if (row.State != "consumed")
            {
                await connection.ExecuteAsync(transaction,
                    "UPDATE mobile_pairings SET cancelled_at = $now WHERE reference_hash = $ref AND cancelled_at IS NULL",
                    token, ("$now", Now()), ("$ref", hash));
            }

            return 0;
        }, ct);
    }

    public Task<DevicePollResult> PollAsync(string? deviceCode, string ipHash, CancellationToken ct)
    {
        Hash(deviceCode);
        var hash = hasher.DeviceCodeHash(deviceCode!);
        Limit("poll-ip:" + ipHash, 180);
        Limit("poll:" + hash, 60);
        return database.WriteAsync(async (connection, transaction, token) =>
        {
            var row = await FindAsync(connection, transaction, "d.device_code_hash", hash, token) ?? throw Invalid();
            var now = Now();
            if (row.RecoveryPayload is not null && row.RecoveryExpiresAt >= now && !row.Cancelled)
            {
                var wrapped = row.RecoveryKey is { Length: > 0 } bytes
                    ? protector.Decrypt(System.Text.Encoding.UTF8.GetString(bytes))
                    : throw Invalid();
                return new DevicePollResult("approved", DecryptSession(Convert.FromBase64String(wrapped), row.RecoveryPayload));
            }
            if (row.RecoveryPayload is not null || row.RecoveryKey is not null)
            {
                await connection.ExecuteAsync(transaction,
                    "UPDATE mobile_pairings SET recovery_expires_at=NULL,recovery_key=NULL,recovery_payload=NULL WHERE reference_hash=$ref",
                    token, ("$ref", row.ReferenceHash));
            }
            if (row.State == "consumed")
            {
                return new DevicePollResult("consumed", null);
            }

            if (!row.Active(now) || !await IsActiveAsync(connection, transaction, row.User.Id, row.FamilyId, now, token))
            {
                return new DevicePollResult(row.ExpiresAt <= now ? "expired" : "denied", null);
            }

            if (row.State == "pending")
            {
                if (row.LastPolledAt is { } last && now - last < IntervalSeconds)
                {
                    return new DevicePollResult("slow_down", null);
                }

                await connection.ExecuteAsync(transaction,
                    "UPDATE device_auth SET last_polled_at = $now WHERE id = $id", token,
                    ("$now", now), ("$id", row.DeviceId));
                return new DevicePollResult("pending", null);
            }

            var session = await sessions.CreateWithinTransactionAsync(connection, transaction, row.User,
                row.DeviceLabel ?? string.Empty, "android", token);
            var recoveryKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var wrappedKey = protector.Encrypt(Convert.ToBase64String(recoveryKey));
            await connection.ExecuteAsync(transaction, """
                UPDATE device_auth SET state='consumed', consumed_at=$now WHERE id=$id;
                UPDATE mobile_pairings SET recovery_expires_at=$until,recovery_key=$key,recovery_payload=$payload
                WHERE reference_hash=$ref;
                """, token, ("$now", now), ("$id", row.DeviceId), ("$until", now + RecoverySeconds),
                ("$key", System.Text.Encoding.UTF8.GetBytes(wrappedKey)), ("$payload", EncryptSession(recoveryKey, session)), ("$ref", row.ReferenceHash));
            return new DevicePollResult("approved", session);
        }, ct);
    }

    private static Task<Pairing?> FindAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string column, string hash, CancellationToken ct) => connection.SingleAsync(transaction,
        $"""
        SELECT p.family_id, p.expires_at, p.cancelled_at, p.short_code, p.reference_hash,
            p.claim_reference, p.device_code_cipher, p.recovery_expires_at, p.recovery_key, p.recovery_payload, d.id AS device_id,
            COALESCE(d.state, 'waiting') AS state, d.device_label, d.app_version, d.last_polled_at,
            u.id AS user_id, u.email, u.created_at, u.email_verified_at
        FROM mobile_pairings p JOIN users u ON u.id = p.user_id
        LEFT JOIN device_auth d ON d.id = p.device_id WHERE {column} = $hash
        """,
        reader => new Pairing(
            new SessionUser(reader.Str("user_id"), reader.Str("email"), reader.Long("created_at"), reader.Long("email_verified_at")),
            reader.Str("family_id"), reader.Long("expires_at"), reader.LongOrNull("cancelled_at") is not null,
            reader.StrOrNull("short_code"), reader.StrOrNull("device_id"), reader.Str("state"),
            reader.StrOrNull("device_label"), reader.StrOrNull("app_version"), reader.LongOrNull("last_polled_at"),
            reader.Str("reference_hash"), reader.StrOrNull("claim_reference"), reader.StrOrNull("device_code_cipher"),
            reader.LongOrNull("recovery_expires_at"), reader.BlobOrNull("recovery_key"), reader.StrOrNull("recovery_payload")),
        ct, ("$hash", hash));

    private static async Task<bool> IsActiveAsync(SqliteConnection connection, SqliteTransaction transaction,
        string userId, string familyId, long now, CancellationToken ct) =>
        await connection.SingleAsync(transaction,
            """
            SELECT id FROM refresh_tokens WHERE user_id = $user AND family_id = $family
                AND revoked_at IS NULL AND expires_at > $now LIMIT 1
            """, reader => reader.Str("id"), ct, ("$user", userId), ("$family", familyId), ("$now", now)) is not null;

    private static async Task RequireActiveAsync(SqliteConnection connection, SqliteTransaction transaction,
        string userId, string familyId, long now, CancellationToken ct)
    {
        if (!await IsActiveAsync(connection, transaction, userId, familyId, now, ct))
        {
            throw Invalid();
        }
    }

    private static Pairing Owned(Pairing? row, SessionPrincipal principal) =>
        row is not null && row.User.Id == principal.User.Id && row.FamilyId == principal.FamilyId ? row : throw Invalid();

    private static string Hash(string? reference) =>
        reference is { Length: 43 } && reference.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? Tokens.Hash(reference) : throw Invalid();

    private void Limit(string key, int count)
    {
        if (!limiter.TryAcquire("mobile:" + key, count, TimeSpan.FromMinutes(1)))
        {
            throw new ApiException(429, "mobile.rate_limited", "请求过于频繁，请稍后再试。", retryAfterSeconds: 60);
        }
    }

    private long Now() => clock.GetUtcNow().ToUnixTimeSeconds();

    private static ApiException Invalid() => new(404, "mobile.invalid_pairing", "配对已失效，请从桌面重新扫码。");

    private sealed record Pairing(SessionUser User, string FamilyId, long ExpiresAt, bool Cancelled,
        string? ShortCode, string? DeviceId, string State, string? DeviceLabel, string? AppVersion, long? LastPolledAt,
        string ReferenceHash, string? ClaimReference, string? DeviceCodeCipher, long? RecoveryExpiresAt,
        byte[]? RecoveryKey, string? RecoveryPayload)
    {
        public bool Active(long now) => !Cancelled && now < ExpiresAt;
    }

    private static string EncryptSession(byte[] key, SessionTokens session)
    {
        var plaintext = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(session);
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    private static SessionTokens DecryptSession(byte[]? key, string? payload)
    {
        if (key is null || payload is null) throw Invalid();
        var data = Convert.FromBase64String(payload);
        var plaintext = new byte[data.Length - 28];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plaintext);
        return System.Text.Json.JsonSerializer.Deserialize<SessionTokens>(plaintext) ?? throw Invalid();
    }
}

internal sealed record MobileClaim(string DeviceCode, string ShortCode, long ExpiresIn, int Interval);
internal sealed record MobilePairingStatus(string State, string? DeviceLabel, string? AppVersion);
