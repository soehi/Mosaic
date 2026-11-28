using Mosaic.Mobile.Core.Auth;

namespace Mosaic.Mobile.Tests;

public sealed class PairingRecoveryTests
{
    [Fact]
    public async Task Pending_claim_and_response_loss_restore_through_secret_storage_only()
    {
        var storage = new MemoryStorage();
        var store = new PairingRecoveryStore(storage);
        var pending = new PairingRecoveryRecord("https://mosaic.test/", PairingRecoveryStore.ReferenceDigest("reference"),
            "43-character-device-code-abcdefghijklmnopqrstu", "123456",
            DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds(), 2, PairingRecoveryStage.ConfirmedResponseLost,
            new Mosaic.Mobile.Wire.SessionDto { AccessToken = "secret", RefreshToken = "refresh" }, "pairing.response_lost");
        await store.SaveAsync(pending, CancellationToken.None);
        var restored = await store.LoadActiveAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(PairingRecoveryStage.ConfirmedResponseLost, restored!.Stage);
        Assert.Equal("refresh", restored.Session!.RefreshToken);
        Assert.DoesNotContain("https://mosaic.test", storage.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1, storage.Writes);
    }

    [Fact]
    public async Task Expired_recovery_is_deleted_instead_of_reclaimed()
    {
        var store = new PairingRecoveryStore(new MemoryStorage());
        await store.SaveAsync(new PairingRecoveryRecord("https://mosaic.test/", new string('a', 64), "code", "123456",
            DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds(), 2, PairingRecoveryStage.Claimed, null, null), CancellationToken.None);
        Assert.Null(await store.LoadActiveAsync(DateTimeOffset.UtcNow, CancellationToken.None));
    }

    private sealed class MemoryStorage : ISecretStorage
    {
        private readonly Dictionary<string, byte[]> _data = [];
        public IEnumerable<string> Keys => _data.Keys;
        public int Writes { get; private set; }
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken) => Task.FromResult(_data.TryGetValue(key, out var value) ? value : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken) { _data[key] = value; Writes++; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken) { _data.Remove(key); return Task.CompletedTask; }
    }
}
