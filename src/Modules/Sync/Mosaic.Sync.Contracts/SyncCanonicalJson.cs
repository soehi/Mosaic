using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mosaic.Sync.Contracts;

/// <summary>Canonical bytes shared with the server. No payload mutation or non-ASCII escaping.</summary>
public static class SyncCanonicalJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    public static string Hash(SyncCommand command)
    {
        var canonical = new Dictionary<string, object?>
        {
            ["protocol"] = command.Protocol, ["deviceId"] = command.DeviceId, ["kind"] = command.Kind,
            ["key"] = command.Key, ["deleted"] = command.Deleted, ["baseServerRevision"] = command.BaseServerRevision,
            ["baseProof"] = command.BaseProof, ["clientRevision"] = command.ClientRevision,
            ["payload"] = command.Payload, ["attachments"] = command.Attachments,
        };
        var json = JsonSerializer.Serialize(canonical, Options);
        using var doc = JsonDocument.Parse(json);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Canonicalize(doc.RootElement))).ToLowerInvariant();
    }
    public static byte[] Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) Write(element, writer);
        return stream.ToArray();
    }
    private static void Write(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                { writer.WritePropertyName(property.Name); Write(property.Value, writer); }
                writer.WriteEndObject(); break;
            case JsonValueKind.Array:
                writer.WriteStartArray(); foreach (var value in element.EnumerateArray()) Write(value, writer); writer.WriteEndArray(); break;
            case JsonValueKind.String: writer.WriteStringValue(element.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(element.GetRawText(), true); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
        }
    }
}
