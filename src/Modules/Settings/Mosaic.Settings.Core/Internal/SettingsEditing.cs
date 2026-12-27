using System.Collections.ObjectModel;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Settings.Core.Internal;

internal sealed partial class SettingsService
{
    private readonly SemaphoreSlim _operations = new(1, 1);
    // 外部来源（认证、任务后台循环、浮窗/任务条窗口）的 Apply/Validate 可能与自身锁竞争而长时间不返回。
    // 设置链路必须在有限时间内结束等待，否则会占住 _operations，连顶部导航保存最近页面也会被拖住。
    private static readonly TimeSpan SourceResponseTimeout = TimeSpan.FromSeconds(1);
    // 仓储/宿主配置持久化与提交日志也必须限时，否则一旦卡在锁内持有 _operations 并卡死整个设置管线。
    private static readonly TimeSpan StorageReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StorageWriteTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OperationWaitTimeout = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, object?> _running = new(StringComparer.Ordinal);
    private readonly HashSet<string> _preparedSources = new(StringComparer.Ordinal);
    private EditSession? _session;
    private bool _stopping;
    private ISettingSource[] Sources { get { lock (_gate) return _sources.Where(source => !_preparedSources.Contains(source.ModuleId)).ToArray(); } }
    private static OperationError Conflict() => new(ErrorCodes.Conflict, "设置正在另一编辑会话中使用。");
    private static OperationError Closed() => new(ErrorCodes.CapabilityUnavailable, "设置编辑会话已结束。");
    private static OperationError Busy() => new(ErrorCodes.CapabilityUnavailable, "设置正忙，请稍后重试。");
    private static Dictionary<string, object?> Copy(IReadOnlyDictionary<string, object?> values) => values.ToDictionary(
        item => item.Key, item => item.Value switch
        {
            string[] items => (object?)items.ToArray(),
            IReadOnlyDictionary<string, string> map => new Dictionary<string, string>(map, StringComparer.Ordinal),
            _ => item.Value
        }, StringComparer.Ordinal);
    private Dictionary<string, object?> ImmediateValues(IReadOnlyDictionary<string, object?> values) =>
        Definitions.Where(item => item.ApplyMode == SettingApplyMode.Immediate && item.Persistence == SettingPersistence.UserSettings)
            .Where(item => values.ContainsKey(item.Id)).ToDictionary(item => item.Id, item => values[item.Id], StringComparer.Ordinal);

    private async Task<bool> TryEnterOperationsAsync(CancellationToken cancellationToken) =>
        await _operations.WaitAsync(OperationWaitTimeout, cancellationToken).ConfigureAwait(false);

    private static bool SameValue(object? left, object? right) => (left, right) switch
    {
        (string[] first, string[] second) => first.AsSpan().SequenceEqual(second),
        (IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second) =>
            first.Count == second.Count && first.All(item => second.TryGetValue(item.Key, out var value) && value == item.Value),
        _ => Equals(left, right)
    };

    private static void Observe(Task task)
    {
        if (task.IsCompleted) { _ = task.Exception; return; }
        _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task<OperationResult<T>> BoundedValueAsync<T>(Func<CancellationToken, Task<OperationResult<T>>> call, TimeSpan timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        Task<OperationResult<T>> running;
        try { running = call(limit.Token); }
        catch (Exception) { return OperationResult<T>.Failure(StoreError("设置存储暂时不可用，请重试。")); }
        try { return await running.WaitAsync(limit.Token).ConfigureAwait(false); }
        catch
        {
            Observe(running);
            token.ThrowIfCancellationRequested();
            return OperationResult<T>.Failure(StoreError("设置存储响应超时，请重试。"));
        }
    }

    private static async Task<OperationResult> BoundedVoidAsync(Func<CancellationToken, Task<OperationResult>> call, TimeSpan timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        Task<OperationResult> running;
        try { running = call(limit.Token); }
        catch (Exception) { return OperationResult.Failure(StoreError("设置存储暂时不可用，请重试。")); }
        try { return await running.WaitAsync(limit.Token).ConfigureAwait(false); }
        catch
        {
            Observe(running);
            token.ThrowIfCancellationRequested();
            return OperationResult.Failure(StoreError("设置存储响应超时，请重试。"));
        }
    }

    private static OperationError StoreError(string message) => new(ErrorCodes.StorageUnavailable, message);

    private static async Task<bool> TryApplySourceAsync(ISettingSource source, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SourceResponseTimeout);
        Task applying;
        try { applying = source.ApplyAsync(values, timeout.Token); }
        catch { return false; }
        try { await applying.WaitAsync(timeout.Token).ConfigureAwait(false); return true; }
        catch { Observe(applying); return false; }
    }

