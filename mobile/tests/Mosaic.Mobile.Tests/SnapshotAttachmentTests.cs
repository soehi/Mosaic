using System.Text.Json;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Tests;

public sealed class SnapshotAttachmentTests : IDisposable
{
    private const string Epoch = "0123456789abcdef0123456789abcdef";
    private const string Sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Server_attachment_refs_survive_snapshot_digest_and_projection()
    {
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        var body = $$"""
        {
          "format": "mosaic-sync-snapshot-v2",
          "epoch": "{{Epoch}}",
          "cursor": "3",
          "items": [
            {
              "kind": "task",
              "key": "{{taskId:D}}",
              "serverRevision": 3,
              "revision": 3,
              "deleted": false,
              "payload": {{Sample.Payload(taskId, revision: 3)}},
              "attachments": [
                {
                  "id": "{{attachmentId}}",
                  "taskId": "{{taskId:D}}",
                  "fileName": "report.pdf",
                  "sizeBytes": 2048,
                  "sha256": "{{Sha256}}",
                  "addedAtUtc": "2026-11-30T01:02:03.0000000Z",
                  "serverRevision": 2,
                  "deleted": false
                }
              ]
            }
          ]
        }
        """;

        // V2SnapshotService hashes the same shape it serializes (AttachmentRef with
        // every property, nulls included). The DTO must reproduce that canonical form.
        using var serverHashInput = JsonDocument.Parse(body);
        var expectedDigest = CanonicalJsonV2.Sha256Hex(CanonicalJsonV2.Serialize(serverHashInput.RootElement));

        var snapshot = JsonSerializer.Deserialize<SnapshotV2Dto>(body, WireJson.Options)!;
        Assert.Equal(expectedDigest, CanonicalJsonV2.SnapshotDigest(snapshot));

        snapshot = snapshot with
        {
            Protocol = 2,
            SnapshotId = "00000000000000000000000000000001",
            Sequence = 3,
            StartCursor = "3",
            Floor = "0",
            SelfContained = true,
            ContentSha256 = expectedDigest,
        };

        var open = await TaskProjection.OpenAsync(
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"), _directory.Path, CancellationToken.None);
        Assert.True(open.IsOpened, open.Detail);
        await using var projection = open.Projection!;
        await projection.ReplaceSnapshotAsync(snapshot, DateTimeOffset.UtcNow, CancellationToken.None);

        var attachment = Assert.Single(await projection.GetAttachmentsAsync(taskId, CancellationToken.None));
        Assert.Equal(attachmentId, attachment.Id);
        Assert.Equal(taskId.ToString("D"), attachment.TaskId);
        Assert.Equal("report.pdf", attachment.FileName);
        Assert.Equal(2048, attachment.SizeBytes);
        Assert.Equal(Sha256, attachment.Sha256);
        Assert.Equal("2026-11-30T01:02:03.0000000Z", attachment.AddedAtUtc);
        Assert.Equal(2, attachment.ServerRevision);
    }

    [Fact]
    public async Task Capabilities_accepts_the_server_v2_migration_state()
    {
        var capabilities = FakeMosaicApi.Capabilities().Value! with { MigrationState = "v2" };
        var api = new FakeMosaicApi { Responder = (_, _, _) => FakeMosaicApi.Ok(capabilities) };
        var transport = new MosaicSyncTransport(api, new RecordingTokenSource());

        var result = await transport.CapabilitiesAsync(CancellationToken.None);

        Assert.True(result.IsSuccess, result.ErrorCode);
        Assert.Equal("v2", result.Value!.MigrationState);
    }
}
