using Mosaic.Contracts;
using Mosaic.Storage.Sqlite;

namespace Mosaic.Desktop;

/// <summary>
/// Copies and verifies before changing configuration. The source is retained on every failure and
/// is removed only after the host journal confirms durable configuration.
/// </summary>
internal static class StartupStorageRelocation
{
    internal static async Task RunAsync(AppPaths paths, AppConfiguration configuration, HostSettingSource hostSettings)
    {
        var request = await SqliteStorageRelocation.ReadRequestAsync(paths.ConfigDirectory).ConfigureAwait(false);
        if (request is null) return;
        var location = hostSettings.GetValue("storage.location") as string ?? configuration.Storage.Location;
        var filename = hostSettings.GetValue("storage.filename") as string ?? configuration.Storage.Filename;
        var source = Path.Combine(
            location == HostSettingsCatalog.DefaultStorageLocation
                ? Path.Combine(paths.Root, "Data")
                : Path.TrimEndingDirectorySeparator(location),
            filename);
        var target = request.TargetDirectory;
        var targetPath = Path.Combine(target, filename);
        try
        {
            if (!File.Exists(source) && File.Exists(targetPath))
            {
                var adopted = await PersistAsync(hostSettings, target, filename).ConfigureAwait(false);
                SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, adopted.IsSuccess,
                    adopted.IsSuccess ? "已恢复上次完成的迁移。" : adopted.Error!.Message, targetPath);
                SqliteStorageRelocation.DeleteRequest(paths.ConfigDirectory);
                return;
            }
            var relocation = new SqliteStorageRelocation(source, paths.ConfigDirectory);
            OperationResult<Mosaic.Storage.Contracts.StorageRelocationPlan> plan;
            if (File.Exists(source) && File.Exists(targetPath))
            {
                var match = await SqliteStorageRelocation.MatchesSourceAsync(source, targetPath).ConfigureAwait(false);
                plan = match.IsSuccess
                    ? OperationResult<Mosaic.Storage.Contracts.StorageRelocationPlan>.Success(new(
                        source, target, targetPath, new FileInfo(source).Length, request.KeepSource))
                    : OperationResult<Mosaic.Storage.Contracts.StorageRelocationPlan>.Failure(
                        new(ErrorCodes.Conflict, "目标已有不同数据库，不能自动覆盖。"));
            }
            else
            {
                plan = await relocation.PlanAsync(request).ConfigureAwait(false);
            }
            if (!plan.IsSuccess)
            {
                SqliteStorageRelocation.DeleteRequest(paths.ConfigDirectory);
                SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, false, plan.Error!.Message, source);
                return;
            }
            await SqliteStorageRelocation.RecordPhaseAsync(paths.ConfigDirectory, target, request.KeepSource, "executing").ConfigureAwait(false);
            var result = await SqliteStorageRelocation.ExecuteAsync(plan.Value).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                if (result.Error?.Code is ErrorCodes.Conflict or ErrorCodes.InvalidRequest)
                    SqliteStorageRelocation.DeleteRequest(paths.ConfigDirectory);
                SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, false, result.Error?.Message ?? "迁移失败，旧位置仍有效。", source);
                return;
            }
            await SqliteStorageRelocation.RecordPhaseAsync(paths.ConfigDirectory, target, request.KeepSource, "copied").ConfigureAwait(false);
            var persisted = await PersistAsync(hostSettings, target, Path.GetFileName(source)).ConfigureAwait(false);
            if (!persisted.IsSuccess)
            {
                SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, false, "新数据库位置尚未持久化，继续使用旧位置：" + persisted.Error?.Message, source);
                return;
            }
            await SqliteStorageRelocation.RecordPhaseAsync(paths.ConfigDirectory, target, request.KeepSource, "configuration-persisted").ConfigureAwait(false);
            var completed = SqliteStorageRelocation.CompleteSourceRemovalAsync(source, plan.Value.TargetDatabasePath, targetWasPersisted: true, request.KeepSource);
            if (!completed.IsSuccess)
            {
                SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, false, completed.Error?.Message ?? "迁移验证失败，旧位置仍保留。", source);
                return;
            }
            SqliteStorageRelocation.DeleteRequest(paths.ConfigDirectory);
            SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, true,
                request.KeepSource ? "数据库已复制到新位置，原数据库已保留。" : "数据库已迁移，旧数据库已在新位置验证后清理。", plan.Value.TargetDatabasePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SqliteStorageRelocation.WriteResult(paths.ConfigDirectory, false, "迁移未完成，旧位置仍有效：" + exception.Message, source);
        }
    }

    private static Task<OperationResult> PersistAsync(HostSettingSource hostSettings, string directory, string filename) =>
        hostSettings.PersistAsync(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["storage.location"] = directory,
            ["storage.filename"] = filename
        });
}
