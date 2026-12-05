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
        Assert.Equal("""{"a":"值\uD83D\uDE00","b":[2,1],"z":9007199254740991}""", value);
    }

    // Golden values below were produced by the server implementation
    // server/src/Mosaic.Server/Backups/JsonCanonicalizer.cs (Utf8JsonWriter +
    // UnsafeRelaxedJsonEscaping, .NET 10.0.9): the canonical text plus the
    // lowercase SHA-256 over its UTF-8 bytes. Raw string literals keep the
    // backslash-u escape text verbatim.
    public static TheoryData<string, string, string> ServerCanonicalGolden => new()
    {
        {
            """{"control":"\u000b\u000e\u000f\u001a\u001b\u001c\u001d\u001e\u001f","cjk":"中文任务","emoji":"😀🚀"}""",
            """{"cjk":"中文任务","control":"\u000B\u000E\u000F\u001A\u001B\u001C\u001D\u001E\u001F","emoji":"\uD83D\uDE00\uD83D\uDE80"}""",
            "3900c86decc7b0a0e33ffd0a1778fc94f64c551192883c25dd0c17c9ff9c2e78"
        },
        {
            """{"z":"\u001f","a":"\u000b","m":"中文😀"}""",
            """{"a":"\u000B","m":"中文\uD83D\uDE00","z":"\u001F"}""",
            "240c9e47e1a4c8313671a1a5be091967d82ca77438d73f6d58ed222032da660f"
        },
        {
            """{"title":"任务😀","notes":"中文笔记\u000b","tags":["🚀"]}""",
            """{"notes":"中文笔记\u000B","tags":["\uD83D\uDE80"],"title":"任务\uD83D\uDE00"}""",
            "f809ce8435f9620ca5a53181b138f681ebe8ca9cc0a458aa4e33229c6fb532bf"
        },
        {
            """{"del":"\u007f","c1":"\u0085","lineSep":"\u2028","bom":"\ufeff","replacement":"\ufffd"}""",
            """{"bom":"\uFEFF","c1":"\u0085","del":"\u007F","lineSep":"\u2028","replacement":"�"}""",
            "d5a1d869b4a229a4190b00e6597ca0474b33e89db8484709e3a54240145f668c"
        },
        {
            """{"v":"\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000a\u000b\u000c\u000d\u000e\u000f\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f"}""",
            """{"v":"\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\b\t\n\u000B\f\r\u000E\u000F\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F"}""",
            "5185f682642358a49e835c7f729f9dfe2c048af7061df046237effc0a218de20"
        },
    };

    [Theory]
    [MemberData(nameof(ServerCanonicalGolden))]
    public void Server_canonical_golden_control_characters_cjk_and_emoji(string json, string expectedCanonical, string expectedSha256)
    {
        using var document = JsonDocument.Parse(json);
        var canonical = CanonicalJsonV2.Serialize(document.RootElement);
        Assert.Equal(expectedCanonical, canonical);
        Assert.Equal(expectedSha256, CanonicalJsonV2.Sha256Hex(canonical));
    }

    [Fact]
    public void Control_character_escapes_never_use_lowercase_hex()
    {
        using var document = JsonDocument.Parse("""{"v":"\u000b\u000e\u000f\u001a\u001b\u001c\u001d\u001e\u001f"}""");
        var canonical = CanonicalJsonV2.Serialize(document.RootElement);
        Assert.Equal("""{"v":"\u000B\u000E\u000F\u001A\u001B\u001C\u001D\u001E\u001F"}""", canonical);
        Assert.DoesNotContain("\u000b", canonical, StringComparison.Ordinal);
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
