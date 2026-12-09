using System.Globalization;
using System.Windows;

namespace Mosaic.Presentation.Wpf;

public enum MosaicLanguage
{
    FollowSystem,
    Chinese,
    English
}

public static class MosaicLocalizationManager
{
    private static readonly Dictionary<string, ResourceDictionary> Owners = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Func<MosaicLanguage, ResourceDictionary>> Factories = new(StringComparer.Ordinal);
    // 每个 owner 当前有效注册的令牌：同一 owner 被重复注册时，旧注册释放不得注销新注册。
    private static readonly Dictionary<string, object> Tokens = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static MosaicLanguage Current { get; private set; } = Resolve(MosaicLanguage.FollowSystem);

    public static event EventHandler? LanguageChanged;

    public static string? TryFindResource(string key)
    {
        lock (Gate)
        {
            foreach (var dictionary in Owners.Values)
                if (dictionary.Contains(key)) return dictionary[key] as string;
            return null;
        }
    }

    public static IDisposable Register(string owner, Func<MosaicLanguage, ResourceDictionary> dictionaryFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(dictionaryFactory);
        ResourceDictionary? previous;
        ResourceDictionary created;
        var token = new object();
        lock (Gate)
        {
            previous = Owners.GetValueOrDefault(owner);
            Factories[owner] = dictionaryFactory;
            created = CreateDictionary(dictionaryFactory(Current));
            Owners[owner] = created;
            Tokens[owner] = token;
        }

        ApplyOwner(owner, created, previous);
        return new OwnerRegistration(owner, token);
    }

    public static void SetLanguage(MosaicLanguage language)
    {
        var resolved = Resolve(language);
        Dictionary<string, ResourceDictionary> replacements;
        Dictionary<string, ResourceDictionary> previousOwners;
        lock (Gate)
        {
            if (Current == resolved && Owners.Count == 0) return;
            if (Current == resolved) return;
            Current = resolved;
            previousOwners = new Dictionary<string, ResourceDictionary>(Owners, StringComparer.Ordinal);
            replacements = previousOwners.ToDictionary(
                item => item.Key,
                item => CreateDictionary(ResolveDictionary(item.Key, resolved)),
                StringComparer.Ordinal);
            foreach (var (key, dictionary) in replacements) Owners[key] = dictionary;
        }

        ApplyReplacements(replacements, previousOwners);
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    private static ResourceDictionary ResolveDictionary(string owner, MosaicLanguage language) =>
        Factories[owner](language);

    private static void ApplyReplacements(
        IReadOnlyDictionary<string, ResourceDictionary> replacements,
        IReadOnlyDictionary<string, ResourceDictionary> previousOwners)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() => ApplyReplacements(replacements, previousOwners));
            return;
        }

        var resources = Application.Current?.Resources;
        if (resources is null) return;
        lock (Gate)
        {
            foreach (var (owner, dictionary) in replacements)
            {
                // 工厂重建发生在锁外：期间 owner 可能已注销或重新注册。只有当前登记的
                // 仍是这份重建字典时才挂回应用资源，避免把过期语言版本或已注销的 owner 带回来。
                if (!Owners.TryGetValue(owner, out var current) || !ReferenceEquals(current, dictionary)) continue;
                var previous = previousOwners.GetValueOrDefault(owner);
                if (previous is not null) resources.MergedDictionaries.Remove(previous);
                resources.MergedDictionaries.Add(dictionary);
            }
        }
    }

    private static void ApplyOwner(string owner, ResourceDictionary dictionary, ResourceDictionary? previous)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() => ApplyOwner(owner, dictionary, previous));
            return;
        }

        var resources = Application.Current?.Resources;
        if (resources is null) return;
        lock (Gate)
        {
            // 切到 UI 线程执行期间 owner 可能已注销或重新注册：只挂当前登记的那份字典，
            // 否则已注销的字典会在延迟回调里被加回资源，形成永久泄漏。
            if (!Owners.TryGetValue(owner, out var current) || !ReferenceEquals(current, dictionary)) return;
            if (previous is not null && !ReferenceEquals(previous, dictionary)) resources.MergedDictionaries.Remove(previous);
            resources.MergedDictionaries.Add(dictionary);
        }
    }

    private static MosaicLanguage Resolve(MosaicLanguage language) => language switch
    {
        MosaicLanguage.Chinese => MosaicLanguage.Chinese,
        MosaicLanguage.English => MosaicLanguage.English,
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? MosaicLanguage.Chinese
            : MosaicLanguage.English
    };

    private static ResourceDictionary CreateDictionary(ResourceDictionary source) => source;

    private sealed class OwnerRegistration(string owner, object token) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            ResourceDictionary? removed;
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                // 同一 owner 可能已被重新注册：旧句柄不得注销新注册的工厂与字典。
                if (!Tokens.TryGetValue(owner, out var current) || !ReferenceEquals(current, token)) return;
                // 工厂、令牌与字典一起注销：只删 Owners 会让工厂永久驻留，后续 SetLanguage
                // 仍会调用已注销 owner 的工厂重建字典。SetLanguage 会替换 Owners 里的字典，
                // 所以这里取当前登记的那份，而不是注册时创建的那份。
                Tokens.Remove(owner);
                Factories.Remove(owner);
                removed = Owners.GetValueOrDefault(owner);
                Owners.Remove(owner);
            }

            if (removed is null) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(() => RemoveMerged(removed));
                return;
            }

            RemoveMerged(removed);
        }

        private static void RemoveMerged(ResourceDictionary target) =>
            Application.Current?.Resources?.MergedDictionaries.Remove(target);
    }
}
