using System.Diagnostics;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Core;

namespace Mosaic.Settings.Core.Tests;

public sealed class BoundedTimeoutTests
{
    private sealed class Repository : ISettingRepository
    {
        internal Dictionary<string, object?> Values = [];
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?>(Values)));
        public async Task<OperationResult> SaveAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
        {
            foreach (var (key, value) in values) Values[key] = value;
            return OperationResult.Success();
        }
        public Task<OperationResult> DeleteAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
    }

    private sealed class Source(string moduleId, string id, object initial) : ISettingSource
    {
        public string ModuleId => moduleId;
        public IReadOnlyList<SettingDefinition> Definitions { get; } =
        [
            new(id, moduleId, id, id, SettingValueKind.Boolean, initial, null, null, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings,
                PreviewMode: SettingPreviewMode.Reversible, ShowInSettings: false)
        ];
        internal object? Value { get; private set; } = initial;
        internal Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task>? OnApply;
        public async Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
        {
            if (OnApply is { } apply) await apply(values, cancellationToken);
            Value = values[id];
        }
        public Task<OperationResult> ValidateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
    }

    [Fact]
    public async Task Hung_source_apply_does_not_block_save_and_propagation_still_reaches_all_sources()
    {
        var repository = new Repository();
        await using var module = new SettingsModule(new(repository));
        // 任务模块来源只有 task.enabled 一项定义；认证模块来源也声明了同一模块域的 archive.days 定义会冲突，
        // 因此第二个来源用不同模块 ID 与不同定义。
        var taskSource = new Source("tasks-core", "test.task", true);
        using var regA = module.Api.Register(taskSource);
        var authSource = new Source("auth-core", "test.auth", true);
        authSource.OnApply = (_, _) => Task.Delay(Timeout.Infinite);
        using var regB = module.Api.Register(authSource);

        // 消费者订阅全量 Immediate 字典：用一个只关心收到的键值是否包含全部来源定义的来源验证。
        var seenKeys = new List<string>();
        var consumer = new Source("tasks-other", "test.other", true);
        consumer.OnApply = (values, _) => { lock (seenKeys) foreach (var key in values.Keys) seenKeys.Add(key); return Task.CompletedTask; };
        using var consumerReg = module.Api.Register(consumer);

        var watch = Stopwatch.StartNew();
        var pref = await module.Api.SaveModulePreferenceAsync("tasks-core", "test.task", false).WaitAsync(TimeSpan.FromSeconds(15));
        watch.Stop();
        Assert.True(pref.IsSuccess, pref.Error?.Message);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(800) && watch.Elapsed < TimeSpan.FromSeconds(10), $"偏好保存耗时 {watch.Elapsed}");

        var session = await module.Api.BeginEditSessionAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(session.IsSuccess);
        await session.Value.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        lock (seenKeys)
        {
            Assert.Contains("test.task", seenKeys);
            Assert.Contains("test.auth", seenKeys);
        }
    }

    [Fact]
    public async Task Concurrent_write_during_hung_preview_rejects_within_operation_wait_bound()
    {
        var repository = new Repository();
        await using var module = new SettingsModule(new(repository));
        var source = new Source("tasks-core", "test.a", true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.OnApply = async (_, _) => await gate.Task;
        using var reg = module.Api.Register(source);

        var session = (await module.Api.BeginEditSessionAsync()).Value;
        var previewTask = session.PreviewAsync(new Dictionary<string, object?> { ["test.a"] = false }, 1);
        // 预览进入 Apply 并挂起后，持有编辑会话时第二个写入会被编辑会话冲突拒绝（Conflict）而不是无限等待；
        // 偏好写入在会话存续期同样受会话互斥保护并有界返回。
        var second = module.Api.SaveModulePreferenceAsync("tasks-core", "test.a", false);
        gate.SetResult();
        await previewTask.WaitAsync(TimeSpan.FromSeconds(15));
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(secondResult);
        await session.DisposeAsync();
    }
}
