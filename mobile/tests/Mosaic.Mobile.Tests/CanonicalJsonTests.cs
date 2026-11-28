using System.Text.Json;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Tests;

public sealed class CanonicalJsonTests
{
    [Fact]
    public void Frozen_complete_reconcile_request_digests_match()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../docs/fixtures/sync-v2/complete-reconcile-v2.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var fixture = document.RootElement;
        foreach (var command in fixture.GetProperty("derived").GetProperty("commands").EnumerateObject())
        {
            if (!command.Value.TryGetProperty("request", out var body))
            {
                continue;
            }
            var request = body.Deserialize<ChangePushRequestDto>(WireJson.Options)!;
            var expected = command.Value.GetProperty("requestSha256").GetString();
            var actual = CanonicalJsonV2.RequestDigest(request);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Ordinal_member_order_safe_integers_and_arrays_are_stable()
    {
        using var document = JsonDocument.Parse("{\"z\":9007199254740991,\"a\":\"值😀\",\"b\":[2,1]}");
        var value = CanonicalJsonV2.Serialize(document.RootElement);
        Assert.Equal("{\"a\":\"值😀\",\"b\":[2,1],\"z\":9007199254740991}", value);
    }

    [Fact]
    public void Legacy_and_unversioned_fields_never_enter_request_digest()
    {
        var command = new ChangePushRequestDto
        {
            Protocol = 2, DeviceId = "device", Kind = "task", Key = Sample.TaskId.ToString(),
            BaseServerRevision = 1, ClientRevision = 1,
            Payload = JsonDocument.Parse("{}").RootElement.Clone(), ClientOperationId = "op", IdempotencyKey = "op",
        };
        var canonical = CanonicalJsonV2.Serialize(command);
        Assert.DoesNotContain("clientOperationId", canonical, StringComparison.Ordinal);
        Assert.DoesNotContain("idempotencyKey", canonical, StringComparison.Ordinal);
        Assert.Contains("\"baseServerRevision\":1", canonical, StringComparison.Ordinal);
    }
}
