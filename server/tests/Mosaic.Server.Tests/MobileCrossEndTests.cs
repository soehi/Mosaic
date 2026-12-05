using System.Text.Json;
using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;

namespace Mosaic.Server.Tests;

/// <summary>
/// Uses the real phone core against the real Kestrel host. The phone bootstraps
/// from the desktop snapshot, survives a reopen with its durable completion
/// intent, pushes it through the v2 command endpoint, and the desktop pull then
/// observes the completed task.
/// </summary>
public sealed class MobileCrossEndTests
{
    [Fact]
    public async Task Phone_completion_reaches_the_server_and_desktop_pull()
    {
        await using var server = await TestServerHost.StartAsync();
        var registration = await server.RegisterAsync("mobile-cross-end@example.com", "ValidPass123!");
        var token = registration.Session.GetProperty("accessToken").GetString()!;
        var userId = registration.Session.GetProperty("user").GetProperty("id").GetString()!;
        var id = Guid.NewGuid();
        var key = id.ToString("D");
        var payload = new
        {
            id = id.ToString(),
            title = "跨端任务",
            notes = "",
            isCompleted = false,
            createdAtUtc = "2026-01-01T00:00:00Z",
            updatedAtUtc = "2026-01-01T00:00:00Z",
            revision = 1L,
            completedAtUtc = (string?)null,
            archivedAtUtc = (string?)null,
            restoredAtUtc = (string?)null,
            attachmentCount = 0,
            attachments = Array.Empty<object>(),
        };
        var create = new
        {
            protocol = 2,
            deviceId = "desktop-a",
            kind = "task",
            key,
            payload,
            deleted = false,
            baseServerRevision = 0,
            clientRevision = 1L,
            clientOperationId = "00000000000040008000000000000041",
            idempotencyKey = "00000000000040008000000000000041",
            baseProof = (object?)null,
            attachments = Array.Empty<object>(),
        };
        Assert.True((await server.PostAsync("/v1/sync/changes", create, token)).IsSuccessStatusCode);
        Assert.True((await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token)).IsSuccessStatusCode);

        var directory = Path.Combine(Path.GetTempPath(), "mosaic-cross-end-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var origin = server.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);
            var identity = ProjectionIdentity.Create(origin, userId);
            using var api = new HttpMosaicApi(server.Client.BaseAddress!);
            var transport = new MosaicSyncTransport(api, new TokenSource(token));
            var coordinator = new SyncCoordinator(transport);

            var firstOpen = await TaskProjection.OpenAsync(identity, directory, CancellationToken.None);
            Assert.True(firstOpen.IsOpened, firstOpen.Detail);
            var first = firstOpen.Projection!;
            var bootstrap = await coordinator.PullReadOnlyAsync(first, "mobile-m", CancellationToken.None);
            Assert.True(bootstrap.Outcome == SyncActionOutcome.Completed,
                $"bootstrap={bootstrap.Outcome} error={bootstrap.ErrorCode}");
            var before = await first.FindAsync(id, CancellationToken.None);
            Assert.NotNull(before);
            Assert.False(before!.IsCompleted);
            Assert.True(before.ServerRevision > 0);

            var queued = await first.EnqueueIntentAsync(id, TaskAction.Complete, "mobile-m", DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.True(queued.Outcome is CommandOutcome.Queued or CommandOutcome.Applied, queued.Message);
            await first.DisposeAsync();

            var reopened = await TaskProjection.OpenAsync(identity, directory, CancellationToken.None);
            Assert.True(reopened.IsOpened, reopened.Detail);
            var second = reopened.Projection!;
            try
            {
                var queuedCommands = await second.ListCommandsAsync(CancellationToken.None);
                Assert.Single(queuedCommands);
                var sent = await coordinator.SynchronizeAsync(second, "mobile-m", CancellationToken.None);
                Assert.Equal(SyncActionOutcome.Completed, sent.Outcome);
                Assert.True(sent.Confirmed >= 1, $"queued={queuedCommands.Count} applied={sent.Applied} code={sent.ErrorCode}");
                var after = await second.FindAsync(id, CancellationToken.None);
                Assert.NotNull(after);
                Assert.True(after!.IsCompleted, $"queued={queuedCommands.Count} applied={sent.Applied} code={sent.ErrorCode}");
                Assert.Empty(await second.ListCommandsAsync(CancellationToken.None));

                var item = await server.GetAsync($"/v1/sync/items/task/{Uri.EscapeDataString(key)}", token);
                Assert.True(item.IsSuccessStatusCode);
                using var itemBody = JsonDocument.Parse(await item.Content.ReadAsStringAsync());
                Assert.True(itemBody.RootElement.GetProperty("item").GetProperty("payload").GetProperty("isCompleted").GetBoolean());

                // The Windows sync reads /v1/sync/pull with its device id, cursor
                // and epoch. Assert that exact route, not only the legacy feed.
                var desktopPull = await server.GetAsync(
                    $"/v1/sync/pull?deviceId=desktop-a&cursor=0&epoch={Uri.EscapeDataString(second.Epoch!)}&limit=200", token);
                Assert.True(desktopPull.IsSuccessStatusCode);
                using var pullBody = JsonDocument.Parse(await desktopPull.Content.ReadAsStringAsync());
                Assert.Contains(pullBody.RootElement.GetProperty("changes").EnumerateArray(), change =>
                    change.GetProperty("kind").GetString() == "task"
                    && change.GetProperty("key").GetString() == key
                    && change.GetProperty("payload").GetProperty("isCompleted").GetBoolean());
            }
            finally
            {
                await second.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class TokenSource(string token) : IAccessTokenSource
    {
        public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(token);
        public Task InvalidateAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
