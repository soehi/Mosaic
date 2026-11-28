using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Backups;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Strict v2 schema and canonical digest. v1 fields never silently enter a v2 command.</summary>
public static class V2Validation
{
    public const int Protocol = 2;
    public const string TaskKind = "task";
    public const string SettingKind = "setting";
    private static readonly HashSet<string> CommandFields = new(StringComparer.Ordinal)
    {
        "operationId", "sourceOperation", "kind", "key", "payload", "deleted", "baseServerRevision",
        "clientRevision", "schemaVersion", "baseProof", "attachments",
    };

    public static string Digest(V2SyncCommand command)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(command, V2Json.Options));
        return Convert.ToHexString(SHA256.HashData(JsonCanonicalizer.Canonicalize(document.RootElement))).ToLowerInvariant();
    }

    public static void Validate(V2SyncCommand command)
    {
        if (command.OperationId is not { Length: >= 8 and <= 128 } || command.Kind is null || command.Key is null)
            throw new ApiException(400, "request.invalid", "同步命令格式无效。");
        if (!char.IsAsciiDigit(command.SchemaVersion?[0] ?? 'x')
            || !Version.TryParse(command.SchemaVersion, out var version) || version.Major != 2)
            throw new ApiException(400, "sync.protocol_unsupported", "只支持 syncProtocol=2。");
        if (command.BaseServerRevision is null or < 0 || command.ClientRevision is null or < 1)
            throw new ApiException(400, "request.invalid", "同步版本无效。");
        if (command.Kind is not (V2Validation.TaskKind or V2Validation.SettingKind)
            || command.Key.Length is < 1 or > 256 || !char.IsAsciiLetterOrDigit(command.Key[0]))
            throw new ApiException(400, "request.invalid", "同步项目标识无效。");
        foreach (var c in command.Key)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or ':'))
                throw new ApiException(400, "request.invalid", "同步项目标识无效。");
        var deleted = command.Deleted;
        if (deleted && (command.Payload.ValueKind != JsonValueKind.Null || (command.Attachments?.Count ?? 0) != 0))
            throw new ApiException(400, "request.invalid", "删除命令不能带 payload 或附件变更。");
        if (!deleted && command.Payload.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "request.invalid", "同步 payload 必须是对象。");
        if (command.Kind == V2Validation.TaskKind && command.Key != "task." + TaskId(command.Payload, command.Key, deleted))
            throw new ApiException(400, "request.invalid", "任务 key 与 payload.id 不一致。");
        if (command.Kind == V2Validation.SettingKind && !PortableSettings.IsAllowed(command.Key))
            throw new ApiException(400, "request.invalid", "该设置不允许同步。");
        if (command.Attachments is { Count: > 0 } && (command.Kind != V2Validation.TaskKind || deleted))
            throw new ApiException(400, "request.invalid", "只有非删除任务命令可以修改附件。");

        var fields = command.Payload.ValueKind == JsonValueKind.Object
            ? command.Payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (command.Kind == V2Validation.TaskKind && !deleted) ValidateTask(command.Key, fields);
        if (command.Kind == V2Validation.SettingKind && !deleted)
            Exact(fields, ["value"], "setting");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in command.Attachments ?? []) ValidateAttachment(change, command.Key, seen);
    }

    public static string TaskId(JsonElement payload, string key, bool deleted)
    {
        if (!deleted && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString()!.ToLowerInvariant();
        return key.StartsWith("task.", StringComparison.Ordinal) ? key[5..].ToLowerInvariant() : key;
    }

    private static void ValidateTask(string key, Dictionary<string, JsonElement> fields)
    {
        var required = new HashSet<string>(["id", "title", "notes", "isCompleted", "createdAtUtc", "updatedAtUtc", "revision", "completedAtUtc", "archivedAtUtc", "restoredAtUtc"], StringComparer.Ordinal);
        var allowed = new HashSet<string>(required) { "isArchived", "hasAttachments", "attachmentCount", "attachments" };
        if (!required.IsSubsetOf(fields.Keys) || fields.Keys.Any(k => !allowed.Contains(k)))
            throw new ApiException(400, "request.invalid", "任务 schema 不完整。");
        var id = TaskId(fields["id"], key, false);
        if (!Guid.TryParseExact(id, "D", out _) || key != "task." + id)
            throw new ApiException(400, "request.invalid", "任务 id 无效。");
        String(fields, "title", 200); String(fields, "notes", 10_000);
        Bool(fields, "isCompleted");
        var created = Date(fields, "createdAtUtc"); var updated = Date(fields, "updatedAtUtc");
        if (updated < created || Long(fields, "revision") < 1)
            throw new ApiException(400, "request.invalid", "任务时间或 revision 无效。");
        NullableDate(fields, "completedAtUtc"); NullableDate(fields, "archivedAtUtc"); NullableDate(fields, "restoredAtUtc");
        if (fields["isCompleted"].GetBoolean() && fields["completedAtUtc"].ValueKind == JsonValueKind.Null)
            throw new ApiException(400, "request.invalid", "完成任务需要 completedAtUtc。");
        if (fields.TryGetValue("attachments", out var attachments) && attachments.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "request.invalid", "任务 attachments 必须是数组。");
        if (fields.TryGetValue("isArchived", out var archived) && archived.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiException(400, "request.invalid", "isArchived 必须是布尔值。");
        if (fields.TryGetValue("attachmentCount", out var count) && (count.ValueKind != JsonValueKind.Number || Long(fields, "attachmentCount") < 0))
            throw new ApiException(400, "request.invalid", "attachmentCount 无效。");
    }

    private static void ValidateAttachment(V2AttachmentChange change, string taskKey, HashSet<string> seen)
    {
        if (change.Operation is not ("attach" or "detach") || !Guid.TryParseExact(change.Id, "D", out _)
            || !seen.Add(change.Id) || change.Sha256 is not { Length: 64 } || !change.Sha256.All(Uri.IsHexDigit))
            throw new ApiException(400, "request.invalid", "附件变更格式无效。");
        if (change.SizeBytes is null or < 0 || change.SizeBytes > 50 * 1024 * 1024)
            throw new ApiException(400, "request.invalid", "附件大小无效。");
        if (change.Operation == "attach")
        {
            if (change.FileName is not { Length: >= 1 and <= 260 } || change.FileName.Any(char.IsControl)
                || change.FileName.IndexOfAny(['/', '\\']) >= 0 || change.AddedAtUtc is null)
                throw new ApiException(400, "request.invalid", "附件元数据无效。");
        }
        else if (change.FileName is not null || change.AddedAtUtc is not null)
            throw new ApiException(400, "request.invalid", "detach 不能覆盖附件名称或添加时间。");
    }

    public static void NoUnknownFields(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => !CommandFields.Contains(p.Name)))
            throw new ApiException(400, "request.invalid", "同步命令含未知字段。");
    }

    public static string DeviceId(string? value) =>
        value is { Length: >= 8 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? value : throw new ApiException(400, "request.invalid", "deviceId 格式无效。");

    public static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static void Exact(Dictionary<string, JsonElement> fields, string[] required, string kind)
    {
        if (fields.Count != required.Length || required.Any(k => !fields.ContainsKey(k)))
            throw new ApiException(400, "request.invalid", $"{kind} payload schema 不完整。");
    }
    private static string String(Dictionary<string, JsonElement> fields, string name, int max)
    {
        if (fields[name].ValueKind != JsonValueKind.String || fields[name].GetString() is not { } value || value.EnumerateRunes().Count() > max)
            throw new ApiException(400, "request.invalid", $"{name} 必须是长度受限的字符串。");
        return value;
    }
    private static void Bool(Dictionary<string, JsonElement> fields, string name)
    {
        if (fields[name].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiException(400, "request.invalid", $"{name} 必须是布尔值。");
    }
    private static long Long(Dictionary<string, JsonElement> fields, string name)
    {
        if (fields[name].ValueKind != JsonValueKind.Number || !fields[name].TryGetInt64(out var value))
            throw new ApiException(400, "request.invalid", $"{name} 必须是整数。");
        return value;
    }
    private static DateTimeOffset Date(Dictionary<string, JsonElement> fields, string name) =>
        fields[name].ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(fields[name].GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var value)
            ? value.ToUniversalTime() : throw new ApiException(400, "request.invalid", $"{name} 时间无效。");
    private static void NullableDate(Dictionary<string, JsonElement> fields, string name)
    {
        if (fields[name].ValueKind != JsonValueKind.Null) Date(fields, name);
    }
}
