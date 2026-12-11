using System.Windows.Threading;
using Mosaic.Contracts;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Wpf.Tests;

/// <summary>
/// 附件列表加载的并发契约：连续加载（保存后任务变更重载、逐次添加附件后的重载）时，
/// 旧请求回来得晚不得把旧清单混入/覆盖新清单；列表最终必须与库里的权威清单一致。
/// </summary>
[Collection(UiLocalizationCollection.Name)]
public sealed class TaskEditorViewModelAttachmentTests
{
    private sealed class Attachments : ITaskAttachmentApi
    {
        internal readonly List<TaskCompletionSource<OperationResult<IReadOnlyList<TaskAttachmentDto>>>> Pendings = [];

        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListAsync(Guid taskId, CancellationToken cancellationToken = default)
        {
            var completion = new TaskCompletionSource<OperationResult<IReadOnlyList<TaskAttachmentDto>>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pendings.Add(completion);
            return completion.Task;
        }

        public Task<OperationResult<Stream>> OpenReadAsync(Guid taskId, Guid attachmentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> AddAsync(AddTaskAttachmentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> ExportAsync(ExportTaskAttachmentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> RemoveAsync(RemoveTaskAttachmentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public Task Stale_attachment_load_cannot_mix_into_newer_result() => Sta.Run(async () =>
    {
        var stub = new Attachments();
        var vm = new TaskEditorViewModel(stub, new UiDispatcher(Dispatcher.CurrentDispatcher));
        var task = new TaskItemDto(Guid.NewGuid(), "任务", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var first = new TaskAttachmentDto(Guid.NewGuid(), task.Id, "first.txt", 1, DateTimeOffset.UtcNow);
        var second = new TaskAttachmentDto(Guid.NewGuid(), task.Id, "second.txt", 1, DateTimeOffset.UtcNow);

        vm.Load(task);
        Assert.Single(stub.Pendings);
        vm.Load(task);
        Assert.Equal(2, stub.Pendings.Count);

        // 较新的加载先回：得到两条附件。
        stub.Pendings[1].SetResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(new[] { first, second }));
        await Task.Delay(50);
        Assert.Equal(2, vm.Attachments.Count);

        // 较旧的加载后回：不得再追加/替换，列表仍与较新的权威清单一致。
        stub.Pendings[0].SetResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(new[] { first }));
        await Task.Delay(50);
        Assert.Equal(2, vm.Attachments.Count);
        Assert.Equal(new[] { first.Id, second.Id }, vm.Attachments.Select(item => item.Id).ToArray());
    });
}
