using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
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

    [Fact]
    public async Task Blocked_fresh_snapshot_row_is_retried_after_a_successful_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var now = DateTimeOffset.UtcNow;
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device-1", now, null, ct)).IsSuccess);
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Archive, "device-1", now, null, ct)).IsSuccess);

            // A newer authoritative row (rev 50) lands before the late receipt (rev 45), so the
            // confirmation cannot build the successor on the receipt's base and parks it blocked.
            await projection.ApplyAuthoritativeAsync(
                projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 50, Sample.Payload(Sample.TaskId, revision: 10, title: "服务端较新")))],
                "50", advanceCursor: true, now, ct);
            await projection.ConfirmCommandAsync(
                prepared.OperationId, prepared.RequestSha256, projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 45, Sample.Payload(Sample.TaskId, revision: 8, title: "迟到的回执")))],
                now, ct);

            var blocked = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(blocked);
            Assert.Equal("blocked", blocked!.State);
            Assert.Equal("sync.fresh_snapshot_required", blocked.LastErrorCode);
            Assert.Equal(0, blocked.BaseServerRevision);
            Assert.Equal("archive", blocked.IntentKind);

            // A successful snapshot (new epoch) rebuilds the base; the successor retries by itself.
            var snapshotEpoch = "abcdefabcdefabcdefabcdefabcdef01";
            var snapshot = SnapshotAt(snapshotEpoch, "50", Sample.TaskId, 50,
                Sample.Payload(Sample.TaskId, revision: 10, title: "服务端任务"));
            var api = new FakeMosaicApi();
            api.Responder = (method, path, body) =>
            {
                if (method == "GET" && path == "v1/sync/capabilities") return Caps(snapshotEpoch);
                if (method == "POST" && path == "v1/sync/snapshots") return FakeMosaicApi.Ok(snapshot);
                if (method == "GET" && path.StartsWith("v1/sync/snapshots/", StringComparison.Ordinal)) return FakeMosaicApi.Ok(snapshot);
                if (method == "POST" && path == "v1/sync/changes") return AppliedAt((ChangePushRequestDto)body!, snapshotEpoch);
                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto { Protocol = 2, Epoch = snapshotEpoch, Changes = [], NextCursor = "999", HasMore = false });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var run = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Completed, run.Outcome);
            Assert.Null(await projection.GetQueueAsync(Sample.TaskId, ct));
            Assert.True((await projection.FindAsync(Sample.TaskId, ct))!.IsArchived);

            var pushed = (ChangePushRequestDto)Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes").Body!;
            Assert.Equal(50, pushed.BaseServerRevision);
            Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/snapshots");
        }
    }

    [Fact]
    public async Task Blocked_row_that_keeps_failing_stays_visible_and_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var now = DateTimeOffset.UtcNow;
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device-1", now, null, ct)).IsSuccess);
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Archive, "device-1", now, null, ct)).IsSuccess);
            await projection.ApplyAuthoritativeAsync(
                projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 50, Sample.Payload(Sample.TaskId, revision: 10, title: "服务端较新")))],
                "50", advanceCursor: true, now, ct);
            await projection.ConfirmCommandAsync(
                prepared.OperationId, prepared.RequestSha256, projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 45, Sample.Payload(Sample.TaskId, revision: 8)))], now, ct);
            Assert.Equal("blocked", (await projection.GetQueueAsync(Sample.TaskId, ct))!.State);

            var snapshotEpoch = "abcdefabcdefabcdefabcdefabcdef01";
            var snapshot = SnapshotAt(snapshotEpoch, "50", Sample.TaskId, 50,
                Sample.Payload(Sample.TaskId, revision: 10, title: "服务端任务"));
            var api = new FakeMosaicApi();
            api.Responder = (method, path, body) =>
            {
                if (method == "GET" && path == "v1/sync/capabilities") return Caps(snapshotEpoch);
                if (method == "POST" && path == "v1/sync/snapshots") return FakeMosaicApi.Ok(snapshot);
                if (method == "GET" && path.StartsWith("v1/sync/snapshots/", StringComparison.Ordinal)) return FakeMosaicApi.Ok(snapshot);
                if (method == "POST" && path == "v1/sync/changes") return FakeMosaicApi.Failure<ChangePushResponseDto>(400, "sync.task_locked");
                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto { Protocol = 2, Epoch = snapshotEpoch, Changes = [], NextCursor = "999", HasMore = false });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            // The snapshot revives the row into a retry, which the server rejects again.
            var first = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Rejected, first.Outcome);
            var blocked = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(blocked);
            Assert.Equal("blocked", blocked!.State);
            Assert.Equal("sync.task_locked", blocked.LastErrorCode);
            Assert.Contains(await projection.ListCommandsAsync(ct), entry => entry.State == "blocked");

            // A later sync with no fresh snapshot neither drops the row nor spins a re-push.
            var second = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Completed, second.Outcome);
            var still = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(still);
            Assert.Equal("blocked", still!.State);
            Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes");
        }
    }

    [Fact]
    public async Task Blocked_uncomplete_intent_revives_with_its_original_direction()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId, isCompleted: true,
                completedAt: DateTimeOffset.Parse("2026-11-25T01:02:03Z", CultureInfo.InvariantCulture)))]);
        await using (projection)
        {
            var now = DateTimeOffset.UtcNow;
            // Toggle back to open, then tap again while the first write is in flight.
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.ToggleComplete, "device-1", now, false, ct)).IsSuccess);
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.ToggleComplete, "device-1", now, false, ct)).IsSuccess);

            await projection.ApplyAuthoritativeAsync(
                projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 50, Sample.Payload(Sample.TaskId, revision: 10, title: "服务端较新", isCompleted: true)))],
                "50", advanceCursor: true, now, ct);
            await projection.ConfirmCommandAsync(
                prepared.OperationId, prepared.RequestSha256, projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 45, Sample.Payload(Sample.TaskId, revision: 8, isCompleted: false)))],
                now, ct);

            var blocked = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(blocked);
            Assert.Equal("blocked", blocked!.State);
            Assert.Equal("sync.fresh_snapshot_required", blocked.LastErrorCode);
            Assert.Equal("complete", blocked.IntentKind);
            Assert.False(TaskPayload.IsCompleted(blocked.IntentJson));

            // The fresh snapshot still reports completed=true; reviving by kind alone would
            // read that as "complete" and drop the open direction stored in the payload.
            var snapshotEpoch = "abcdefabcdefabcdefabcdefabcdef01";
            var snapshot = SnapshotAt(snapshotEpoch, "50", Sample.TaskId, 50,
                Sample.Payload(Sample.TaskId, revision: 10, title: "服务端任务", isCompleted: true));
            var api = new FakeMosaicApi();
            api.Responder = (method, path, body) =>
            {
                if (method == "GET" && path == "v1/sync/capabilities") return Caps(snapshotEpoch);
                if (method == "POST" && path == "v1/sync/snapshots") return FakeMosaicApi.Ok(snapshot);
                if (method == "GET" && path.StartsWith("v1/sync/snapshots/", StringComparison.Ordinal)) return FakeMosaicApi.Ok(snapshot);
                if (method == "POST" && path == "v1/sync/changes") return AppliedAt((ChangePushRequestDto)body!, snapshotEpoch);
                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto { Protocol = 2, Epoch = snapshotEpoch, Changes = [], NextCursor = "999", HasMore = false });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var run = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Completed, run.Outcome);
            Assert.Null(await projection.GetQueueAsync(Sample.TaskId, ct));
            Assert.False((await projection.FindAsync(Sample.TaskId, ct))!.IsCompleted);

            var pushed = (ChangePushRequestDto)Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes").Body!;
            Assert.Equal(50, pushed.BaseServerRevision);
            Assert.False(pushed.Payload!.Value.GetProperty("isCompleted").GetBoolean());
        }
    }

    [Fact]
    public async Task Epoch_change_snapshot_keeps_a_server_rejected_blocked_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var projection = Sample.SeededProjection(
            _directory.Path,
            ProjectionIdentity.Create("https://mosaic.test/", "user-1"),
            [Sample.Task(Sample.TaskId, Sample.Payload(Sample.TaskId))]);
        await using (projection)
        {
            var now = DateTimeOffset.UtcNow;
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device-1", now, null, ct)).IsSuccess);
            var prepared = await projection.MaterializeNextAsync("device-1", ct);
            Assert.True((await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Archive, "device-1", now, null, ct)).IsSuccess);
            await projection.ApplyAuthoritativeAsync(
                projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 50, Sample.Payload(Sample.TaskId, revision: 10, title: "服务端较新")))],
                "50", advanceCursor: true, now, ct);
            await projection.ConfirmCommandAsync(
                prepared.OperationId, prepared.RequestSha256, projection.Epoch!,
                [AuthoritativeChange.From(Change(Sample.TaskId, 45, Sample.Payload(Sample.TaskId, revision: 8)))], now, ct);
            Assert.Equal("blocked", (await projection.GetQueueAsync(Sample.TaskId, ct))!.State);

            var snapshotEpoch = "abcdefabcdefabcdefabcdefabcdef01";
            var snapshot = SnapshotAt(snapshotEpoch, "50", Sample.TaskId, 50,
                Sample.Payload(Sample.TaskId, revision: 10, title: "服务端任务"));
            var api = new FakeMosaicApi();
            api.Responder = (method, path, body) =>
            {
                if (method == "GET" && path == "v1/sync/capabilities") return Caps(snapshotEpoch);
                if (method == "POST" && path == "v1/sync/snapshots") return FakeMosaicApi.Ok(snapshot);
                if (method == "GET" && path.StartsWith("v1/sync/snapshots/", StringComparison.Ordinal)) return FakeMosaicApi.Ok(snapshot);
                if (method == "POST" && path == "v1/sync/changes") return FakeMosaicApi.Failure<ChangePushResponseDto>(400, "sync.task_locked");
                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto { Protocol = 2, Epoch = snapshotEpoch, Changes = [], NextCursor = "999", HasMore = false });
                }

                throw new InvalidOperationException($"{method} {path}");
            };
            var coordinator = new SyncCoordinator(new MosaicSyncTransport(api, new RecordingTokenSource()));

            var first = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Rejected, first.Outcome);
            var rejected = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.Equal("sync.task_locked", rejected!.LastErrorCode);
            Assert.Single(await projection.ListCommandsAsync(ct));
            Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes");

            // A later epoch change takes another full snapshot. That snapshot cannot rebuild a
            // server rejection, so the block must stay visible and counted instead of vanishing.
            var nextEpoch = "abcdefabcdefabcdefabcdefabcdef02";
            var nextSnapshot = SnapshotAt(nextEpoch, "60", Sample.TaskId, 60,
                Sample.Payload(Sample.TaskId, revision: 20, title: "新 epoch 服务端任务"));
            api.Responder = (method, path, body) =>
            {
                if (method == "GET" && path == "v1/sync/capabilities") return Caps(nextEpoch);
                if (method == "POST" && path == "v1/sync/snapshots") return FakeMosaicApi.Ok(nextSnapshot);
                if (method == "GET" && path.StartsWith("v1/sync/snapshots/", StringComparison.Ordinal)) return FakeMosaicApi.Ok(nextSnapshot);
                if (method == "GET" && path.StartsWith("v1/sync/pull", StringComparison.Ordinal))
                {
                    return FakeMosaicApi.Ok(new SyncChangePageDto { Protocol = 2, Epoch = nextEpoch, Changes = [], NextCursor = "999", HasMore = false });
                }

                throw new InvalidOperationException($"{method} {path}");
            };

            var second = await coordinator.SynchronizeAsync(projection, "device-1", ct);
            Assert.Equal(SyncActionOutcome.Completed, second.Outcome);
            var still = await projection.GetQueueAsync(Sample.TaskId, ct);
            Assert.NotNull(still);
            Assert.Equal("blocked", still!.State);
            Assert.Equal("sync.task_locked", still.LastErrorCode);
            var visible = Assert.Single(await projection.ListCommandsAsync(ct));
            Assert.Equal("blocked", visible.State);
            Assert.Single(api.Requests, request => request.Method == "POST" && request.Path == "v1/sync/changes");
        }
    }

    private static SyncChangeDto Change(Guid id, long revision, string payload) => new()
    {
        Kind = SyncKinds.Task,
        Key = id.ToString("D"),
        ServerRevision = revision,
        Deleted = false,
        Payload = Sample.Details(payload),
        Cursor = revision.ToString(),
    };

    private static SnapshotV2Dto SnapshotAt(string epoch, string cursor, Guid taskId, long serverRevision, string payload)
    {
        var item = new SnapshotItemDto
        {
            Kind = SyncKinds.Task,
            Key = taskId.ToString("D"),
            ServerRevision = serverRevision,
            Revision = serverRevision,
            Deleted = false,
            Payload = Sample.Details(payload),
            Attachments = [],
        };
        var snapshot = new SnapshotV2Dto
        {
            Protocol = 2,
            Format = "mosaic-sync-snapshot-v2",
            SnapshotId = "00000000000000000000000000000002",
            Sequence = serverRevision,
            Epoch = epoch,
            Floor = "0",
            Cursor = cursor,
            StartCursor = cursor,
            SelfContained = true,
            Items = [item],
        };
        return snapshot with { ContentSha256 = CanonicalJsonV2.SnapshotDigest(snapshot) };
    }

    private static object Caps(string epoch) => FakeMosaicApi.Ok(new SyncCapabilitiesDto
    {
        Protocol = 2, MinClientProtocol = 2, Epoch = epoch, MigrationState = "ready", Features = ["commands", "reconcile"],
    });

    private static object AppliedAt(ChangePushRequestDto request, string epoch) =>
        FakeMosaicApi.Ok(FakeMosaicApi.Applied(request).Value! with { Epoch = epoch });

    private Task<TaskProjection> OpenAsync()
    {
        var open = TaskProjection.OpenAsync(ProjectionIdentity.Create("https://mosaic.test/", "user-1"), _directory.Path, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(open.IsOpened, open.Detail);
        return Task.FromResult(open.Projection!);
    }
}

