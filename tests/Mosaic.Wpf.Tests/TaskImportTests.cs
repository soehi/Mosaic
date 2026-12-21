using System.Windows.Threading;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class TaskImportTests
{
    [Fact]
    public Task Import_files_split_creates_tasks_from_markdown_headings() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var path = await TempAsync("# 项目\n\n## 任务一\n内容一\n\n## 任务二\n内容二\n");
        try
        {
            var api = new Api();
            await using var model = Model(api);
            await model.InitializeAsync();

            var imported = await model.ImportFilesAsync([path], TaskImportMode.Split);

            Assert.Equal(2, imported);
            Assert.Equal(["任务一", "任务二"], api.Created.Select(request => request.Title).ToArray());
            Assert.Equal("内容一", api.Created[0].Notes);
            Assert.Equal("内容二", api.Created[1].Notes);
            Assert.Contains("已导入 2 条任务", model.Message);
            Assert.Equal(2, model.Items.Count);
        }
        finally { File.Delete(path); }
    });

    [Fact]
    public Task Import_files_merge_creates_single_task_named_by_document_title() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var path = await TempAsync("# 季度复盘\n\n第一段\n\n## 小节\n细节\n");
        try
        {
            var api = new Api();
            await using var model = Model(api);
            await model.InitializeAsync();

            var imported = await model.ImportFilesAsync([path], TaskImportMode.Merge);

            Assert.Equal(1, imported);
            var created = Assert.Single(api.Created);
            Assert.Equal("季度复盘", created.Title);
            Assert.Contains("细节", created.Notes);
            Assert.Equal("季度复盘", Assert.Single(model.Items).Item.Title);
        }
        finally { File.Delete(path); }
    });

    [Fact]
    public Task Import_files_reports_nothing_when_files_have_no_tasks() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var path = await TempAsync("   \n\n");
        try
        {
            var api = new Api();
            await using var model = Model(api);
            await model.InitializeAsync();

            var imported = await model.ImportFilesAsync([path], TaskImportMode.Split);

            Assert.Equal(0, imported);
            Assert.Empty(api.Created);
            Assert.Equal("没有可导入的任务", model.Message);
        }
        finally { File.Delete(path); }
    });

    [Fact]
    public Task Import_files_skips_unsupported_files_and_reports_partial_result() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var good = await TempAsync("# 标题\n\n正文\n");
        var bad = Path.Combine(Path.GetTempPath(), "mosaic-import-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(bad, "plain text");
        try
        {
            var api = new Api();
            await using var model = Model(api);
            await model.InitializeAsync();

            var imported = await model.ImportFilesAsync([good, bad], TaskImportMode.Merge);

            Assert.Equal(1, imported);
            Assert.Equal("标题", Assert.Single(api.Created).Title);
            Assert.Contains("1 条未导入", model.Message);
        }
        finally { File.Delete(good); File.Delete(bad); }
    });

    private static async Task<string> TempAsync(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-import-" + Guid.NewGuid().ToString("N") + ".md");
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    private static TasksViewModel Model(ITasksApi api) =>
        new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics());

    private sealed class Dialogs : IUserDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }

    private sealed class Api : ITasksApi
    {
        internal List<TaskItemDto> Tasks { get; } = [];
        internal List<CreateTaskRequest> Created { get; } = [];

        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            var now = DateTimeOffset.UtcNow;
            var created = new TaskItemDto(Guid.NewGuid(), request.Title.Trim(), request.Notes, request.IsCompleted, now, now, 1);
            Tasks.Insert(0, created);
            return Task.FromResult(OperationResult<TaskItemDto>.Success(created));
        }

        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Tasks.Single(task => task.Id == id)));

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskCountsDto>.Success(new(Tasks.Count, Tasks.Count(task => !task.IsCompleted))));

        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskConstraintsDto>.Success(new(200, 20_000, true, false, 1, 50, 10)));
    }
}
