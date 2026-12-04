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

    [Theory]
    [InlineData(null)]
    [InlineData("attachment.blob_missing")]
    [InlineData("attachment.blob_corrupt")]
    public async Task V2_command_publishes_a_public_upload_in_the_sync_transaction(string? fileError)
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var userId = session.GetProperty("user").GetProperty("id").GetString()!;
        var service = host.App.Services.GetRequiredService<AttachmentService>();
        var attachmentGuid = Guid.NewGuid();
        var attachmentId = attachmentGuid.ToString("N");
        var attachmentRef = attachmentGuid.ToString("D");
        var taskId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, 2048).Select(index => (byte)(index % 97)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        using var upload = await AttachmentTests.PutAttachmentAsync(host, token, attachmentGuid, taskId, "photo.bin", bytes, hash);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var uploaded = await service.OpenVerifiedAsync(userId, attachmentId, TestContext.Current.CancellationToken);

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

        if (fileError is not null)
        {
            var ct = TestContext.Current.CancellationToken;
            if (fileError == "attachment.blob_missing")
                File.Delete(uploaded.Path);
            else
                await File.WriteAllBytesAsync(uploaded.Path, new byte[bytes.Length], ct);

            using var failed = await host.PostAsync("/v1/sync/changes", command, token);
            Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
            Assert.Equal(fileError, TestServerHost.ErrorCode(await TestServerHost.JsonAsync(failed)));
            await File.WriteAllBytesAsync(uploaded.Path, bytes, ct);
        }

        using var response = await host.PostAsync("/v1/sync/changes", command, token);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, raw);
        using var body = JsonDocument.Parse(raw);
        Assert.Equal("applied", body.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(1L, body.RootElement.GetProperty("receipt").GetProperty("serverRevision").GetInt64());
        var attachmentChange = Assert.Single(body.RootElement.GetProperty("changes").EnumerateArray(),
            change => change.GetProperty("kind").GetString() == "attachment");
        Assert.Equal(attachmentGuid, Guid.Parse(attachmentChange.GetProperty("key").GetString()!));
        Assert.Equal(1L, attachmentChange.GetProperty("serverRevision").GetInt64());

        using var retry = await host.PostAsync("/v1/sync/changes", command, token);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var replay = await TestServerHost.JsonAsync(retry);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(1L, replay.GetProperty("receipt").GetProperty("serverRevision").GetInt64());
    }

    [Fact]
    public async Task V2_command_deletes_one_attachment_and_accepts_later_edits_and_task_deletion()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var taskId = Guid.NewGuid();
        var key = "task." + taskId;
        var keep = Guid.NewGuid();
        var remove = Guid.NewGuid();
        var keepBytes = Enumerable.Range(0, 1024).Select(index => (byte)(index % 89)).ToArray();
        var removeBytes = Enumerable.Range(0, 1536).Select(index => (byte)(index % 83)).ToArray();
        var keepHash = Convert.ToHexString(SHA256.HashData(keepBytes)).ToLowerInvariant();
        var removeHash = Convert.ToHexString(SHA256.HashData(removeBytes)).ToLowerInvariant();

        using var keepUpload = await AttachmentTests.PutAttachmentAsync(host, token, keep, taskId, "keep.bin", keepBytes, keepHash);
        Assert.Equal(HttpStatusCode.Created, keepUpload.StatusCode);
        using var removeUpload = await AttachmentTests.PutAttachmentAsync(host, token, remove, taskId, "remove.bin", removeBytes, removeHash);
        Assert.Equal(HttpStatusCode.Created, removeUpload.StatusCode);

        object Reference(Guid id, string fileName, int size, string hash) => new
        {
            id = id.ToString("D"), taskId = taskId.ToString("D"), fileName, sizeBytes = size, sha256 = hash,
            addedAtUtc = "2026-01-01T00:00:00Z",
        };
        object Payload(string title, long revision, object[] attachments) => new
        {
            id = taskId.ToString(), title, notes = "", isCompleted = false,
            createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z", revision,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments,
        };
        object Command(object? payload, bool deleted, long baseRevision, long clientRevision, string operationId, object[]? attachments = null) => new
        {
            protocol = 2, deviceId = "android-a", kind = "task", key,
            payload, deleted, baseServerRevision = baseRevision, clientRevision,
            clientOperationId = operationId, idempotencyKey = operationId,
            baseProof = (object?)null, attachments = attachments ?? Array.Empty<object>(),
        };
        object AddChange(Guid id, string fileName, byte[] bytes, string hash) => new
        {
            id = id.ToString("N"), baseServerRevision = 0L, deleted = false,
            payload = new { fileName, sizeBytes = bytes.Length, sha256 = hash, addedAtUtc = "2026-01-01T00:00:00Z" },
        };

        var create = Command(
            Payload("带附件任务", 1, new object[]
            {
                Reference(keep, "keep.bin", keepBytes.Length, keepHash),
                Reference(remove, "remove.bin", removeBytes.Length, removeHash),
            }),
            false, 0, 1, "00000000000040008000000000000071",
            new[] { AddChange(keep, "keep.bin", keepBytes, keepHash), AddChange(remove, "remove.bin", removeBytes, removeHash) });
        using var created = await host.PostAsync("/v1/sync/changes", create, token);
        Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // The submitted list already omits the removed attachment, so only the pre-command row may validate it.
        var removal = Command(
            Payload("带附件任务", 2, new object[] { Reference(keep, "keep.bin", keepBytes.Length, keepHash) }),
            false, 1, 2, "00000000000040008000000000000072",
            new object[] { new { id = remove.ToString("N"), baseServerRevision = 1L, deleted = true, payload = (object?)null } });
        using var removed = await host.PostAsync("/v1/sync/changes", removal, token);
        var removedRaw = await removed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(removed.StatusCode == HttpStatusCode.OK, removedRaw);
        using var removedBody = JsonDocument.Parse(removedRaw);
        var deletedChange = Assert.Single(removedBody.RootElement.GetProperty("changes").EnumerateArray(),
            change => change.GetProperty("kind").GetString() == "attachment");
        Assert.True(deletedChange.GetProperty("deleted").GetBoolean());
        Assert.Equal(remove, Guid.Parse(deletedChange.GetProperty("key").GetString()!));
        var currentAttachments = removedBody.RootElement.GetProperty("receipt").GetProperty("change")
            .GetProperty("attachments").EnumerateArray().ToArray();
        Assert.Equal(2, currentAttachments.Length);
        Assert.False(currentAttachments.Single(a => a.GetProperty("id").GetString() == keep.ToString("D"))
            .GetProperty("deleted").GetBoolean());
        Assert.True(currentAttachments.Single(a => a.GetProperty("id").GetString() == remove.ToString("D"))
            .GetProperty("deleted").GetBoolean());

        // A later ordinary edit must not require the deleted row in its list.
        var edit = Command(
            Payload("删除附件后编辑", 3, new object[] { Reference(keep, "keep.bin", keepBytes.Length, keepHash) }),
            false, 2, 3, "00000000000040008000000000000073");
        using var edited = await host.PostAsync("/v1/sync/changes", edit, token);
        Assert.True(edited.StatusCode == HttpStatusCode.OK, await edited.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // A whole-task tombstone carries no list and still applies.
        var tombstone = Command(null, true, 3, 4, "00000000000040008000000000000074");
        using var tombstoneResponse = await host.PostAsync("/v1/sync/changes", tombstone, token);
        var tombstoneRaw = await tombstoneResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(tombstoneResponse.StatusCode == HttpStatusCode.OK, tombstoneRaw);
        using var tombstoneBody = JsonDocument.Parse(tombstoneRaw);
        Assert.True(tombstoneBody.RootElement.GetProperty("receipt").GetProperty("change").GetProperty("deleted").GetBoolean());
        Assert.Equal(0, tombstoneBody.RootElement.GetProperty("receipt").GetProperty("change").GetProperty("attachments").GetArrayLength());

        // Deleting an attachment owned by another task is still rejected without partial writes.
        var foreignTask = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        using var foreignUpload = await AttachmentTests.PutAttachmentAsync(host, token, foreign, foreignTask, "foreign.bin", keepBytes, keepHash);
        Assert.Equal(HttpStatusCode.Created, foreignUpload.StatusCode);
        var staleRemoval = Command(
            Payload("跨任务删除", 4, new object[] { Reference(keep, "keep.bin", keepBytes.Length, keepHash) }),
            false, 4, 5, "00000000000040008000000000000075",
            new object[] { new { id = foreign.ToString("N"), baseServerRevision = 0L, deleted = true, payload = (object?)null } });
        using var stale = await host.PostAsync("/v1/sync/changes", staleRemoval, token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("sync.attachment_conflict", TestServerHost.ErrorCode(await TestServerHost.JsonAsync(stale)));
    }
}
