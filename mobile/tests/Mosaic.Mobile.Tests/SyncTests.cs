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

    [Fact]
    public async Task Receipt_404_returns_the_unknown_row_to_ready_and_resends_the_same_operation()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var queued = await projection.EnqueueIntentAsync(
                Sample.TaskId, TaskAction.Complete, "device-1", DateTimeOffset.UtcNow, null, ct);
            Assert.True(queued.IsSuccess);

            // Drive the queue to the lost-response terminal state the reconcile path sees.
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            await projection.MarkDispatchAsync(prepared.OperationId, CommandDispatchStage.Sent, ct);
            var unknown = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.Equal("unknown", unknown!.State);
            var originalJson = unknown.RequestJson;
            var originalSha = unknown.RequestSha256;
            var originalAttempts = unknown.AttemptCount;

            var commandPath = "v1/sync/commands/" + Uri.EscapeDataString(prepared.OperationId);
            var api = new FakeMosaicApi();
            api.Responder = (method, path, body) =>
            {
                if (path == "v1/sync/capabilities")
                {
                    return FakeMosaicApi.Capabilities();
                }

                if (method == "GET" && path == commandPath)
                {
                    return FakeMosaicApi.Failure<CommandLookupDto>(404, WireErrorCodes.SyncCommandNotFound);
                }

                if (method == "GET" && path.StartsWith("v1/sync/items/task/", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Failure<ItemLookupDto>(404, WireErrorCodes.SyncItemNotFound);
                }

                if (method == "POST" && path == "v1/sync/changes")
                {
                    return FakeMosaicApi.Applied((ChangePushRequestDto)body!);
                }

                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto
                    {
                        Protocol = 2,
                        Epoch = "0123456789abcdef0123456789abcdef",
                        Changes = [],
                        NextCursor = "7",
                        HasMore = false,
                    });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            // First run: the command receipt is 404, so the row is returned to ready
            // (same operation id, request and attempt count) and only the retry window
            // is rewritten. It is not parked as unknown forever.
            var first = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Queued, first.Outcome);
            Assert.Contains(api.Requests, request => request.Method == "GET" && request.Path == commandPath);
            var ready = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(ready);
            Assert.Equal("ready", ready!.State);
            Assert.Equal(prepared.OperationId, ready.OperationId);
            Assert.Equal(originalSha, ready.RequestSha256);
            Assert.Equal(originalJson, ready.RequestJson);
            Assert.Equal(originalAttempts, ready.AttemptCount);

            // Let the conservative backoff elapse, then the identical operation is re-sent.
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            var second = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Completed, second.Outcome);
            Assert.Null(await projection.GetQueueAsync(Sample.TaskId, ct));
            Assert.True((await projection.FindAsync(Sample.TaskId, ct))!.IsCompleted);

            var post = Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes");
            var pushed = (ChangePushRequestDto)post.Body!;
            Assert.Equal(prepared.OperationId, pushed.ClientOperationId);
            Assert.Equal(prepared.OperationId, pushed.IdempotencyKey);
        }
    }

    [Fact]
    public async Task Receipt_digest_mismatch_is_marked_conflict_instead_of_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var queued = await projection.EnqueueIntentAsync(
                Sample.TaskId, TaskAction.Complete, "device-1", DateTimeOffset.UtcNow, null, ct);
            Assert.True(queued.IsSuccess);
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            await projection.MarkDispatchAsync(prepared.OperationId, CommandDispatchStage.Sent, ct);

            var commandPath = "v1/sync/commands/" + Uri.EscapeDataString(prepared.OperationId);
            var api = new FakeMosaicApi();
            api.Responder = (method, path, _) =>
            {
                if (path == "v1/sync/capabilities")
                {
                    return FakeMosaicApi.Capabilities();
                }

                if (method == "GET" && path == commandPath)
                {
                    // A receipt exists for this operation but for a different request body.
                    return FakeMosaicApi.Ok(new CommandLookupDto
                    {
                        Found = true,
                        Epoch = "0123456789abcdef0123456789abcdef",
                        Receipt = new CommandReceiptDto
                        {
                            OperationId = prepared.OperationId,
                            RequestSha256 = new string('a', 64),
                            Outcome = "applied",
                            ServerRevision = 43,
                            Cursor = "43",
                            AckCursor = "43",
                        },
                    });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var result = await coordinator.SynchronizeAsync(projection, "device-1", ct);

            Assert.Equal(SyncActionOutcome.Conflict, result.Outcome);
            Assert.Equal("receipt_digest_mismatch", result.ErrorCode);
            var conflict = Assert.Single(await projection.ListConflictsAsync(ct));
            Assert.Equal("receipt_digest_mismatch", conflict.Reason);
            var queue = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.Equal("conflict", queue!.State);
            // A digest mismatch is decided from the command receipt alone, so the
            // item endpoint is never consulted on this path.
            Assert.DoesNotContain(api.Requests, request => request.Path.StartsWith("v1/sync/items/", StringComparison.Ordinal));
        }
    }

    private Task<TaskProjection> OpenAsync()
    {
        var open = TaskProjection.OpenAsync(ProjectionIdentity.Create("https://mosaic.test/", "user-1"), _directory.Path, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(open.IsOpened, open.Detail);
        return Task.FromResult(open.Projection!);
    }
}