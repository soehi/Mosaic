using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Tasks.Sqlite.Internal;

namespace Mosaic.Tasks.Sqlite;

public sealed class TasksSqliteModule(IDatabaseSession database) : IModuleActivation
{
    public static readonly ModuleManifest Definition = new("tasks-sqlite", [new("tasks.repository", 1), new("tasks.transfer", 1), new("tasks.attachments", 1), new("tasks.sync.store", 1)], []);
    public ModuleManifest Manifest => Definition;
    private readonly ITaskRepository _repository = new SqliteTaskRepository(database);
    private readonly ITaskTransferRepository _transfer = new SqliteTaskTransferRepository(database);
    private readonly ITaskAttachmentRepository _attachments = new SqliteTaskAttachmentRepository(database);
    private readonly SqliteTaskSyncRepository _sync = new(database);
    public ITaskRepository Repository => _repository;
    public ITaskTransferRepository TransferRepository => _transfer;
    public ITaskAttachmentRepository AttachmentRepository => _attachments;
    public ITaskSyncApi Sync => _sync;
    public ILocalSyncStore SyncStore => _sync;
    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        var migrations = new List<MigrationDefinition>();
        var assembly = typeof(TasksSqliteModule).Assembly;
        var index = 0;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Mosaic.Tasks.Sqlite.Migrations.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            migrations.Add(new(++index, await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)));
        }
        var result = await database.MigrateAsync(Definition.Id, migrations, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) throw new InvalidOperationException($"任务数据迁移失败：{result.Error!.Code} ({result.Error.CorrelationId})");
    }
    public Task StopAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
