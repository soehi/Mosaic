using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Mosaic.Server.Attachments;
using Mosaic.Server.Data;

namespace Mosaic.Server.Tests;

public sealed class AttachmentStagingTests
{
    [Fact]
    public async Task Staging_commits_only_with_the_sync_transaction_and_keeps_history_readable()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var userId = session.GetProperty("user").GetProperty("id").GetString()!;
        var id = Guid.NewGuid().ToString("D");
        var taskId = Guid.NewGuid().ToString("D");
        var bytes = Enumerable.Range(0, 4096).Select(index => (byte)(index % 251)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var service = host.App.Services.GetRequiredService<AttachmentService>();
        var database = host.App.Services.GetRequiredService<Database>();

        var staged = await service.PrepareAsync(userId, id, taskId, "photo.bin", bytes.Length, hash, new MemoryStream(bytes));
        var verified = await service.VerifyAsync(staged.StagingId);
        Assert.Equal(hash, verified.Sha256);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.WriteAsync<int>(async (connection, transaction, ct) =>
        {
            await service.CommitForSyncAsync(connection, transaction, staged.StagingId, 0, 7, taskId, ct);
            throw new InvalidOperationException("simulated task aggregate failure");
        }, CancellationToken.None));
        var manifest = await host.GetAsync("/v1/attachments", token);
        Assert.Equal(0, (await TestServerHost.JsonAsync(manifest)).GetProperty("items").GetArrayLength());
        var stagedAgain = await service.PrepareAsync(userId, id, taskId, "photo.bin", bytes.Length, hash, new MemoryStream(bytes));
        var committed = await database.WriteAsync<int>(async (connection, transaction, ct) =>
        {
            await service.CommitForSyncAsync(connection, transaction, stagedAgain.StagingId, 0, 7, taskId, ct);
            return 1;
        }, CancellationToken.None);
        Assert.Equal(1, committed);
        var reopened = await service.OpenVerifiedAsync(userId, id, CancellationToken.None);
        Assert.Equal(bytes.Length, new FileInfo(reopened.Path).Length);
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Delete, $"/v1/attachments/{id}", token: token)).StatusCode);
    }
}
