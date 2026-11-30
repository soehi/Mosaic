using System.Security.Cryptography;
using System.Text;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Auth;

public enum PairingRecoveryStage
{
    Claimed,
    ClaimedPollLost,
    ConfirmedResponseLost,
    ConfigurationFailed,
}

public sealed record PairingRecoveryRecord(
    string ServerOrigin,
    string ReferenceSha256,
    string DeviceCode,
    string ShortCode,
    long ExpiresAtUnixSeconds,
    int Interval,
    PairingRecoveryStage Stage,
    Mosaic.Mobile.Wire.SessionDto? Session,
    string? ErrorCode,
    string? ClaimSha256 = null);

/// <summary>Keystore-backed pending pairing. No claim secret or session is stored in preferences.</summary>
public sealed class PairingRecoveryStore(ISecretStorage storage)
{
    private const string Key = "mosaic.mobile.v3.pairing.v2";

    public async Task SaveAsync(PairingRecoveryRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!ServerAddress.TryNormalize(record.ServerOrigin, out _) || string.IsNullOrWhiteSpace(record.DeviceCode)
            || string.IsNullOrWhiteSpace(record.ShortCode) || record.ExpiresAtUnixSeconds <= 0)
        {
            throw new InvalidOperationException("pairing.recovery_invalid");
        }

        await storage.WriteAsync(Key, Encoding.UTF8.GetBytes(WireJson.Serialize(record)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PairingRecoveryRecord?> LoadAsync(CancellationToken cancellationToken)
    {
        var value = await storage.ReadAsync(Key, cancellationToken).ConfigureAwait(false);
        return value is null ? null : WireJson.Deserialize<PairingRecoveryRecord>(Encoding.UTF8.GetString(value));
    }

    public async Task<PairingRecoveryRecord?> LoadActiveAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var record = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        if (DateTimeOffset.FromUnixTimeSeconds(record.ExpiresAtUnixSeconds) <= now)
        {
            await storage.DeleteAsync(Key, cancellationToken).ConfigureAwait(false);
            return null;
        }

        return record;
    }

    public async Task<PairingRecoveryRecord?> LoadActiveAsync(
        string serverOrigin, string reference, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var record = await LoadActiveAsync(now, cancellationToken).ConfigureAwait(false);
        return record is not null
            && string.Equals(record.ServerOrigin, serverOrigin, StringComparison.Ordinal)
            && string.Equals(record.ReferenceSha256, ReferenceDigest(reference), StringComparison.Ordinal)
            ? record : null;
    }

    public Task DeleteAsync(CancellationToken cancellationToken) => storage.DeleteAsync(Key, cancellationToken);

    public static string ReferenceDigest(string reference) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reference)));
}
