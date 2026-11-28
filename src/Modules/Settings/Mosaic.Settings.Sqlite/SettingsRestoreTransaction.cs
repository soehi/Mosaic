using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Storage.Contracts;

namespace Mosaic.Settings.Sqlite;

/// <summary>Settings commit participates in the caller's existing SQLite transaction.</summary>
public sealed class SettingsRestoreTransaction : ISettingsRestoreTransaction
{
    private SettingsRestoreOperation? _prepared;

    public Task<OperationResult<SettingsRestoreOperation>> PrepareAsync(SettingsRestoreOperation operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (string.IsNullOrWhiteSpace(operation.RestoreId) || operation.RestoreId.Length > 200 || operation.Values.Any(item => string.IsNullOrWhiteSpace(item.Key) || item.Value is null))
            return Task.FromResult(OperationResult<SettingsRestoreOperation>.Failure(new(ErrorCodes.ValidationFailed, "恢复标识和设置值必须有效。")));
        _prepared = new(operation.RestoreId, new Dictionary<string, object?>(operation.Values, StringComparer.Ordinal));
        return Task.FromResult(OperationResult<SettingsRestoreOperation>.Success(_prepared));
    }

    public OperationResult Commit(ITransactionSession transaction, SettingsRestoreOperation operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(transaction);
        if (_prepared is null || _prepared.RestoreId != operation.RestoreId || JsonSerializer.Serialize(_prepared.Values) != JsonSerializer.Serialize(operation.Values))
            return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复事务尚未准备或提交内容不同。"));
        var serialized = JsonSerializer.Serialize(operation.Values);
        try
        {
            var inserted = transaction.Execute(new("""
                INSERT INTO settings_restore(restore_id,values_json,committed_at)
                VALUES($restoreId,$values,strftime('%s','now'))
                ON CONFLICT(restore_id) DO NOTHING
                """, new Dictionary<string, object?> { ["restoreId"] = operation.RestoreId, ["values"] = serialized }));
            if (inserted == 0)
            {
                var previous = transaction.Query(new("SELECT values_json FROM settings_restore WHERE restore_id=$restoreId", new Dictionary<string, object?> { ["restoreId"] = operation.RestoreId }));
                if (previous.Count != 1 || previous[0].String("values_json") != serialized)
                    return OperationResult.Failure(new(ErrorCodes.Conflict, "相同恢复标识包含不同内容。"));
                return OperationResult.Success();
            }
            foreach (var (id, value) in operation.Values)
            {
                transaction.Execute(new("""
                    INSERT INTO settings(setting_id,value_json) VALUES($id,$value)
                    ON CONFLICT(setting_id) DO UPDATE SET value_json=excluded.value_json
                    """, new Dictionary<string, object?> { ["id"] = id, ["value"] = JsonSerializer.Serialize(value) }));
            }
            return OperationResult.Success();
        }
        catch (Exception)
        {
            // IDatabaseSession owns the transaction: propagate to roll back tasks, settings and
            // the recovery journal together. Returning success here would create a split restore.
            throw;
        }
    }

    public Task<OperationResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        _prepared = null;
        return Task.FromResult(OperationResult.Success());
    }
}
