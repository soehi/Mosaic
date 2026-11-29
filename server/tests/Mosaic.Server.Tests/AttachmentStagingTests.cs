using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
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

    [Fact]
    public async Task V2_command_with_attachment_change_commits_inside_the_sync_transaction()
    {
        // Regression: AttachmentsAsync used to call a staging lookup that opened its own
        // database session while the sync write transaction was pending, so every command
        // carrying an attachment change failed with "命令没有绑定到连接的待处理事务".
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var userId = session.GetProperty("user").GetProperty("id").GetString()!;
        var service = host.App.Services.GetRequiredService<AttachmentService>();
        var database = host.App.Services.GetRequiredService<Database>();
        var attachmentGuid = Guid.NewGuid();
        var attachmentId = attachmentGuid.ToString("N");
        var attachmentRef = attachmentGuid.ToString("D");
        var taskId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, 2048).Select(index => (byte)(index % 97)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var initial = await service.PrepareAsync(userId, attachmentId, taskId.ToString("D"), "photo.bin", bytes.Length, hash, new MemoryStream(bytes));
        await database.WriteAsync<int>(async (connection, transaction, ct) =>
        {
            await service.CommitForSyncAsync(connection, transaction, initial.StagingId, 0, 0, taskId.ToString("D"), ct);
            return 1;
        }, CancellationToken.None);

        // The desktop re-uploads the same bytes as a staging token before referencing them.
        await service.PrepareAsync(userId, attachmentId, taskId.ToString("D"), "photo.bin", bytes.Length, hash, new MemoryStream(bytes));

        var payload = new
        {
            id = taskId.ToString(), title = "带附件任务", notes = "", isCompleted = false,
            createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z", revision = 1,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments = new object[]
            {
                new { id = attachmentRef, taskId = taskId.ToString(), fileName = "photo.bin", sizeBytes = bytes.Length, sha256 = hash, addedAtUtc = "2026-01-01T00:00:00Z" },
            },
        };
        var command = new
        {
            protocol = 2, deviceId = "desktop-a", kind = "task", key = "task." + taskId,
            payload, deleted = false, baseServerRevision = 0L, clientRevision = 1L,
            clientOperationId = "00000000000040008000000000000031",
            idempotencyKey = "00000000000040008000000000000031",
            baseProof = (object?)null,
            attachments = new object[]
            {
                new
                {
                    id = attachmentId, baseServerRevision = 0L, deleted = false,
                    payload = new { fileName = "photo.bin", sizeBytes = bytes.Length, sha256 = hash, addedAtUtc = "2026-01-01T00:00:00Z" },
                },
            },
        };

        var response = await host.PostAsync("/v1/sync/changes", command, token);
        if (response.StatusCode != HttpStatusCode.OK)
            foreach (var line in host.Logs.Messages.Where(l => l.Contains("Exception") || l.Contains("fail")))
                Console.WriteLine("DIAG " + line);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, raw);
        Console.WriteLine("RESPONSE " + raw);
        using var body = JsonDocument.Parse(raw);
        Assert.Equal("applied", body.RootElement.GetProperty("outcome").GetString());
        Assert.Contains(body.RootElement.GetProperty("changes").EnumerateArray(),
            change => change.GetProperty("kind").GetString() == "attachment");

        // The command returned an attachment change with serverRevision=1 — that is the
        // observable proof the staging lookup ran inside the caller's transaction without
        // opening a second session (the bug under test produced HTTP 500 here).
        Assert.Equal("1", body.RootElement.GetProperty("receipt").GetProperty("serverRevision").GetRawText());
        var attachmentChange = body.RootElement.GetProperty("changes").EnumerateArray()
            .Single(c => c.GetProperty("kind").GetString() == "attachment");
        Assert.Equal(attachmentGuid, Guid.Parse(attachmentChange.GetProperty("key").GetString()!));
        Assert.Equal(1L, attachmentChange.GetProperty("serverRevision").GetInt64());
    }
}
