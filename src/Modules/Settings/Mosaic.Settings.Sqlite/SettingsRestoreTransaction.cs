using System.Text.RegularExpressions;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Storage.Contracts;

namespace Mosaic.Settings.Sqlite;

/// <summary>
/// Validates a portable snapshot against the public settings definitions and commits only known,
/// normalized values inside the caller's existing SQLite transaction.
/// </summary>
public sealed class SettingsRestoreTransaction : ISettingsRestoreTransaction
{
    private SettingsRestoreOperation? _prepared;

    public async Task<OperationResult<SettingsRestoreOperation>> PrepareAsync(
        SettingsRestoreOperation operation,
        ISettingsApi settings,
        ISettingsRestoreValidator validator,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(settings);
        if (_prepared is { } previous && previous.RestoreId == operation.RestoreId &&
            Canonical(previous.Values) != Canonical(new Dictionary<string, object?>(operation.Values, StringComparer.Ordinal)))
            return Fail<SettingsRestoreOperation>(ErrorCodes.Conflict, "相同恢复标识不能重复准备不同内容。");
        if (!IsValidRestoreId(operation.RestoreId))
            return Fail<SettingsRestoreOperation>(ErrorCodes.ValidationFailed, "恢复标识必须由恢复编排发放（restore-<hex32>-v<数字>）。");

        var definitions = await settings.ListDefinitionsAsync(cancellationToken).ConfigureAwait(false);
        if (!definitions.IsSuccess) return OperationResult<SettingsRestoreOperation>.Failure(definitions.Error!);
        var byId = definitions.Value.Where(item => item.Persistence == SettingPersistence.UserSettings)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (byId.Count == 0) return Fail<SettingsRestoreOperation>(ErrorCodes.ValidationFailed, "没有可恢复的用户设置定义。");

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (id, value) in operation.Values)
        {
            if (string.IsNullOrWhiteSpace(id) || !byId.TryGetValue(id, out var definition))
                return Fail<SettingsRestoreOperation>(ErrorCodes.InvalidRequest, "恢复包含未知或不可移植的设置项。", id);
            if (value is null)
                return Fail<SettingsRestoreOperation>(ErrorCodes.ValidationFailed, "恢复设置值不能为空。", id);
            var normalized = Normalize(definition, value);
            if (normalized is null || !IsAssignable(definition, normalized))
                return Fail<SettingsRestoreOperation>(ErrorCodes.ValidationFailed, "恢复设置值不符合定义。", id);
            values[id] = normalized;
        }

        var baseline = await settings.GetValuesAsync(cancellationToken).ConfigureAwait(false);
        if (!baseline.IsSuccess) return OperationResult<SettingsRestoreOperation>.Failure(baseline.Error!);
        var effective = new Dictionary<string, object?>(baseline.Value, StringComparer.Ordinal);
        foreach (var (id, value) in values) effective[id] = value;
        var semantic = await validator.ValidateAsync(effective, cancellationToken).ConfigureAwait(false);
        if (!semantic.IsSuccess) return OperationResult<SettingsRestoreOperation>.Failure(semantic.Error!);
        _prepared = new(operation.RestoreId, values);
        return OperationResult<SettingsRestoreOperation>.Success(_prepared);
    }

    public OperationResult Commit(ITransactionSession transaction, SettingsRestoreOperation operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(transaction);
        if (_prepared is null || _prepared.RestoreId != operation.RestoreId || Canonical(_prepared.Values) != Canonical(operation.Values))
            return Failure(ErrorCodes.ValidationFailed, "恢复事务尚未准备或提交内容不同。");
        var serialized = Canonical(operation.Values);
        var inserted = transaction.Execute(new("""
            INSERT INTO settings_restore(restore_id,values_json,committed_at)
            VALUES($restoreId,$values,strftime('%s','now'))
            ON CONFLICT(restore_id) DO NOTHING
            """, new Dictionary<string, object?> { ["restoreId"] = operation.RestoreId, ["values"] = serialized }));
        if (inserted == 0)
        {
            var previous = transaction.Query(new("SELECT values_json FROM settings_restore WHERE restore_id=$restoreId", new Dictionary<string, object?> { ["restoreId"] = operation.RestoreId }));
            if (previous.Count != 1 || previous[0].String("values_json") != serialized)
                return Failure(ErrorCodes.Conflict, "相同恢复标识包含不同内容。");
            return OperationResult.Success();
        }
        foreach (var (id, value) in operation.Values)
        {
            var saved = transaction.Execute(new("""
                INSERT INTO settings(setting_id,value_json) VALUES($id,$value)
                ON CONFLICT(setting_id) DO UPDATE SET value_json=excluded.value_json
                """, new Dictionary<string, object?> { ["id"] = id, ["value"] = JsonSerializer.Serialize(value) }));
            if (saved != 1) throw new InvalidOperationException($"设置 {id} 未写入恢复事务。");
        }
        return OperationResult.Success();
    }

    public Task<OperationResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        _prepared = null;
        return Task.FromResult(OperationResult.Success());
    }

    private static object? Normalize(SettingDefinition definition, object value) => definition.Kind switch
    {
        SettingValueKind.Boolean => value is bool b ? b : value is string s && bool.TryParse(s, out var parsed) ? parsed : null,
        SettingValueKind.Integer => value is int i ? (long)i : value is long l ? l : value is string si && long.TryParse(si, out var parsedInt) ? parsedInt : null,
        SettingValueKind.Double => value is double d && double.IsFinite(d) ? d : value is string sd && double.TryParse(sd, out var parsedDouble) && double.IsFinite(parsedDouble) ? parsedDouble : null,
        SettingValueKind.Enum or SettingValueKind.String => value is string text ? text : null,
        SettingValueKind.ModuleList => value is string list ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : value is string[] source ? source : null,
        SettingValueKind.ProviderMap => value is IReadOnlyDictionary<string, string> map ? map : null,
        _ => null
    };

    private static bool IsAssignable(SettingDefinition definition, object value) => definition.Kind switch
    {
        SettingValueKind.Boolean => value is bool,
        SettingValueKind.Integer => value is long && (definition.Min is null || (long)value >= Convert.ToInt64(definition.Min)) &&
            (definition.Max is null || (long)value <= Convert.ToInt64(definition.Max)),
        SettingValueKind.Double => value is double && (definition.Min is null || (double)value >= Convert.ToDouble(definition.Min)) &&
            (definition.Max is null || (double)value <= Convert.ToDouble(definition.Max)),
        SettingValueKind.String => value is string text && text.EnumerateRunes().Count() <= 200,
        SettingValueKind.Enum => value is string text && definition.AllowedValues?.Contains(text, StringComparer.Ordinal) == true,
        SettingValueKind.ModuleList => value is string[],
        SettingValueKind.ProviderMap => value is IReadOnlyDictionary<string, string>,
        _ => false
    };

    private static bool IsValidRestoreId(string? id) =>
        id is not null && Regex.IsMatch(id,
            @"^(?:restore-[0-9a-f]{32}-v[0-9]{1,6}|[0-9a-f]{32})$", RegexOptions.CultureInvariant);

    private static string Canonical(IReadOnlyDictionary<string, object?> values) =>
        JsonSerializer.Serialize(values.OrderBy(item => item.Key, StringComparer.Ordinal).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal));

    private static OperationResult<T> Fail<T>(string code, string message, string? field = null) =>
        OperationResult<T>.Failure(Failure(code, message, field).Error!);
    private static OperationResult Failure(string code, string message, string? field = null) =>
        OperationResult.Failure(new(code, message, field));
}
