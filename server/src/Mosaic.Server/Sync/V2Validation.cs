using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mosaic.Server.Backups;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Strict flat v2 schema and canonical digest; unknown fields are rejected.</summary>
public static class V2Validation
{
    public const string TaskKind = "task";
    public const string SettingKind = "setting";
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "protocol", "deviceId", "kind", "key", "payload", "deleted", "baseServerRevision",
        "clientRevision", "clientOperationId", "idempotencyKey", "baseProof", "attachments",
    };

    public static string Digest(V2SyncCommand command)
    {
        var canonical = new Dictionary<string, object?>
        {
            ["protocol"] = 2,
            ["deviceId"] = command.DeviceId,
            ["kind"] = command.Kind,
            ["key"] = command.Key,
            ["deleted"] = command.Deleted,
            ["baseServerRevision"] = command.BaseServerRevision,
            ["baseProof"] = command.BaseProof is null ? null
                : command.BaseProof.SourceOperation is not null
                    ? new Dictionary<string, object?> { ["sourceOperation"] = command.BaseProof.SourceOperation }
                    : new Dictionary<string, object?> { ["snapshotId"] = command.BaseProof.SnapshotId, ["itemServerRevision"] = command.BaseProof.ItemServerRevision },
            ["clientRevision"] = command.ClientRevision,
            ["payload"] = command.Payload,
            ["attachments"] = command.Attachments ?? [],
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(canonical, V2Json.Options));
        return Convert.ToHexString(SHA256.HashData(JsonCanonicalizer.Canonicalize(document.RootElement))).ToLowerInvariant();
    }

    public static V2SyncCommand Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => !AllowedFields.Contains(p.Name)))
            throw new ApiException(400, "sync.invalid", "同步命令含未知字段。", new { field = "request", reason = "unknown_field" });
        RejectDuplicates(body);
        RejectUnknownNested(body);
        V2SyncCommand command;
        try { command = body.Deserialize<V2SyncCommand>(V2Json.Options) ?? throw new ApiException(400, "sync.invalid", "同步命令无效。"); }
        catch (JsonException) { throw new ApiException(400, "sync.invalid", "同步命令字段类型无效。"); }
        Validate(command);
        return command.Kind == TaskKind
            ? command with { Key = TaskId(command.Payload, command.Key!, command.Deleted) }
            : command;
    }

    public static void Validate(V2SyncCommand command)
    {
        if (command.Protocol != 2) throw new ApiException(409, "sync.protocol_required", "需要 syncProtocol=2。");
        var device = DeviceId(command.DeviceId);
        var operation = OperationId(command.ClientOperationId, "clientOperationId");
        var idem = OperationId(command.IdempotencyKey, "idempotencyKey");
        _ = operation; _ = idem;
        if (command.BaseServerRevision is < 0 or null || command.ClientRevision is < 0 or null
            || command.BaseServerRevision > 4513599490395263L || command.ClientRevision > 4513599490395263L)
            throw Invalid("baseServerRevision", "版本号无效。");
        if (command.Kind is not (TaskKind or SettingKind) || command.Key is null || command.Key.Length is < 1 or > 256
            || !char.IsAsciiLetterOrDigit(command.Key[0]))
            throw Invalid("key", "项目标识无效。");
        foreach (var c in command.Key)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or ':'))
                throw Invalid("key", "项目标识无效。");
        ValidateProof(command.BaseProof);
        if (command.Deleted && command.Payload.ValueKind != JsonValueKind.Null)
            throw Invalid("payload", "删除命令 payload 必须为 null。");
        if (!command.Deleted && command.Payload.ValueKind != JsonValueKind.Object)
            throw Invalid("payload", "payload 必须是对象。");

        if (command.Kind == TaskKind)
        {
            var taskId = TaskId(command.Payload, command.Key, command.Deleted);
            if (!Guid.TryParseExact(taskId, "D", out _)
                || (command.Key != taskId && command.Key != "task." + taskId))
                throw Invalid("key", "key 与 payload.id 不一致。");
            if (!command.Deleted) ValidateTask(command.Payload);
        }
        else if (!command.Deleted)
        {
            var fields = Fields(command.Payload);
            if (fields.Count != 1 || !fields.ContainsKey("value"))
                throw Invalid("payload", "setting payload 必须为 {value}。");
            if (!PortableSettings.IsAllowed(command.Key)) throw Invalid("key", "设置键不在白名单。");
        }
        ValidateAttachments(command);
    }

    private static void ValidateProof(V2BaseProof? proof)
    {
        if (proof is null) return;
        var hasSnapshot = proof.SnapshotId is not null || proof.ItemServerRevision is not null;
        var hasSource = proof.SourceOperation is not null;
        if (hasSnapshot == hasSource) throw Invalid("baseProof", "来源证明必须且只能是一种形状。");
        if (hasSnapshot)
        {
            if (proof.SnapshotId is not { Length: 32 } || !proof.SnapshotId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || proof.ItemServerRevision is null or < 1)
                throw Invalid("baseProof", "快照来源证明无效。");
        }
        else
        {
            var id = OperationId(proof.SourceOperation, "baseProof.sourceOperation");
            if (!Guid.TryParseExact(id, "N", out _)) throw Invalid("baseProof", "命令来源证明无效。");
        }
    }

    private static void ValidateTask(JsonElement payload)
    {
        var required = new HashSet<string>(["id", "title", "notes", "isCompleted", "createdAtUtc", "updatedAtUtc", "revision", "completedAtUtc", "archivedAtUtc", "restoredAtUtc", "attachments"], StringComparer.Ordinal);
        var allowed = new HashSet<string>(required) { "attachmentCount", "hasAttachments" };
        var fields = Fields(payload);
        if (!required.IsSubsetOf(fields.Keys)) throw Invalid("payload", "任务缺少必填字段。");
        String(fields, "title", 200); String(fields, "notes", 20_000); Bool(fields, "isCompleted");
        var created = Date(fields, "createdAtUtc"); var updated = Date(fields, "updatedAtUtc");
        if (updated < created || Long(fields, "revision") < 1) throw Invalid("revision", "任务时间或版本无效。");
        NullableDate(fields, "completedAtUtc"); NullableDate(fields, "archivedAtUtc"); NullableDate(fields, "restoredAtUtc");
        if (fields["isCompleted"].GetBoolean() != (fields["completedAtUtc"].ValueKind != JsonValueKind.Null)) throw Invalid("completedAtUtc", "完成状态与时间不一致。");
        if (fields["archivedAtUtc"].ValueKind == JsonValueKind.Null && fields["restoredAtUtc"].ValueKind != JsonValueKind.Null)
            throw Invalid("restoredAtUtc", "恢复时间要求归档时间存在。");
        if (fields["attachments"].ValueKind != JsonValueKind.Array) throw Invalid("attachments", "附件清单必须是数组。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (fields["attachments"].GetArrayLength() > 10) throw Invalid("attachments", "每任务附件超过 10 个。");
        foreach (var item in fields["attachments"].EnumerateArray())
        {
            var a = Fields(item);
            if (!Guid.TryParse(a["id"].GetString(), out var attachmentGuid)) throw Invalid("attachments", "附件 id 无效或重复。");
            var id = attachmentGuid.ToString("N");
            if (!seen.Add(id)) throw Invalid("attachments", "附件 id 无效或重复。");
            if (!Guid.TryParse(a["taskId"].GetString(), out var attachmentTask) ||
                !Guid.TryParse(TaskId(payload, "task." + id, false), out var payloadTask) ||
                attachmentTask != payloadTask)
                throw Invalid("attachments", "附件 taskId 不匹配。");
            String(a, "fileName", 260);
            if (a["fileName"].GetString()!.IndexOfAny(['/', '\\']) >= 0) throw Invalid("attachments", "文件名不能包含路径分隔符。");
            if (a["sizeBytes"].ValueKind != JsonValueKind.Number || Long(a, "sizeBytes") < 0) throw Invalid("attachments", "附件大小无效。");
            var sha = a["sha256"].GetString();
            if (sha is not { Length: 64 } || !sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw Invalid("attachments", "附件 hash 必须为小写 hex。");
            Date(a, "addedAtUtc");
        }
        if (fields.Keys.Any(k => !allowed.Contains(k))) { /* unknown payload extensions are retained */ }
    }

    private static void ValidateAttachments(V2SyncCommand command)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in command.Attachments ?? [])
        {
            if (!Guid.TryParse(change.Id, out var changeGuid)) throw Invalid("attachments", "附件变更无效。");
            var id = changeGuid.ToString("N");
            if (!seen.Add(id) || change.BaseServerRevision is null or < 0)
                throw Invalid("attachments", "附件变更无效。");
            if (change.Payload.ValueKind == JsonValueKind.Null)
            {
                if (!change.Deleted.HasValue || !change.Deleted.Value) throw Invalid("attachments", "删除附件必须设置 deleted=true。");
            }
            else
            {
                if (change.Payload.ValueKind != JsonValueKind.Object || change.Deleted == true) throw Invalid("attachments", "附件 payload 无效。");
                var fields = Fields(change.Payload);
                String(fields, "fileName", 260);
                if (!Uri.IsHexDigit(fields["sha256"].GetString()?[0] ?? 'x')) throw Invalid("attachments", "附件 hash 无效。");
            }
        }
    }

    public static string TaskId(JsonElement payload, string key, bool deleted)
    {
        if (!deleted && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString()!.ToLowerInvariant();
        return key.StartsWith("task.", StringComparison.Ordinal) ? key[5..].ToLowerInvariant() : key;
    }
    public static string DeviceId(string? value) =>
        value is { Length: >= 8 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? value : throw Invalid("deviceId", "deviceId 格式无效。");
    public static string OperationId(string? value, string field) =>
        value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? value : throw Invalid(field, "operationId 必须是小写 128-bit hex。");
    public static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void RejectUnknownNested(JsonElement body)
    {
        if (body.TryGetProperty("baseProof", out var proof) && proof.ValueKind == JsonValueKind.Object)
        {
            var allowed = new HashSet<string>(["snapshotId", "itemServerRevision", "sourceOperation"], StringComparer.Ordinal);
            if (proof.EnumerateObject().Any(p => !allowed.Contains(p.Name)))
                throw new ApiException(400, "sync.invalid", "baseProof 含未知字段。");
        }
        if (body.TryGetProperty("attachments", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                if (change.ValueKind != JsonValueKind.Object) throw new ApiException(400, "sync.invalid", "附件变更必须是对象。");
                var allowed = new HashSet<string>(["id", "baseServerRevision", "deleted", "payload"], StringComparer.Ordinal);
                if (change.EnumerateObject().Any(p => !allowed.Contains(p.Name)))
                    throw new ApiException(400, "sync.invalid", "附件变更含未知字段。");
            }
        }
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new ApiException(400, "sync.invalid", "请求包含重复字段。");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) RejectDuplicates(child);
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element) => element.ValueKind == JsonValueKind.Object
        ? element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal)
        : [];
    private static ApiException Invalid(string field, string reason) =>
        new(400, "sync.invalid", reason, new { itemKey = field, field, reason });
    private static string String(Dictionary<string, JsonElement> fields, string name, int max)
    {
        if (fields[name].ValueKind != JsonValueKind.String || fields[name].GetString() is not { } value || value.EnumerateRunes().Count() > max)
            throw Invalid(name, "字符串无效。");
        return value;
    }
    private static void Bool(Dictionary<string, JsonElement> fields, string name)
    {
        if (fields[name].ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid(name, "必须是布尔值。");
    }
    private static long Long(Dictionary<string, JsonElement> fields, string name) =>
        fields[name].ValueKind == JsonValueKind.Number && fields[name].TryGetInt64(out var value) ? value : throw Invalid(name, "必须是整数。");
    private static DateTimeOffset Date(Dictionary<string, JsonElement> fields, string name) =>
        fields[name].ValueKind == JsonValueKind.String && DateTimeOffset.TryParseExact(fields[name].GetString(), "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value.ToUniversalTime() : throw Invalid(name, "UTC 时间格式无效。");
    private static void NullableDate(Dictionary<string, JsonElement> fields, string name)
    {
        if (fields[name].ValueKind != JsonValueKind.Null) Date(fields, name);
    }
}