public sealed class SyncStreamTests
{
    private static readonly Uri ServerUri = new("https://mosaic.test/");

    [Fact]
    public void Change_decision_requires_another_device_and_a_newer_position()
    {
        var local = new SyncStreamLocalState("epoch-1", "7");

        Assert.False(SyncStreamClient.ChangeRequiresSync(local, "epoch-1", 8, "device-1", "device-1"));
        Assert.False(SyncStreamClient.ChangeRequiresSync(local, "epoch-1", 7, "device-2", "device-1"));
        Assert.False(SyncStreamClient.ChangeRequiresSync(local, "epoch-1", 6, "device-2", "device-1"));
        Assert.True(SyncStreamClient.ChangeRequiresSync(local, "epoch-1", 8, "device-2", "device-1"));
        Assert.True(SyncStreamClient.ChangeRequiresSync(local, "epoch-2", 7, "device-2", "device-1"));
        Assert.True(SyncStreamClient.ChangeRequiresSync(null, "epoch-1", 1, "device-2", "device-1"));
        Assert.True(SyncStreamClient.ChangeRequiresSync(
            new SyncStreamLocalState("epoch-1", "not-a-cursor"), "epoch-1", 1, "device-2", "device-1"));
    }

    [Fact]
    public void Frames_parse_every_contract_field_and_ignore_unknown_types()
    {
        var hello = Assert.IsType<SyncStreamHello>(SyncStreamClient.ParseFrame(
            """{"type":"hello","protocol":1,"epoch":"e","cursor":12,"features":["stream","x"],"serverVersion":"0.1.10"}"""));
        Assert.Equal(1, hello.Protocol);
        Assert.Equal("e", hello.Epoch);
        Assert.Equal(12, hello.Cursor);
        Assert.Equal(["stream", "x"], hello.Features);
        Assert.Equal("0.1.10", hello.ServerVersion);

        var change = Assert.IsType<SyncStreamChange>(SyncStreamClient.ParseFrame(
            """{"type":"change","epoch":"e","cursor":"13","keys":["task/1"],"originDeviceId":"d2","at":"2026-12-05T00:00:00Z"}"""));
        Assert.Equal(13, change.Cursor);
        Assert.Equal(["task/1"], change.Keys);
        Assert.Equal("d2", change.OriginDeviceId);

        Assert.Equal("x", Assert.IsType<SyncStreamPing>(SyncStreamClient.ParseFrame(
            """{"type":"ping","at":"x"}""")).At);
        Assert.Equal("sync.stream_unknown_message", Assert.IsType<SyncStreamError>(SyncStreamClient.ParseFrame(
            """{"type":"error","code":"sync.stream_unknown_message"}""")).Code);
        Assert.Null(SyncStreamClient.ParseFrame("""{"type":"future"}"""));
        Assert.Null(SyncStreamClient.ParseFrame("not json"));
    }