    private static async Task<OperationResult> ValidateSourceBoundedAsync(
        ISettingSource source, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SourceResponseTimeout);
        Task<OperationResult> validating;
        try { validating = source.ValidateAsync(values, timeout.Token); }
        catch { return OperationResult.Failure(new(ErrorCodes.InternalError, "设置来源响应失败，请重试。", source.ModuleId)); }
        try { return await validating.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch
        {
            Observe(validating);
            return OperationResult.Failure(new(ErrorCodes.InternalError, "设置来源响应超时，请重试。", source.ModuleId));
        }
    }

    public async Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default)
    {
        if (!await TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult<ISettingsEditSession>.Failure(Busy());
        try
        {
            if (_stopping) return OperationResult<ISettingsEditSession>.Failure(Closed());
            if (_session is not null) return OperationResult<ISettingsEditSession>.Failure(Conflict());
            var saved = await GetValuesAsync(cancellationToken).ConfigureAwait(false);
            if (!saved.IsSuccess) return OperationResult<ISettingsEditSession>.Failure(saved.Error!);
            foreach (var (id, value) in ImmediateValues(saved.Value)) _running.TryAdd(id, value);
            _session = new(this, Copy(saved.Value), Copy(_running));
            return OperationResult<ISettingsEditSession>.Success(_session);
        }
        finally { _operations.Release(); }
    }

    public async Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
        IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default)
    {
        if (!await TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult<IReadOnlyDictionary<string, OperationError>>.Failure(Busy());
        try
        {
            if (_stopping || _session is not null) return OperationResult<IReadOnlyDictionary<string, OperationError>>.Failure(Conflict());
            return await ProposeChangesCoreAsync(changes, cancellationToken).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    public async Task<OperationResult> SaveModulePreferenceAsync(
        string moduleId, string settingId, object? value, CancellationToken cancellationToken = default)
    {
        if (!await TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult.Failure(Busy());
        try
        {
            if (_stopping) return OperationResult.Failure(Closed());
            var definition = Find(settingId);
            if (definition is null || definition.ModuleId != moduleId || definition.ShowInSettings ||
                definition.Persistence != SettingPersistence.UserSettings)
                return OperationResult.Failure(new(ErrorCodes.InvalidRequest, "不是该模块可独立保存的本机偏好。", settingId));
            var result = await ProposeChangesCoreAsync(
                new Dictionary<string, object?>(StringComparer.Ordinal) { [settingId] = value },
                cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess) return OperationResult.Failure(result.Error!);
            if (result.Value.FirstOrDefault(item => item.Key == settingId).Value is { } error)
                return OperationResult.Failure(error);
            _session?.UpdateSavedPreference(definition, value);
            return OperationResult.Success();
        }
        finally { _operations.Release(); }
    }

    public async Task<OperationResult> InitializeSettingAsync(
        SettingInitialization initialization, CancellationToken cancellationToken = default)
    {
        if (!await TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult.Failure(Busy());
        try
        {
            if (_stopping) return OperationResult.Failure(Closed());
            var definition = Find(initialization.SettingId);
            if (definition is null || definition.Persistence != SettingPersistence.UserSettings)
                return OperationResult.Failure(new(ErrorCodes.InvalidRequest, "不是可初始化的用户设置。", initialization.SettingId));
            var value = SettingValueNormalizer.Normalize(definition, initialization.Value);
            if (Validate(definition, value) is { } error) return OperationResult.Failure(error);
            var result = await repository.InitializeAsync(
                initialization with { Value = value }, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { _operations.Release(); }
    }

    public async Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default)
    {
        var result = await ResetWithResultAsync(moduleId, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }
    public async Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default)
    {
        var result = await ResetWithResultAsync(definitionIds, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }
    public Task<OperationResult<SettingsCommitResult>> ResetWithResultAsync(
        string? moduleId = null, CancellationToken cancellationToken = default) =>
        ResetExclusiveAsync(() => ResetCoreAsync(moduleId, cancellationToken), cancellationToken);
    public Task<OperationResult<SettingsCommitResult>> ResetWithResultAsync(
        IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
        ResetExclusiveAsync(() => ResetCoreAsync(definitionIds, cancellationToken), cancellationToken);
    private async Task<OperationResult<SettingsCommitResult>> ResetExclusiveAsync(
        Func<Task<OperationResult<SettingsCommitResult>>> reset, CancellationToken token)
    {
        if (!await TryEnterOperationsAsync(token).ConfigureAwait(false)) return OperationResult<SettingsCommitResult>.Failure(Busy());
        try
        {
            return _session is not null || _stopping
                ? OperationResult<SettingsCommitResult>.Failure(Conflict())
                : await reset().ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    private async Task<Dictionary<string, OperationError>> ValidateCandidateAsync(Dictionary<string, object?> candidate, CancellationToken token)
    {
        var errors = new Dictionary<string, OperationError>(StringComparer.Ordinal);
        foreach (var (id, value) in candidate.ToArray())
        {
            var definition = Find(id);
            if (definition is null) { errors[id] = new(ErrorCodes.InvalidRequest, "设置来源已撤销。", id); continue; }
            candidate[id] = SettingValueNormalizer.Normalize(definition, value);
            if (Validate(definition, candidate[id]) is { } error) errors[id] = error;
        }
        if (errors.Count != 0) return errors;
        foreach (var source in Sources.Cast<ISettingSource>().Concat(hostSource is null ? [] : [hostSource]))
        {
            var result = await ValidateSourceBoundedAsync(source, candidate, token).ConfigureAwait(false);
            if (!result.IsSuccess) errors[result.Error!.Field ?? source.ModuleId] = result.Error;
        }
        return errors;
    }

    private async Task<OperationResult> ApplyPreviewAsync(Dictionary<string, object?> next, CancellationToken token)
    {
        var previous = Copy(_running);
        var attempted = new List<ISettingSource>();
        try
        {
            foreach (var source in Sources.Where(source => source.Definitions.Any(item => item is { ApplyMode: SettingApplyMode.Immediate, PreviewMode: SettingPreviewMode.Reversible, Persistence: SettingPersistence.UserSettings })))
            {
                // 预览值未落到该来源负责的定义上时跳过，避免每次输入都让全部模块重放 Apply。
                if (!source.Definitions.Any(item => item is { ApplyMode: SettingApplyMode.Immediate, PreviewMode: SettingPreviewMode.Reversible, Persistence: SettingPersistence.UserSettings }
                    && !SameValue(previous.GetValueOrDefault(item.Id), next.GetValueOrDefault(item.Id)))) continue;
                attempted.Add(source); // Include partial changes in the failing source when compensating.
                if (!await TryApplySourceAsync(source, next, token).ConfigureAwait(false))
                    throw new IOException("Setting source apply failed.");
            }
            _running.Clear(); foreach (var item in next) _running[item.Key] = item.Value;
            return OperationResult.Success();
        }
        catch (Exception)
        {
            var failed = false;
            foreach (var source in attempted.AsEnumerable().Reverse())
            {
                if (!await TryApplySourceAsync(source, previous, CancellationToken.None).ConfigureAwait(false)) failed = true;
            }
            if (failed && _session is { } session) session.Unconfirmed = true;
            return OperationResult.Failure(new(ErrorCodes.InternalError,
                failed ? "预览回滚失败，运行状态未确认。请重试放弃修改。" : "无法应用本次预览，已恢复上次有效显示。"));
        }
    }

    public async Task<OperationResult> PrepareSourceStopAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        _session?.CancelPreview();
        if (!await TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult.Failure(Busy());
        try
        {
            var source = Sources.FirstOrDefault(source => source.ModuleId == moduleId);
            if (source is null || _session is null) return OperationResult.Success();
            if (!await TryApplySourceAsync(source, _session.BaseRuntime, CancellationToken.None).ConfigureAwait(false))
            { _session.Unconfirmed = true; return OperationResult.Failure(new(ErrorCodes.InternalError, "来源停止前回滚失败。")); }
            var ids = source.Definitions.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            _session.Remove(ids);
            foreach (var id in ids) _running.Remove(id);
            lock (_gate) _preparedSources.Add(moduleId);
            return OperationResult.Success();
        }
        finally { _operations.Release(); }
    }

    internal async Task StopEditingAsync()
    {
        _stopping = true;
        if (_session is { } session) await session.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class EditSession(SettingsService owner, Dictionary<string, object?> saved, Dictionary<string, object?> runtime) : ISettingsEditSession
    {
        private Dictionary<string, object?> _saved = saved;
        internal Dictionary<string, object?> BaseRuntime = runtime;
        private Dictionary<string, object?> _draft = [];
        private long _revision = -1;
        private CancellationTokenSource? _applying;
        private bool _ended;
        private bool _hasPreview;
        internal bool Unconfirmed;
        public IReadOnlyDictionary<string, object?> SavedValues => new ReadOnlyDictionary<string, object?>(Copy(_saved));
        internal void UpdateSavedPreference(SettingDefinition definition, object? value)
        {
            var normalized = SettingValueNormalizer.Normalize(definition, value);
            _saved[definition.Id] = normalized;
            _draft.Remove(definition.Id);
            BaseRuntime = Copy(owner._running);
        }
        internal void CancelPreview() { try { _applying?.Cancel(); } catch (ObjectDisposedException) { } }
        internal void Remove(HashSet<string> ids)
        {
            _saved = _saved.Where(item => !ids.Contains(item.Key)).ToDictionary();
            _draft = _draft.Where(item => !ids.Contains(item.Key)).ToDictionary();
            BaseRuntime = BaseRuntime.Where(item => !ids.Contains(item.Key)).ToDictionary();
        }

        public async Task<OperationResult<SettingPreviewResult>> PreviewAsync(IReadOnlyDictionary<string, object?> cumulativeChanges,
            long revision, CancellationToken cancellationToken = default)
        {
            if (!await owner.TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult<SettingPreviewResult>.Failure(Busy());
            try
            {
                if (_ended || owner._stopping) return OperationResult<SettingPreviewResult>.Failure(Closed());
                if (revision < _revision) return OperationResult<SettingPreviewResult>.Failure(new(ErrorCodes.Conflict, "预览代次已过期。"));
                _revision = revision; _draft = Copy(cumulativeChanges);
                var candidate = Copy(_saved); foreach (var item in _draft) candidate[item.Key] = item.Value;
                using var applying = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); _applying = applying;
                var errors = await owner.ValidateCandidateAsync(candidate, applying.Token).ConfigureAwait(false);
                var applied = new List<string>();
                var saveOnly = new List<string>();
                foreach (var id in _draft.Keys)
                {
                    var definition = owner.Find(id);
                    if (definition is { ApplyMode: SettingApplyMode.Immediate, PreviewMode: SettingPreviewMode.Reversible, Persistence: SettingPersistence.UserSettings }) applied.Add(id);
                    else saveOnly.Add(id);
                }
                if (errors.Count == 0)
                {
                    var next = Copy(owner._running);
                    foreach (var definition in owner.Definitions.Where(item => item.ApplyMode == SettingApplyMode.Immediate && item.PreviewMode == SettingPreviewMode.Reversible && item.Persistence == SettingPersistence.UserSettings))
                        if (candidate.TryGetValue(definition.Id, out var value)) next[definition.Id] = value;
                    var result = await owner.ApplyPreviewAsync(next, applying.Token).ConfigureAwait(false);
                    if (!result.IsSuccess) errors["settings.preview"] = result.Error!;
                    else { Unconfirmed = false; _hasPreview = true; }
                }
                return OperationResult<SettingPreviewResult>.Success(new(revision, errors, new Dictionary<string, OperationError>(),
                    errors.Count == 0 ? applied : [], saveOnly));
            }
            catch (Exception) { return OperationResult<SettingPreviewResult>.Failure(new(ErrorCodes.InternalError, "预览未完成，输入已保留。")); }
            finally { _applying = null; owner._operations.Release(); }
        }

        public async Task<OperationResult<SettingsCommitResult>> CommitAsync(long expectedRevision, CancellationToken cancellationToken = default)
        {
            if (!await owner.TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult<SettingsCommitResult>.Failure(Busy());
            try
            {
                if (_ended || owner._stopping) return OperationResult<SettingsCommitResult>.Failure(Closed());
                if (expectedRevision != _revision) return OperationResult<SettingsCommitResult>.Failure(new(ErrorCodes.Conflict, "草稿已更新，请等待最新预览。"));
                var candidate = Copy(_saved); foreach (var item in _draft) candidate[item.Key] = item.Value;
                var errors = await owner.ValidateCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (errors.Count > 0) return OperationResult<SettingsCommitResult>.Failure(errors.First().Value);
                var result = await owner.ProposeChangesCoreAsync(_draft, cancellationToken).ConfigureAwait(false);
                if (!result.IsSuccess) return OperationResult<SettingsCommitResult>.Failure(result.Error!);
                if (result.Value.Any(item => item.Key is not SettingResults.ApplyWarningId and not SettingResults.CommitWarningId))
                    return OperationResult<SettingsCommitResult>.Failure(result.Value.First().Value);
                _saved = candidate; _draft.Clear(); BaseRuntime = Copy(owner._running); Unconfirmed = false; _hasPreview = false;
                return OperationResult<SettingsCommitResult>.Success(new(result.Value));
            }
            catch (Exception) { return OperationResult<SettingsCommitResult>.Failure(new(ErrorCodes.InternalError, "提交设置失败，草稿已保留。")); }
            finally { owner._operations.Release(); }
        }

        public async Task<OperationResult> DiscardAsync(CancellationToken cancellationToken = default)
        {
            if (!await owner.TryEnterOperationsAsync(cancellationToken).ConfigureAwait(false)) return OperationResult.Failure(Busy());
            try
            {
                if (_ended) return OperationResult.Success();
                if (!_hasPreview && !Unconfirmed && _draft.Count == 0) return OperationResult.Success();
                var restored = await owner.ApplyPreviewAsync(Copy(BaseRuntime), CancellationToken.None).ConfigureAwait(false);
                if (!restored.IsSuccess) { Unconfirmed = true; return restored; }
                _draft.Clear(); Unconfirmed = false; _hasPreview = false;
                return OperationResult.Success();
            }
            finally { owner._operations.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            CancelPreview();
            var restored = await DiscardAsync().ConfigureAwait(false);
            if (!restored.IsSuccess) throw new InvalidOperationException(restored.Error!.Message);
            if (!await owner.TryEnterOperationsAsync(CancellationToken.None).ConfigureAwait(false)) return;
            try
            {
                if (_ended) return;
                _ended = true;
                if (ReferenceEquals(owner._session, this)) owner._session = null;
            }
            finally { owner._operations.Release(); }
        }
    }
}
