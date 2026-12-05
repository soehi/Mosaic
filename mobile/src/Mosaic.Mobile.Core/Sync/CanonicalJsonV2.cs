using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Sync;

/// <summary>Frozen canonical JSON v2; no normalization, floating point or implicit properties.</summary>
public static class CanonicalJsonV2
{
    public static string Serialize(JsonElement element) => Serialize(element, false);
    public static string Serialize(ChangePushRequestDto request) => Serialize(ToDigestElement(request), false);
    public static string Sha256Hex(string canonicalUtf8) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUtf8)));
    public static string RequestDigest(ChangePushRequestDto request) => Sha256Hex(Serialize(request));

    public static string SnapshotDigest(SnapshotV2Dto snapshot)
    {
        using var material = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            format = "mosaic-sync-snapshot-v2",
            epoch = snapshot.Epoch,
            cursor = snapshot.Cursor,
            items = (snapshot.Items ?? throw new InvalidOperationException("snapshot.items"))
                .OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal),
        }, WireJson.Options));
        return Sha256Hex(Serialize(material.RootElement, false));
    }

    private static readonly JsonSerializerOptions RawJsonOptions = new(WireJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static JsonElement ToDigestElement(ChangePushRequestDto request)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            protocol = request.Protocol, deviceId = request.DeviceId, kind = request.Kind, key = request.Key,
            deleted = request.Deleted, baseServerRevision = request.BaseServerRevision, baseProof = request.BaseProof,
            clientRevision = request.ClientRevision, payload = request.Payload, attachments = request.Attachments,
        }, WireJson.Options));
        return document.RootElement.Clone();
    }

    private static string Serialize(JsonElement element, bool unused)
    {
        var builder = new StringBuilder();
        Write(builder, element);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var names = new HashSet<string>(StringComparer.Ordinal);
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (!names.Add(property.Name))
                    {
                        throw new InvalidOperationException("json.duplicate_member");
                    }

                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value);
                }
                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }
                    firstItem = false;
                    Write(builder, item);
                }
                builder.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;
            case JsonValueKind.Number:
                var raw = element.GetRawText();
                if (!decimal.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    || Math.Abs(number) > 9007199254740991m || number != decimal.Truncate(number))
                {
                    throw new InvalidOperationException("json.safe_integer_required");
                }
                builder.Append(raw);
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            case JsonValueKind.Null:
                builder.Append("null");
                break;
            default:
                throw new InvalidOperationException("json.invalid_value");
        }
    }

    /// <summary>
    /// Escapes one JSON string exactly as the server's <c>JsonCanonicalizer</c> does:
    /// the same <see cref="Utf8JsonWriter"/> + <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>
    /// pair, so request and snapshot digests stay byte-identical. Control characters
    /// below U+0020 use the <c>\b \t \n \f \r</c> short forms or uppercase <c>\u00XX</c>;
    /// text the encoder leaves alone (CJK, for example) stays raw, non-BMP scalars are
    /// written as uppercase surrogate pairs, and everything else the encoder escapes
    /// (DEL, C1, unassigned code points, U+2028/U+2029/U+FEFF) becomes uppercase <c>\uXXXX</c>.
    /// </summary>
    private static void WriteString(StringBuilder builder, string value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStringValue(value);
        }
        builder.Append(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