    [Fact]
    public void Stream_uri_upgrades_https_and_appends_the_contract_path()
    {
        Assert.Equal("wss://mosaic.test/v1/sync/stream", SyncStreamClient.StreamUri(new Uri("https://mosaic.test/")).ToString());
        Assert.Equal("wss://mosaic.test/prefix/v1/sync/stream", SyncStreamClient.StreamUri(new Uri("https://mosaic.test/prefix/")).ToString());
        Assert.Equal("ws://127.0.0.1:5000/v1/sync/stream", SyncStreamClient.StreamUri(new Uri("http://127.0.0.1:5000/")).ToString());
    }

    [Fact]
    public void Backoff_is_one_two_four_up_to_thirty_with_twenty_percent_jitter()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), SyncStreamClient.BackoffDelay(0, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(2), SyncStreamClient.BackoffDelay(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(4), SyncStreamClient.BackoffDelay(2, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(8), SyncStreamClient.BackoffDelay(3, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(16), SyncStreamClient.BackoffDelay(4, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30), SyncStreamClient.BackoffDelay(5, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30), SyncStreamClient.BackoffDelay(20, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(0.8), SyncStreamClient.BackoffDelay(0, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.2), SyncStreamClient.BackoffDelay(0, 1));
    }

    [Fact]
    public async Task Undeclared_stream_never_opens_a_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport();
        var delays = new DelayScript();
        var client = BuildClient(
            transport, delays, _ => Task.CompletedTask,
            enabled: _ => Task.FromResult<bool?>(false));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(10));

        await client.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(0, transport.ConnectCount);
        Assert.Empty(delays.Delays);
    }

    [Fact]
    public async Task Hello_requests_an_immediate_full_sync_and_ping_is_answered()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport();
        var socket = new ScriptedSocket();
        transport.Session(socket);
        var delays = new DelayScript();
        var sync = new SyncCounter();
        var client = BuildClient(transport, delays, sync.SyncAsync, local: _ =>
            Task.FromResult<SyncStreamLocalState?>(new SyncStreamLocalState("epoch-1", "7")));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(15));

        var run = client.RunAsync(stop.Token);
        await transport.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        socket.Push(HelloFrame(1, "epoch-1", 1));
        await sync.WaitEnteredAsync(1, ct);
        socket.Push("""{"type":"ping","at":"2026-12-05T00:00:00Z"}""");
        await socket.WaitSentAsync(SyncStreamClient.PongFrame, ct);

        // The debounce gate was never released, so only an immediate hello run could enter.
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), delays.Delays);
        Assert.Equal(1, sync.Runs);

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task Changes_from_another_device_debounce_coalesce_and_replay_after_an_in_flight_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport();
        var socket = new ScriptedSocket();
        transport.Session(socket);
        var delays = new DelayScript();
        var sync = new SyncCounter();
        var client = BuildClient(transport, delays, sync.SyncAsync, local: _ =>
            Task.FromResult<SyncStreamLocalState?>(new SyncStreamLocalState("epoch-1", "7")));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(15));

        var run = client.RunAsync(stop.Token);
        await transport.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Two notifications inside the debounce window must coalesce into one run.
        socket.Push(ChangeFrame("epoch-1", 8, "device-2"));
        await delays.DebounceStarted.WaitAsync(TimeSpan.FromSeconds(5), ct);
        socket.Push(ChangeFrame("epoch-1", 9, "device-2"));
        await socket.WaitReceivedAsync(2, ct);
        delays.ReleaseDebounce();
        await sync.WaitEnteredAsync(1, ct);

        // A notification while the run is in flight marks it dirty: exactly one follow-up.
        socket.Push(ChangeFrame("epoch-1", 10, "device-2"));
        await socket.WaitReceivedAsync(3, ct);
        sync.Release();
        await sync.WaitEnteredAsync(2, ct);
        Assert.Equal(2, sync.Runs);

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, sync.Runs);
    }

    [Fact]
    public async Task Reconnect_backoff_is_one_two_four_seconds_then_stops_on_4002()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport()
            .Failure()
            .Failure()
            .Failure()
            .Session(new ScriptedSocket().ClosingWith(4002));
        var delays = new DelayScript();
        var client = BuildClient(transport, delays, _ => Task.CompletedTask);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(10));

        await client.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(4, transport.ConnectCount);
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delays.Delays);
    }

    [Fact]
    public async Task Token_invalid_refreshes_once_then_stops_on_the_second_4001()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new ScriptedTransport()
            .Session(new ScriptedSocket().ClosingWith(4001))
            .Session(new ScriptedSocket().ClosingWith(4001));
        var delays = new DelayScript();
        var refreshes = 0;
        var client = BuildClient(
            transport,
            delays,
            _ => Task.CompletedTask,
            access: (forceRefresh, _) =>
            {
                if (forceRefresh)
                {
                    Interlocked.Increment(ref refreshes);
                }

                return Task.FromResult(new SyncStreamAccess(true, "token-1"));
            });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(10));

        await client.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(2, transport.ConnectCount);
        Assert.Equal(1, refreshes);
        Assert.Single(delays.Delays);
    }

    private static SyncStreamClient BuildClient(
        ScriptedTransport transport,
        DelayScript delays,
        Func<CancellationToken, Task> sync,
        Func<CancellationToken, Task<bool?>>? enabled = null,
        Func<bool, CancellationToken, Task<SyncStreamAccess>>? access = null,
        Func<CancellationToken, Task<SyncStreamLocalState?>>? local = null) =>
        new(
            ServerUri,
            "device-1",
            enabled ?? (_ => Task.FromResult<bool?>(true)),
            access ?? ((_, _) => Task.FromResult(new SyncStreamAccess(true, "token-1"))),
            local ?? (_ => Task.FromResult<SyncStreamLocalState?>(null)),
            sync,
            transport,
            SyncStreamClient.DefaultDebounce,
            delays.Delay,
            () => 0.5);

    private static string HelloFrame(int protocol, string epoch, long cursor) =>
        $$"""{"type":"hello","protocol":{{protocol}},"epoch":"{{epoch}}","cursor":{{cursor}},"features":["stream"],"serverVersion":"0.1.10"}""";

    private static string ChangeFrame(string epoch, long cursor, string originDeviceId) =>
        $$"""{"type":"change","epoch":"{{epoch}}","cursor":{{cursor}},"keys":["task/{{cursor}}"],"originDeviceId":"{{originDeviceId}}","at":"2026-12-05T00:00:00Z"}""";

    private sealed class DelayScript
    {
        private readonly TaskCompletionSource _debounceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _debounceGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<TimeSpan> Delays { get; } = [];

        public Task DebounceStarted => _debounceStarted.Task;

        public void ReleaseDebounce() => _debounceGate.TrySetResult();

        public Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            lock (Delays)
            {
                Delays.Add(delay);
            }

            if (delay == SyncStreamClient.DefaultDebounce)
            {
                _debounceStarted.TrySetResult();
                return _debounceGate.Task.WaitAsync(cancellationToken);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class SyncCounter
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _release = new(0);
        private readonly List<(int Target, TaskCompletionSource Completion)> _entered = [];
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public async Task SyncAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            lock (_gate)
            {
                for (var i = _entered.Count - 1; i >= 0; i--)
                {
                    if (_entered[i].Target <= _runs)
                    {
                        _entered[i].Completion.TrySetResult();
                        _entered.RemoveAt(i);
                    }
                }
            }

            await _release.WaitAsync(cancellationToken);
        }

        public Task WaitEnteredAsync(int count, CancellationToken cancellationToken)
        {
            TaskCompletionSource completion;
            lock (_gate)
            {
                if (_runs >= count)
                {
                    return Task.CompletedTask;
                }

                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _entered.Add((count, completion));
            }

            return completion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }

        public void Release() => _release.Release();
    }

    private sealed class ScriptedTransport : ISyncStreamTransport
    {
        private readonly object _gate = new();
        private readonly Queue<Func<ScriptedSocket>> _script = new();
        private int _connectCount;

        public int ConnectCount => Volatile.Read(ref _connectCount);

        public List<Uri> Uris { get; } = [];

        public List<string> Tokens { get; } = [];

        public TaskCompletionSource<ScriptedSocket> Connected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScriptedTransport Session(ScriptedSocket socket)
        {
            lock (_gate)
            {
                _script.Enqueue(() => socket);
            }

            return this;
        }

        public ScriptedTransport Failure()
        {
            lock (_gate)
            {
                _script.Enqueue(() => throw new IOException("connection refused"));
            }

            return this;
        }

        public Task<ISyncStreamSocket> ConnectAsync(Uri uri, string accessToken, CancellationToken cancellationToken)
        {
            Func<ScriptedSocket> next;
            lock (_gate)
            {
                Interlocked.Increment(ref _connectCount);
                Uris.Add(uri);
                Tokens.Add(accessToken);
                next = _script.Count > 0
                    ? _script.Dequeue()
                    : throw new IOException("connection refused");
            }

            var socket = next();
            Connected.TrySetResult(socket);
            return Task.FromResult<ISyncStreamSocket>(socket);
        }
    }

    private sealed class ScriptedSocket : ISyncStreamSocket
    {
        private readonly Channel<SyncStreamReceive> _frames = Channel.CreateUnbounded<SyncStreamReceive>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly object _frameGate = new();
        private readonly List<(int Target, TaskCompletionSource Completion)> _frameWaiters = [];
        private int _receivedCount;
        private readonly SemaphoreSlim _sent = new(0);
        private readonly List<string> _sentText = [];

        public ScriptedSocket ClosingWith(int code)
        {
            PushClose(code);
            return this;
        }

        public void Push(string text) =>
            Assert.True(_frames.Writer.TryWrite(new SyncStreamReceive(text, null, null)));

        public void PushClose(int code) =>
            Assert.True(_frames.Writer.TryWrite(new SyncStreamReceive(null, code, "test close")));

        public async Task<SyncStreamReceive> ReceiveAsync(CancellationToken cancellationToken)
        {
            var frame = await _frames.Reader.ReadAsync(cancellationToken);
            lock (_frameGate)
            {
                _receivedCount++;
                for (var i = _frameWaiters.Count - 1; i >= 0; i--)
                {
                    if (_frameWaiters[i].Target <= _receivedCount)
                    {
                        _frameWaiters[i].Completion.TrySetResult();
                        _frameWaiters.RemoveAt(i);
                    }
                }
            }

            return frame;
        }

        public Task WaitReceivedAsync(int count, CancellationToken cancellationToken)
        {
            TaskCompletionSource completion;
            lock (_frameGate)
            {
                if (_receivedCount >= count)
                {
                    return Task.CompletedTask;
                }

                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _frameWaiters.Add((count, completion));
            }

            return completion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }

        public Task SendAsync(string text, CancellationToken cancellationToken)
        {
            lock (_sentText)
            {
                _sentText.Add(text);
            }

            _sent.Release();
            return Task.CompletedTask;
        }

        public async Task WaitSentAsync(string text, CancellationToken cancellationToken)
        {
            while (true)
            {
                lock (_sentText)
                {
                    if (_sentText.Contains(text))
                    {
                        return;
                    }
                }

                Assert.True(await _sent.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            }
        }

        public Task CloseAsync(int code, string reason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _frames.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}