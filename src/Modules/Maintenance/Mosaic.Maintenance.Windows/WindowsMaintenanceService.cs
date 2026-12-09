using System.Diagnostics;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Maintenance.Contracts;
using Microsoft.Win32;

namespace Mosaic.Maintenance.Windows;

/// <summary>Locates the per-user MSI product and prepares uninstall/repair helpers.</summary>
public sealed class WindowsMaintenanceService : IMaintenanceService
{
    private const string ProductDisplayName = "Mosaic";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    internal const string DefaultStorageFilename = "mosaic.sqlite";
    private readonly string _dataRoot;
    private readonly IMaintenanceDataRootStore _dataRootStore;
    private Process? _pending;

    public WindowsMaintenanceService(string dataRoot, string? executablePath = null)
        : this(dataRoot, executablePath, new WindowsMaintenanceDataRootStore())
    {
    }

    internal WindowsMaintenanceService(string dataRoot, string? executablePath, IMaintenanceDataRootStore dataRootStore)
    {
        _dataRoot = dataRoot;
        _dataRootStore = dataRootStore;
        ExecutablePath = executablePath ?? Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Mosaic.Desktop.exe");
        Info = ReadInfo(_dataRoot);
    }

    public MaintenanceInfo Info { get; private set; }

    public string ExecutablePath { get; }

