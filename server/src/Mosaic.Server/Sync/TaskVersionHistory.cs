using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;

namespace Mosaic.Server.Sync;

internal static class TaskVersionHistory
{
    internal const int Retention = 4;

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

    internal static async Task RecordAsync(SqliteConnection connection, SqliteTransaction tx, string userId, CurrentItemDto item, CancellationToken token)
    {
        if (item.TaskVersion is not { } version) return;
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_task_versions(user_id,task_key,version,server_revision,deleted,payload_json,attachments_json)
            VALUES($user,$key,$version,$revision,$deleted,$payload,$attachments);
            DELETE FROM sync_task_versions WHERE user_id=$user AND task_key=$key AND version <= $prune;
            """, token, ("$user", userId), ("$key", item.Key), ("$version", version), ("$revision", item.ServerRevision),
            ("$deleted", item.Deleted ? 1 : 0), ("$payload", item.Payload?.GetRawText()),
            ("$attachments", JsonSerializer.Serialize(item.Attachments.Where(attachment => !attachment.Deleted), V2Json.Options)),
            ("$prune", version - Retention)).ConfigureAwait(false);
    }

    internal static Task<CurrentItemDto?> FindAsync(SqliteConnection connection, SqliteTransaction? tx, string userId, string key, long version, CancellationToken token) =>
        connection.SingleAsync(tx, """
            SELECT server_revision,deleted,payload_json,attachments_json FROM sync_task_versions
            WHERE user_id=$user AND task_key=$key AND version=$version
            """, reader => new CurrentItemDto(V2Validation.TaskKind, key, reader.Long("server_revision"), reader.Flag("deleted"),
            V2State.Parse(reader.NullableStr("payload_json")),
            JsonSerializer.Deserialize<AttachmentRef[]>(reader.Str("attachments_json"), V2Json.Options) ?? [], version),
            token, ("$user", userId), ("$key", key), ("$version", version));
}
