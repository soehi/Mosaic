using System.Text.Json;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Tests;

public sealed class SyncTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Bootstrap_restores_tasks_and_does_not_stamp_the_snapshot_revision()
    {
        var items = new[] { Sample.BackupItem(Sample.TaskId, Sample.Payload(Sample.TaskId)) };
        var snapshot = Sample.Snapshot(items);
        var manifest = Sample.Manifest(snapshot);

        var api = new FakeMosaicApi
        {
            Responder = (method, _, _) => method switch
            {
                "GET" => FakeMosaicApi.Ok(manifest),
                "GET-BYTES" => FakeMosaicApi.Ok(JsonSerializer.SerializeToUtf8Bytes(snapshot)),
                _ => throw new InvalidOperationException(method),
            },
        };

        var projection = await OpenAsync();
        await using (projection)
        {
            var result = await new SnapshotBootstrapService().RunAsync(api, projection, "token", CancellationToken.None);

            Assert.True(result.IsRestored, result.ErrorCode);
            Assert.Equal(1, result.TaskCount);
            var stored = await projection.FindAsync(Sample.TaskId, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal(42, stored!.ServerRevision);
            Assert.Equal(2, stored.Revision);
            Assert.NotNull(projection.Baseline);
            Assert.Equal("snapshot-1", projection.Baseline!.SnapshotId);
            Assert.Equal("7", projection.Cursor);
        }
    }

    [Fact]
    public async Task Bootstrap_rejects_a_snapshot_whose_digest_does_not_match()
    {
        var items = new[] { Sample.BackupItem(Sample.TaskId, Sample.Payload(Sample.TaskId)) };
        var snapshot = Sample.Snapshot(items);
        var manifest = Sample.Manifest(snapshot) with { ContentSha256 = new string('a', 64) };

        var api = new FakeMosaicApi
        {
            Responder = (method, _, _) => method switch
            {
                "GET" => FakeMosaicApi.Ok(manifest),
                "GET-BYTES" => FakeMosaicApi.Ok(JsonSerializer.SerializeToUtf8Bytes(snapshot)),
                _ => throw new InvalidOperationException(method),
            },
        };

        var projection = await OpenAsync();
        await using (projection)
        {
            var result = await new SnapshotBootstrapService().RunAsync(api, projection, "token", CancellationToken.None);

            Assert.Equal(BootstrapOutcome.Corrupt, result.Outcome);
            Assert.Equal(WireErrorCodes.BackupHashMismatch, result.ErrorCode);
            Assert.Null(await projection.FindAsync(Sample.TaskId, CancellationToken.None));
            Assert.Empty(await projection.ListVisibleAsync(5, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Pull_walks_pages_and_stops_at_the_head()
    {
        var projection = await OpenAsync();
        await using (projection)
        {
            await projection.ReplaceAsync(
                [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))],
                new ProjectionBaseline("snapshot-1", 42, DateTimeOffset.UtcNow, "7", DateTimeOffset.UtcNow),
                CancellationToken.None);

            var pageOne = new SyncChangePageDto
            {
                Protocol = 2,
                Epoch = "0123456789abcdef0123456789abcdef",
                Changes =
                [
                    new SyncChangeDto
                    {
                        Kind = SyncKinds.Task,
                        Key = Sample.TaskId.ToString("D"),
                        ServerRevision = 43,
                        Payload = JsonDocument.Parse(Sample.Payload(Sample.TaskId, revision: 5, title: "第一页")).RootElement.Clone(),
                        Cursor = "8",
                    },
                ],
                NextCursor = "8",
                HasMore = true,
            };
            var pageTwo = new SyncChangePageDto
            {
                Protocol = 2,
                Epoch = "0123456789abcdef0123456789abcdef",
                Changes =
                [
                    new SyncChangeDto
                    {
                        Kind = SyncKinds.Task,
                        Key = Sample.TaskId.ToString("D"),
                        ServerRevision = 44,
                        Payload = JsonDocument.Parse(Sample.Payload(Sample.TaskId, revision: 6, title: "第二页")).RootElement.Clone(),
                        Cursor = "9",
                    },
                ],
                NextCursor = "9",
                HasMore = false,
            };

            var api = new FakeMosaicApi
            {
                Responder = (_, path, _) => path.Contains("cursor=7", StringComparison.Ordinal)
                    ? FakeMosaicApi.Ok(pageOne)
                    : FakeMosaicApi.Ok(pageTwo),
            };

            var result = await new IncrementalSyncService().RunAsync(api, projection, "token", CancellationToken.None);

            Assert.True(result.IsCompleted, result.ErrorCode);
            Assert.Equal(2, result.Applied);
            var stored = await projection.FindAsync(Sample.TaskId, CancellationToken.None);
            Assert.Equal("第二页", stored!.Title);
            Assert.Equal(44, stored.ServerRevision);
            Assert.Equal("9", projection.Cursor);
        }
    }

    [Fact]
    public async Task Pull_reports_needs_snapshot_when_the_server_asks_for_it()
    {
        var projection = await OpenAsync();
        await using (projection)
        {
            await projection.ReplaceAsync(
                [],
                new ProjectionBaseline("snapshot-1", 42, DateTimeOffset.UtcNow, "7", DateTimeOffset.UtcNow),
                CancellationToken.None);

            var details = Sample.Details("""{"requiresSnapshot":true}""");
            var api = new FakeMosaicApi
            {
                Responder = (_, _, _) => FakeMosaicApi.Failure<SyncChangePageDto>(400, WireErrorCodes.SyncInvalid, details),
            };

            var result = await new IncrementalSyncService().RunAsync(api, projection, "token", CancellationToken.None);

            Assert.Equal(PullOutcome.Protocol, result.Outcome);
        }
    }

    [Fact]
    public async Task Read_only_sync_never_uploads_a_queued_intent()
    {
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var queued = await projection.EnqueueIntentAsync(
                Sample.TaskId, TaskAction.Complete, "device-1", DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.True(queued.IsSuccess);
            Assert.Equal("pending", (await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None))!.State);

            var api = new FakeMosaicApi();
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var result = await coordinator.PullReadOnlyAsync(projection, "device-1", CancellationToken.None);

            Assert.Equal(SyncActionOutcome.Completed, result.Outcome);
            Assert.DoesNotContain(api.Requests, request => request.Path == "v1/sync/changes");
            // The legacy intent is discarded, not uploaded, and the snapshot is
            // now the only task source (the fixture server snapshot is empty).
            Assert.Null(await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None));
            Assert.Empty(await projection.ListForWidgetAsync(WidgetTaskGroup.All, 10, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Read_only_sync_applies_the_server_row_from_a_pull()
    {
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var api = new FakeMosaicApi();
            api.Responder = (method, path, _) => path switch
            {
                "v1/sync/capabilities" => FakeMosaicApi.Capabilities(),
                _ when method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal) =>
                    FakeMosaicApi.Ok(new SyncChangePageDto
                    {
                        Protocol = 2,
                        Epoch = "0123456789abcdef0123456789abcdef",
                        Changes =
                        [
                            new SyncChangeDto
                            {
                                Kind = SyncKinds.Task,
                                Key = Sample.TaskId.ToString("D"),
                                ServerRevision = 43,
                                Cursor = "43",
                                Payload = Sample.Details(Sample.Payload(Sample.TaskId, revision: 3, title: "服务端任务")),
                            },
                        ],
                        NextCursor = "43",
                        HasMore = false,
                    }),
                _ => throw new InvalidOperationException($"{method} {path}"),
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var result = await coordinator.PullReadOnlyAsync(projection, "device-1", CancellationToken.None);

            Assert.Equal(SyncActionOutcome.Completed, result.Outcome);
            var task = Assert.Single(await projection.ListForWidgetAsync(WidgetTaskGroup.All, 10, CancellationToken.None));
            Assert.Equal("服务端任务", task.Title);
        }
    }

    private Task<TaskProjection> OpenAsync()
    {
        var open = TaskProjection.OpenAsync(ProjectionIdentity.Create("https://mosaic.test/", "user-1"), _directory.Path, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(open.IsOpened, open.Detail);
        return Task.FromResult(open.Projection!);
    }
}