    public Task<OperationResult<MaintenanceInfo>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Info = ReadInfo(_dataRoot);
        RecordDataRootWhenInstalled();
        return Task.FromResult(OperationResult<MaintenanceInfo>.Success(Info));
    }

    public async Task<OperationResult> PrepareUninstallAsync(
        UninstallRequest request,
        CancellationToken cancellationToken = default)
    {
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (Info.Availability != MaintenanceAvailability.Installed)
            return OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "当前运行的是便携或开发版本，请通过安装包卸载。"));

        var dataRoot = _dataRoot;
        var dataTargets = Array.Empty<string>();
        if (request.DeleteUserData)
        {
            // 优先读取卸载时登记的生效数据根；读不到再回退默认/当前数据根。命令行参数不再作为唯一依据。
            var recorded = _dataRootStore.ReadDataRoot();
            var candidates = new[] { ResolveDataRoot(recorded, _dataRoot), _dataRoot }
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(root => IsAllowedDeleteRoot(root, recorded))
                .ToArray();
            if (candidates.Length == 0)
                return OperationResult.Failure(new(ErrorCodes.InvalidRequest, "数据目录不在可安全删除的位置，已阻止删除。"));
            dataRoot = candidates[0];
            dataTargets = CollectUninstallDataTargets(candidates).ToArray();
        }

        await CancelPendingAsync(cancellationToken).ConfigureAwait(false);
        return StartHelper(
            mode: "uninstall",
            deleteUserData: request.DeleteUserData,
            relaunchPath: null,
            relaunchArguments: null,
            dataRoot: dataRoot,
            dataTargets: dataTargets);
    }

    public async Task<OperationResult> PrepareRepairAsync(CancellationToken cancellationToken = default)
    {
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (Info.Availability != MaintenanceAvailability.Installed)
            return OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "未检测到已安装的 Mosaic，无法修复。"));
        await CancelPendingAsync(cancellationToken).ConfigureAwait(false);
        return StartHelper(
            mode: "repair",
            deleteUserData: false,
            relaunchPath: File.Exists(ExecutablePath) ? ExecutablePath : null,
            relaunchArguments: null,
            dataRoot: _dataRoot,
            dataTargets: Array.Empty<string>());
    }

    public Task<OperationResult> CancelPendingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (_pending is { HasExited: false }) _pending.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The helper already exited or belongs to another session; nothing left to cancel.
        }
        _pending?.Dispose();
        _pending = null;
        return Task.FromResult(OperationResult.Success());
    }

    private OperationResult StartHelper(
        string mode,
        bool deleteUserData,
        string? relaunchPath,
        string? relaunchArguments,
        string dataRoot,
        IReadOnlyList<string> dataTargets)
    {
        using var current = Process.GetCurrentProcess();
        var result = WindowsProcessScheduler.StartInstallerHelperCore(
            current.Id,
            Info.ProductCode!,
            mode,
            dataRoot,
            deleteUserData,
            relaunchPath,
            relaunchArguments,
            dataTargets,
            out var helperId);
        if (!result.IsSuccess) return result;
        try { _pending = Process.GetProcessById(helperId); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { _pending = null; }
        return OperationResult.Success();
    }

    /// <summary>
    /// The installed copy records the data root it is actually using so a later uninstall session
    /// (which may be launched without the same command line) can find it. Only the copy running from
    /// the registered install location records, so tests and portable runs never touch the registry.
    /// </summary>
    private void RecordDataRootWhenInstalled()
    {
        if (Info.Availability != MaintenanceAvailability.Installed) return;
        var root = NormalizeDataRoot(_dataRoot);
        if (root is null || IsDefaultRoot(root) || !IsRunningFromInstallLocation()) return;
        _dataRootStore.WriteDataRoot(root);
    }

    private bool IsRunningFromInstallLocation()
    {
        if (string.IsNullOrWhiteSpace(Info.InstallLocation)) return false;
        try
        {
            var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Info.InstallLocation)) + Path.DirectorySeparatorChar;
            var executable = Path.GetFullPath(ExecutablePath);
            return executable.StartsWith(installRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    internal static string DefaultDataRoot() =>
        Path.TrimEndingDirectorySeparator(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mosaic"));

    internal static bool IsDefaultRoot(string? root) =>
        NormalizeDataRoot(root) is { } normalized &&
        string.Equals(normalized, DefaultDataRoot(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Normalizes an absolute directory path, rejecting relative paths and bare drive roots.</summary>
    internal static string? NormalizeDataRoot(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            var drive = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty);
            if (drive.Length == 0 || string.Equals(full, drive, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    /// <summary>Prefers the recorded (registry) data root, then the fallback, then the default per-user root.</summary>
    internal static string ResolveDataRoot(string? recordedRoot, string fallbackRoot) =>
        NormalizeDataRoot(recordedRoot) ?? NormalizeDataRoot(fallbackRoot) ?? DefaultDataRoot();

    /// <summary>
    /// A root may be deleted only when it is the default per-user root or the root recorded by the
    /// installed app, and never through a reparse point.
    /// </summary>
    internal static bool IsAllowedDeleteRoot(string? root, string? recordedRoot)
    {
        if (UserDataRootGuard.IsSafeToDelete(root)) return true;
        var normalized = NormalizeDataRoot(root);
        var recorded = NormalizeDataRoot(recordedRoot);
        if (normalized is null || recorded is null) return false;
        if (!string.Equals(normalized, recorded, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return !Directory.Exists(normalized) ||
                (File.GetAttributes(normalized) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Targets to delete for "remove local data": the effective data roots themselves plus any
    /// database the storage relocation moved outside those roots (with its SQLite siblings).
    /// </summary>
    internal static IReadOnlyList<string> CollectUninstallDataTargets(string[] roots)
    {
        var normalizedRoots = roots
            .Select(NormalizeDataRoot)
            .Where(root => root is not null)
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in normalizedRoots)
            if (seen.Add(root)) targets.Add(root);
        foreach (var root in normalizedRoots)
        {
            foreach (var file in RelocatedDatabaseFiles(root))
            {
                if (!UnderAnyRoot(file, normalizedRoots) && seen.Add(file)) targets.Add(file);
            }
        }
        return targets;
    }

    /// <summary>Applies the deletion plan in-process (used by the reference checks and mirrors the helper script).</summary>
    internal static IReadOnlyList<string> DeleteUninstallData(IEnumerable<string> targets)
    {
        var failures = new List<string>();
        foreach (var target in targets)
        {
            if (string.IsNullOrWhiteSpace(target)) continue;
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                else if (File.Exists(target)) File.Delete(target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(target + "：" + exception.Message);
            }
        }
        return failures;
    }

    private static IEnumerable<string> RelocatedDatabaseFiles(string dataRoot)
    {
        var (directory, filename) = ReadStorageTarget(dataRoot);
        if (directory is null || filename is null) yield break;
        var database = Path.Combine(directory, filename);
        yield return database;
        yield return database + "-wal";
        yield return database + "-shm";
        yield return database + "-journal";
    }

    /// <summary>Reads the effective database directory/filename from Config/appsettings.json.</summary>
    private static (string? Directory, string? Filename) ReadStorageTarget(string dataRoot)
    {
        try
        {
            var configPath = Path.Combine(dataRoot, "Config", "appsettings.json");
            if (!File.Exists(configPath)) return (null, null);
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = document.RootElement;
            var location = ReadString(root, "settings", "storage.location")
                ?? ReadString(root, "storage", "location");
            var filename = ReadString(root, "settings", "storage.filename")
                ?? ReadString(root, "storage", "filename")
                ?? DefaultStorageFilename;
            string directory;
            if (string.IsNullOrWhiteSpace(location) || string.Equals(location, "local-app-data", StringComparison.OrdinalIgnoreCase))
                directory = Path.Combine(dataRoot, "Data");
            else if (Path.IsPathFullyQualified(location))
                directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            else
                return (null, null);
            return (directory, filename);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return (null, null);
        }
    }

    private static string? ReadString(JsonElement element, string section, string property)
    {
        if (!element.TryGetProperty(section, out var node) || node.ValueKind != JsonValueKind.Object) return null;
        if (!node.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool UnderAnyRoot(string file, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static MaintenanceInfo ReadInfo(string dataRoot)
    {
        var found = FindProduct();
        if (found is null)
            return new MaintenanceInfo(MaintenanceAvailability.Portable, null, null, null, dataRoot);
        var (productCode, installLocation, version) = found.Value;
        return new MaintenanceInfo(MaintenanceAvailability.Installed, productCode, installLocation, version, dataRoot);
    }

    private static (string ProductCode, string? InstallLocation, string? Version)? FindProduct()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                var found = FindInHive(hive, view);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static (string ProductCode, string? InstallLocation, string? Version)? FindInHive(RegistryHive hive, RegistryView view)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(UninstallKey);
            if (uninstall is null) return null;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                if (!name.StartsWith('{')) continue;
                using var key = uninstall.OpenSubKey(name);
                if (key?.GetValue("DisplayName") is not string displayName ||
                    !string.Equals(displayName.Trim(), ProductDisplayName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var location = key.GetValue("InstallLocation") as string;
                var version = key.GetValue("DisplayVersion") as string;
                return (name, string.IsNullOrWhiteSpace(location) ? null : location, version);
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Unreadable hives are simply skipped; the app still reports Portable.
        }
        return null;
    }
}

/// <summary>Reads and writes the recorded data root under HKCU\Software\Mosaic\Installer.</summary>
internal interface IMaintenanceDataRootStore
{
    string? ReadDataRoot();

    void WriteDataRoot(string root);
}

internal sealed class WindowsMaintenanceDataRootStore : IMaintenanceDataRootStore
{
    internal const string KeyPath = @"Software\Mosaic\Installer";
    internal const string ValueName = "DataRoot";

    public string? ReadDataRoot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public void WriteDataRoot(string root)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key?.SetValue(ValueName, root, RegistryValueKind.String);
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Recording the root is best-effort; uninstall still falls back to the default root.
        }
    }
}
