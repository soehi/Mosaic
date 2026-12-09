using Microsoft.Win32;

namespace Mosaic.Desktop;

internal interface IWindowsStartupRegistration
{
    void SetEnabled(AppPaths paths, bool enabled);
    bool IsEnabled(AppPaths paths);
}

internal sealed class WindowsStartupRegistration : IWindowsStartupRegistration
{
    internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "Mosaic";
    internal const string OwnershipKeyPath = @"Software\Mosaic\Startup";
    internal const string OwnershipRootName = "DataRoot";

    public void SetEnabled(AppPaths paths, bool enabled)
    {
        var root = Path.GetFullPath(paths.Root);
        if (enabled)
        {
            // 归属键可能尚不存在，旧实现用 OpenSubKey 打开时静默拿到 null，归属值从未写入；
            // 这里统一用 CreateSubKey，保证 Run 项与数据根归属同时落盘。
            using var run = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                ?? throw new InvalidOperationException("无法创建登录启动注册表键。");
            using var ownership = Registry.CurrentUser.CreateSubKey(OwnershipKeyPath, writable: true)
                ?? throw new InvalidOperationException("无法创建启动项归属注册表键。");
            run.SetValue(ValueName, CommandFor(paths), RegistryValueKind.String);
            ownership.SetValue(OwnershipRootName, root, RegistryValueKind.String);
            return;
        }

        using var existingRun = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (existingRun?.GetValue(ValueName) is not string existing) return;
        using var ownedKey = Registry.CurrentUser.OpenSubKey(OwnershipKeyPath, writable: true);
        var recordedRoot = ownedKey?.GetValue(OwnershipRootName) as string;
        var ownedByThisWorkspace = SamePath(recordedRoot, root) && ExistingPointsToThisInstall(existing);
        // 兼容安装包曾把归属值写成空串的历史状态：命令与本工作区完全一致，同样视为本工作区写入。
        if (!ownedByThisWorkspace && !MatchesCommand(paths, existing)) return;
        existingRun.DeleteValue(ValueName, throwOnMissingValue: false);
        if (SamePath(recordedRoot, root)) ownedKey?.DeleteValue(OwnershipRootName, throwOnMissingValue: false);
    }

    internal static string CommandFor(AppPaths paths)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
        var defaultRoot = Path.TrimEndingDirectorySeparator(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mosaic"));
        return string.Equals(root, defaultRoot, StringComparison.OrdinalIgnoreCase)
            ? Quote(exe)
            : Quote(exe) + " --data-root " + Quote(root);
    }

    internal static bool MatchesCommand(AppPaths paths, string? command) =>
        command is not null && string.Equals(command, CommandFor(paths), StringComparison.OrdinalIgnoreCase);

    private static string Quote(string value) => '"' + value + '"';

    private static bool SamePath(string? candidate, string expected)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(candidate), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool ExistingPointsToThisInstall(string command)
    {
        var exe = Environment.ProcessPath;
        return exe is not null && command.TrimStart().StartsWith(Quote(exe), StringComparison.OrdinalIgnoreCase);
    }

    public bool IsEnabled(AppPaths paths)
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return MatchesCommand(paths, run?.GetValue(ValueName) as string);
    }
}
