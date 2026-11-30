using System.Text.Json;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Tests;

public sealed class PersistenceV2Tests : IDisposable
{
    private const string Epoch = "0123456789abcdef0123456789abcdef";
    private readonly TempDirectory _directory = new();
    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Owner_databases_and_offline_intent_survive_reopen()
    {
        var first = await OpenAsync("one");
        var second = await OpenAsync("two");
        await SeedAsync(first, 4);
        var before = await first.FindAsync(Sample.TaskId, CancellationToken.None);
        Assert.NotNull(before!.BaseProofJson);
        Assert.NotNull(first.Baseline);
        var saved = await first.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.True(saved.Outcome == CommandOutcome.Queued, saved.Message);
        await SeedAsync(second, 4, Guid.Parse("99999999-9999-4999-8999-999999999999"));
        Assert.Equal(CommandOutcome.AlreadyApplied, (await first.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None)).Outcome);
        await first.DisposeAsync();
        await second.DisposeAsync();
        await using var reopened = await OpenAsync("one");
        var task = await reopened.FindAsync(Sample.TaskId, CancellationToken.None);
        Assert.True(task!.IsCompleted);
        var queue = Assert.Single(await reopened.ListCommandsAsync(CancellationToken.None));
        Assert.Equal("pending", queue.State);
        await using var other = await OpenAsync("two");
        Assert.Null(await other.FindAsync(Sample.TaskId, CancellationToken.None));
    }

    [Fact]
    public async Task Unsent_intents_merge_in_place_but_inflight_successor_keeps_body_and_key()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 3);
        await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Archive, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        var queue = Assert.Single(await projection.ListCommandsAsync(CancellationToken.None));
        var materialized = await projection.MaterializeNextAsync("device", CancellationToken.None);
        var operation = materialized.OperationId;
        await projection.MarkDispatchAsync(operation, CommandDispatchStage.Sent, CancellationToken.None);
        await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Archive, "device", DateTimeOffset.UtcNow.AddSeconds(1), CancellationToken.None);
        var after = await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None);
        Assert.Equal("unknown", after!.State);
        Assert.Equal(queue.IntentJson, after.IntentJson);
        Assert.Equal(operation, after.OperationId);
        Assert.NotNull(after.NextIntentJson);
        Assert.Equal(operation, materialized.OperationId);
        await projection.ConfirmCommandAsync(operation, materialized.RequestSha256, Epoch,
            [new AuthoritativeChange("task", Sample.TaskId.ToString(), 4, false, JsonDocument.Parse(queue.IntentJson).RootElement.Clone())], DateTimeOffset.UtcNow, CancellationToken.None);
        var successor = await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None);
        Assert.NotEqual(operation, successor!.OperationId);
        Assert.Equal("pending", successor.State);
        Assert.Equal(4, successor.BaseServerRevision);
    }

    [Fact]
    public async Task Crash_before_dispatch_returns_to_pending_with_the_same_key()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 3);
        await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        var materialized = await projection.MaterializeNextAsync("device", CancellationToken.None);
        await projection.RecoverInFlightAsync(CancellationToken.None);
        var queue = await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None);
        Assert.Equal("pending", queue!.State);
        Assert.Equal(materialized.OperationId, queue.OperationId);
        Assert.Equal(materialized.RequestSha256, queue.RequestSha256);
        Assert.Null(queue.NextIntentJson);

        // Once dispatch is recorded, the state is already Unknown; recovery must
        // not reset it or change the immutable request.
        await projection.MarkDispatchAsync(materialized.OperationId, CommandDispatchStage.Sent, CancellationToken.None);
        await projection.RecoverInFlightAsync(CancellationToken.None);
        queue = await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None);
        Assert.Equal("unknown", queue!.State);
        Assert.Equal(materialized.OperationId, queue.OperationId);
        Assert.Equal(materialized.RequestSha256, queue.RequestSha256);
    }

    [Fact]
    public async Task Capability_unsupported_keeps_unknown_and_pending_separate()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 3);
        await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        var materialized = await projection.MaterializeNextAsync("device", CancellationToken.None);
        await projection.MarkDispatchAsync(materialized.OperationId, CommandDispatchStage.Sent, CancellationToken.None);
        await projection.MarkCapabilityUnsupportedAsync("sync.capability_unsupported", CancellationToken.None);
        var queue = await projection.GetQueueAsync(Sample.TaskId, CancellationToken.None);
        Assert.Equal("unknown", queue!.State);
        Assert.Equal(materialized.OperationId, queue.OperationId);
        Assert.Equal(materialized.RequestSha256, queue.RequestSha256);
        var display = await projection.ReadDisplayAsync(CancellationToken.None);
        Assert.Equal("sync.capability_unsupported", display.BlockedError);
    }

    [Fact]
    public async Task Materialized_operation_id_is_random_128_bit_lowercase_hex()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 3);
        Assert.Equal(CommandOutcome.Queued,
            (await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None)).Outcome);
        var materialized = await projection.MaterializeNextAsync("device", CancellationToken.None);
        Assert.Equal(32, materialized.OperationId.Length);
        Assert.All(materialized.OperationId, character => Assert.True(character is >= '0' and <= '9' or >= 'a' and <= 'f'));
        Assert.Equal(materialized.OperationId, materialized.Request.ClientOperationId);
        Assert.Equal(materialized.Request.ClientOperationId, materialized.Request.IdempotencyKey);
    }

    [Fact]
    public async Task Stale_resurrection_and_cursor_or_epoch_regression_are_refused()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 5);
        await projection.ApplyAuthoritativeAsync(Epoch,
            [new AuthoritativeChange("task", Sample.TaskId.ToString(), 6, true, null)], "6", true, DateTimeOffset.UtcNow, CancellationToken.None);
        await projection.ApplyAuthoritativeAsync(Epoch,
            [new AuthoritativeChange("task", Sample.TaskId.ToString(), 5, false, JsonDocument.Parse(Sample.Payload(Sample.TaskId)).RootElement.Clone())], "7", true, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Null(await projection.FindAsync(Sample.TaskId, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => projection.ApplyAuthoritativeAsync(Epoch, [], "6", true, DateTimeOffset.UtcNow, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => projection.ApplyAuthoritativeAsync("fedcba9876543210fedcba9876543210", [], "8", true, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Theory]
    [InlineData(Epoch, true)]
    [InlineData("fedcba9876543210fedcba9876543210", false)]
    public async Task Snapshot_recovery_keeps_local_completion(string epoch, bool keepsOperation)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 5);
        var saved = await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, ct);
        Assert.Equal(CommandOutcome.Queued, saved.Outcome);
        var original = await projection.MaterializeNextAsync("device", ct);
        await projection.MarkDispatchAsync(original.OperationId, CommandDispatchStage.Sent, ct);
        var originalState = (await projection.GetQueueAsync(Sample.TaskId, ct))!.State;

        await SeedAsync(projection, 6, epoch: epoch, preserveIntents: true);

        Assert.True((await projection.FindAsync(Sample.TaskId, ct))!.IsCompleted);
        var queued = await projection.GetQueueAsync(Sample.TaskId, ct);
        Assert.NotNull(queued);
        if (keepsOperation)
        {
            Assert.Equal(original.OperationId, queued.OperationId);
            Assert.Equal(original.RequestSha256, queued.RequestSha256);
            Assert.Equal(originalState, queued.State);
        }
        else
        {
            Assert.NotEqual(original.OperationId, queued.OperationId);
            Assert.Equal("pending", queued.State);
            Assert.Equal(6, queued.BaseServerRevision);
        }
    }

    [Fact]
    public async Task Empty_attachment_changes_do_not_delete_metadata_and_incomplete_task_is_not_sent()
    {
        await using var projection = await OpenAsync("one");
        await SeedAsync(projection, 5, incompleteAttachments: true);
        var result = await projection.EnqueueIntentAsync(Sample.TaskId, TaskAction.Complete, "device", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(CommandOutcome.Queued, result.Outcome);
        var task = await projection.FindAsync(Sample.TaskId, CancellationToken.None);
        Assert.True(task!.IsCompleted);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => projection.MaterializeNextAsync("device", CancellationToken.None));
        Assert.Equal("sync.attachment_metadata_required", error.Message);
    }

    [Fact]
    public async Task Corrupt_original_is_quarantined_once_then_restoring_store_is_reusable()
    {
        var identity = ProjectionIdentity.Create("https://mosaic.test", "one");
        var path = Path.Combine(_directory.Path, TaskProjection.DirectoryName);
        Directory.CreateDirectory(path);
        await File.WriteAllBytesAsync(Path.Combine(path, identity.OwnerKey + ".db"), [1, 2, 3], TestContext.Current.CancellationToken);
        var failed = await TaskProjection.OpenAsync(identity, _directory.Path, CancellationToken.None);
        Assert.Equal(ProjectionOpenStatus.Corrupt, failed.Status);
        var restored = await TaskProjection.OpenAsync(identity, _directory.Path, CancellationToken.None);
        Assert.True(restored.IsOpened, restored.Detail);
        Assert.NotNull(restored.Projection);
        Assert.Empty(await restored.Projection.ListVisibleAsync(100, CancellationToken.None));
        var second = await TaskProjection.OpenAsync(identity, _directory.Path, CancellationToken.None);
        Assert.True(second.IsOpened);
        await second.Projection!.DisposeAsync();
        await restored.Projection.DisposeAsync();
    }

    private async Task<TaskProjection> OpenAsync(string user)
    {
        var open = await TaskProjection.OpenAsync(ProjectionIdentity.Create("https://mosaic.test", user), _directory.Path, CancellationToken.None);
        Assert.True(open.IsOpened, open.Detail);
        return open.Projection!;
    }

    private static async Task SeedAsync(TaskProjection projection, long revision, Guid? id = null, bool incompleteAttachments = false,
        string epoch = Epoch, bool preserveIntents = false)
    {
        var task = id ?? Sample.TaskId;
        var snapshot = new SnapshotV2Dto
        {
            Protocol = 2, Format = "mosaic-sync-snapshot-v2", SnapshotId = "0123456789abcdef0123456789abcdef",
            Sequence = revision, Epoch = epoch, Cursor = revision.ToString(), StartCursor = revision.ToString(), Floor = "0", SelfContained = true,
            CreatedAt = DateTimeOffset.UtcNow, Items = [new SnapshotItemDto
            {
                Kind = "task", Key = task.ToString(), Revision = revision, ServerRevision = revision,
                Payload = JsonDocument.Parse(Sample.Payload(task, includeIncompleteAttachments: incompleteAttachments)).RootElement.Clone(), Attachments = [],
            }],
        };
        snapshot = snapshot with { ContentSha256 = CanonicalJsonV2.SnapshotDigest(snapshot) };
        await projection.ReplaceSnapshotAsync(snapshot, DateTimeOffset.UtcNow, CancellationToken.None, preserveIntents);
    }
}
