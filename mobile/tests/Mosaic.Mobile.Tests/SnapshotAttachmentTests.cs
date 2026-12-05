using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Configuration;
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

    private sealed record Harness(MobileKernel Kernel, FakeMosaicApi Api, TokenStore Tokens, ServerConfiguration Configuration);

    private Harness CreateHarness()
    {
        var tokens = new TokenStore(new InMemorySecretStorage());
        var api = new FakeMosaicApi();
        var configuration = FixedServerConfigProvider.CreateConfiguration();
        var session = new SessionManager(new FakeApiFactory(api), tokens);
        var kernel = new MobileKernel(
            new FixedServerConfigProvider { Configuration = configuration }, session, new FakeApiFactory(api),
            _directory.Path, TimeProvider.System, new UnavailableFluidCloudAdapter());
        tokens.SaveSessionAsync(
            new StoredSession
            {
                ServerOrigin = configuration.NormalizedOrigin,
                UserId = "user-1",
                AccessToken = "access",
                RefreshToken = "refresh",
                AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                DeviceId = "device-1",
            },
            CancellationToken.None).GetAwaiter().GetResult();
        return new Harness(kernel, api, tokens, configuration);
    }

    private SnapshotAttachmentDto Attachment(string id, Guid taskId, string fileName, long size, string sha) => new()
    {
        Id = id, TaskId = taskId.ToString("D"), FileName = fileName, SizeBytes = size, Sha256 = sha,
        AddedAtUtc = "2026-11-30T01:02:03.0000000Z", ServerRevision = 2, Deleted = false,
    };

    private async Task SeedAsync(ServerConfiguration configuration, Guid taskId, string notes, params SnapshotAttachmentDto[] attachments)
    {
        var item = new SnapshotItemDto
        {
            Kind = SyncKinds.Task,
            Key = taskId.ToString("D"),
            ServerRevision = 3,
            Revision = 3,
            Deleted = false,
            Payload = JsonDocument.Parse(Sample.Payload(taskId, revision: 3, notes: notes)).RootElement.Clone(),
            Attachments = [.. attachments],
        };
        var snapshot = new SnapshotV2Dto
        {
            Protocol = 2, Format = "mosaic-sync-snapshot-v2", SnapshotId = "00000000000000000000000000000009",
            Sequence = 3, Epoch = Epoch, Floor = "0", Cursor = "3", StartCursor = "3", SelfContained = true,
            Items = [item],
        };
        snapshot = snapshot with { ContentSha256 = CanonicalJsonV2.SnapshotDigest(snapshot) };

        var open = await TaskProjection.OpenAsync(
            ProjectionIdentity.Create(configuration.NormalizedOrigin, "user-1"), _directory.Path, CancellationToken.None);
        Assert.True(open.IsOpened, open.Detail);
        await using var projection = open.Projection!;
        await projection.ReplaceSnapshotAsync(snapshot, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task Widget_detail_lists_attachments_after_the_notes()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        await SeedAsync(harness.Configuration, taskId, "周报备注",
            Attachment(attachmentId, taskId, "report.pdf", 2048, Sha256));

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var detail = await harness.Kernel.ReadWidgetDetailAsync(taskId, owner, ct);
        var attachments = await harness.Kernel.ReadWidgetAttachmentsAsync(taskId, owner, ct);

        Assert.NotNull(detail);
        Assert.Equal("周报备注", detail!.Value.Notes);
        var attachment = Assert.Single(attachments);
        Assert.Equal(attachmentId, attachment.Id);
        Assert.Equal("report.pdf", attachment.FileName);
        Assert.Equal("report.pdf · 2 KB", AttachmentDisplay.RowLabel(attachment));
    }

    [Fact]
    public async Task Widget_detail_omits_the_attachment_rows_when_there_are_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        await SeedAsync(harness.Configuration, Sample.TaskId, "周报备注");

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var detail = await harness.Kernel.ReadWidgetDetailAsync(Sample.TaskId, owner, ct);
        var attachments = await harness.Kernel.ReadWidgetAttachmentsAsync(Sample.TaskId, owner, ct);

        Assert.NotNull(detail);
        Assert.Equal("周报备注", detail!.Value.Notes);
        Assert.Empty(attachments);
        Assert.Empty(harness.Api.Requests);
    }

    [Fact]
    public async Task Widget_detail_opens_for_an_attachments_only_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        var taskId = Sample.TaskId;
        await SeedAsync(harness.Configuration, taskId, string.Empty,
            Attachment(Guid.NewGuid().ToString("N"), taskId, "report.pdf", 2048, Sha256));

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var detail = await harness.Kernel.ReadWidgetDetailAsync(taskId, owner, ct);

        Assert.NotNull(detail);
        Assert.Equal(string.Empty, detail!.Value.Notes);
        Assert.Single(await harness.Kernel.ReadWidgetAttachmentsAsync(taskId, owner, ct));
    }

    [Fact]
    public void Attachment_row_label_renders_name_and_size()
    {
        var metadata = new AttachmentMetadata("id", "task", "../../报告.pdf", 1536, Sha256, "2026-11-30T01:02:03Z", 2);
        Assert.Equal("报告.pdf · 1.5 KB", AttachmentDisplay.RowLabel(metadata));
        Assert.Equal("0 B", AttachmentDisplay.FormatSize(0));
        Assert.Equal("512 B", AttachmentDisplay.FormatSize(512));
        Assert.Equal("2 MB", AttachmentDisplay.FormatSize(2 * 1024 * 1024));
    }

    [Fact]
    public void Attachment_action_codec_round_trips_task_key_and_attachment_id()
    {
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid().ToString("N");

        var extras = AttachmentActionCodec.BuildFillInExtras(taskId, attachmentId);

        Assert.Equal(taskId.ToString("D"), extras[AttachmentActionCodec.ExtraTaskKey]);
        Assert.Equal(attachmentId, extras[AttachmentActionCodec.ExtraAttachmentId]);

        Assert.True(AttachmentActionCodec.TryParse(
            AttachmentActionCodec.Action,
            extras[AttachmentActionCodec.ExtraTaskKey],
            extras[AttachmentActionCodec.ExtraAttachmentId],
            out var request));
        Assert.Equal(taskId, request.TaskKey);
        Assert.Equal(attachmentId, request.AttachmentId);
    }

    [Fact]
    public void Attachment_action_codec_rejects_other_actions_and_malformed_ids()
    {
        var taskKey = Guid.NewGuid().ToString("D");
        var attachmentId = Guid.NewGuid().ToString("N");

        Assert.False(AttachmentActionCodec.TryParse("detail", taskKey, attachmentId, out _));
        Assert.False(AttachmentActionCodec.TryParse(AttachmentActionCodec.Action, "not-a-guid", attachmentId, out _));
        Assert.False(AttachmentActionCodec.TryParse(AttachmentActionCodec.Action, taskKey, "not-a-guid", out _));
        Assert.False(AttachmentActionCodec.TryParse(AttachmentActionCodec.Action, taskKey, string.Empty, out _));
    }

    [Fact]
    public async Task Download_verified_attachment_is_published_without_a_part_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        var body = Encoding.UTF8.GetBytes("hello mosaic attachment");
        await SeedAsync(harness.Configuration, taskId, "备注",
            Attachment(attachmentId, taskId, "report.txt", body.Length, Sha256Hex(body)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            _ when path == "v1/attachments/" + attachmentId => FakeMosaicApi.Ok(body),
            _ => throw new InvalidOperationException($"{method} {path}"),
        };

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var downloads = Path.Combine(_directory.Path, "downloads");
        var result = await harness.Kernel.DownloadAttachmentAsync(attachmentId, owner, downloads, ct);

        Assert.True(result.IsSuccess, result.ErrorCode);
        Assert.Equal(AttachmentDownloadOutcome.Completed, result.Outcome);
        Assert.NotNull(result.Path);
        Assert.True(File.Exists(result.Path));
        Assert.Equal(body, await File.ReadAllBytesAsync(result.Path!, ct));
        Assert.Equal(body.Length, result.SizeBytes);
        Assert.Empty(Directory.GetFiles(downloads, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Download_rejects_a_body_whose_checksum_does_not_match()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        var body = Encoding.UTF8.GetBytes("tampered payload");
        await SeedAsync(harness.Configuration, taskId, "备注",
            Attachment(attachmentId, taskId, "report.txt", body.Length, Sha256));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            _ when path == "v1/attachments/" + attachmentId => FakeMosaicApi.Ok(body),
            _ => throw new InvalidOperationException($"{method} {path}"),
        };

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var downloads = Path.Combine(_directory.Path, "downloads");
        var result = await harness.Kernel.DownloadAttachmentAsync(attachmentId, owner, downloads, ct);

        Assert.Equal(AttachmentDownloadOutcome.VerificationFailed, result.Outcome);
        Assert.Null(result.Path);
        Assert.Equal("attachment.hash_mismatch", result.ErrorCode);
        Assert.Empty(Directory.Exists(downloads) ? Directory.GetFiles(downloads, "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Download_rejects_a_body_whose_size_does_not_match()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        var body = Encoding.UTF8.GetBytes("short");
        await SeedAsync(harness.Configuration, taskId, "备注",
            Attachment(attachmentId, taskId, "report.bin", body.Length + 10, Sha256Hex(body)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            _ when path == "v1/attachments/" + attachmentId => FakeMosaicApi.Ok(body),
            _ => throw new InvalidOperationException($"{method} {path}"),
        };

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var downloads = Path.Combine(_directory.Path, "downloads");
        var result = await harness.Kernel.DownloadAttachmentAsync(attachmentId, owner, downloads, ct);

        Assert.Equal(AttachmentDownloadOutcome.VerificationFailed, result.Outcome);
        Assert.Equal("attachment.size_mismatch", result.ErrorCode);
        Assert.Empty(Directory.Exists(downloads) ? Directory.GetFiles(downloads, "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Download_reports_not_found_when_the_server_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        var taskId = Sample.TaskId;
        var attachmentId = Guid.NewGuid().ToString("N");
        var body = Encoding.UTF8.GetBytes("gone");
        await SeedAsync(harness.Configuration, taskId, "备注",
            Attachment(attachmentId, taskId, "report.txt", body.Length, Sha256Hex(body)));
        harness.Api.Responder = (method, path, _) => path switch
        {
            "v1/auth/me" => FakeMosaicApi.Ok(new MeDto { User = new UserDto { Id = "user-1" } }),
            _ when path == "v1/attachments/" + attachmentId => FakeMosaicApi.Failure<byte[]>(404, "attachment.not_found"),
            _ => throw new InvalidOperationException($"{method} {path}"),
        };

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var downloads = Path.Combine(_directory.Path, "downloads");
        var result = await harness.Kernel.DownloadAttachmentAsync(attachmentId, owner, downloads, ct);

        Assert.Equal(AttachmentDownloadOutcome.NotFound, result.Outcome);
        Assert.Null(result.Path);
        Assert.Empty(Directory.Exists(downloads) ? Directory.GetFiles(downloads, "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Download_reports_not_found_when_the_attachment_is_not_in_the_projection()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness();
        harness.Api.Responder = (_, path, _) => throw new InvalidOperationException(path);
        await SeedAsync(harness.Configuration, Sample.TaskId, "备注");

        var owner = (await harness.Kernel.ReadCachedModelAsync(ct)).OwnerKey!;
        var result = await harness.Kernel.DownloadAttachmentAsync(
            Guid.NewGuid().ToString("N"), owner, Path.Combine(_directory.Path, "downloads"), ct);

        Assert.Equal(AttachmentDownloadOutcome.NotFound, result.Outcome);
        Assert.Empty(harness.Api.Requests);
    }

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
