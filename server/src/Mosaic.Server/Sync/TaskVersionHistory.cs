using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;

namespace Mosaic.Server.Sync;

internal static class TaskVersionHistory
{
    // N14：写入侧（RecordAsync 与 Retention 裁剪）已移除。读取侧 FindAsync 保留，
    // 让 N14 之前存档的既有历史行继续可读。

    internal static bool HasSameContent(JsonElement current, JsonElement submitted)
    {
        if (current.ValueKind != JsonValueKind.Object || submitted.ValueKind != JsonValueKind.Object)
            return JsonElement.DeepEquals(current, submitted);
        return JsonElement.DeepEquals(Content(current), Content(submitted));
    }

    private static JsonElement Content(JsonElement payload)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in payload.EnumerateObject())
        {
            if (field.Name is "revision" or "updatedAtUtc" or "attachmentCount" or "hasAttachments") continue;
            fields[field.Name] = field.Name switch
            {
                "id" => NormalizeId(field.Value),
                "createdAtUtc" or "completedAtUtc" or "archivedAtUtc" or "restoredAtUtc" => NormalizeDate(field.Value),
                "attachments" when field.Value.ValueKind == JsonValueKind.Array => JsonSerializer.SerializeToElement(
                    field.Value.EnumerateArray().Select(AttachmentContent)
                        .OrderBy(attachment => attachment.GetProperty("id").GetString(), StringComparer.Ordinal)),
                _ => field.Value,
            };
        }
        var nullValue = V2State.Parse(null);
        foreach (var date in new[] { "completedAtUtc", "archivedAtUtc", "restoredAtUtc" }) fields.TryAdd(date, nullValue);
        fields.TryAdd("attachments", JsonSerializer.SerializeToElement(Array.Empty<object>()));
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement AttachmentContent(JsonElement value)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name == "serverRevision") continue;
            fields[field.Name] = field.Name switch
            {
                "id" or "taskId" => NormalizeId(field.Value),
                "addedAtUtc" => NormalizeDate(field.Value),
                _ => field.Value,
            };
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement NormalizeId(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? JsonSerializer.SerializeToElement(id.ToString("D")) : value;

    private static JsonElement NormalizeDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? JsonSerializer.SerializeToElement(date.UtcDateTime) : value;

    internal static Task<CurrentItemDto?> FindAsync(SqliteConnection connection, SqliteTransaction? tx, string userId, string key, long version, CancellationToken token) =>
        connection.SingleAsync(tx, """
            SELECT server_revision,deleted,payload_json,attachments_json FROM sync_task_versions
            WHERE user_id=$user AND task_key=$key AND version=$version
            """, reader => new CurrentItemDto(V2Validation.TaskKind, key, reader.Long("server_revision"), reader.Flag("deleted"),
            V2State.Parse(reader.NullableStr("payload_json")),
            JsonSerializer.Deserialize<AttachmentRef[]>(reader.Str("attachments_json"), V2Json.Options) ?? [], version),
            token, ("$user", userId), ("$key", key), ("$version", version));
}
