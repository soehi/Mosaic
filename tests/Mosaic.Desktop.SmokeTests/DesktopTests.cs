using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Mosaic.DesktopPresence.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Shell.Wpf;
using Mosaic.Storage.Contracts;

namespace Mosaic.Desktop.SmokeTests;

public sealed partial class DesktopTests
{
    // Win32：三键 MessageBox（#32770）不在 UIA 桌面树里，只能用 Win32 API 找窗口和点按钮。
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int GetClassName(IntPtr handle, [Out] StringBuilder buffer, int maxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int controlId);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    private static string Root
    {
        get { var p = new DirectoryInfo(AppContext.BaseDirectory); while (p is not null && !File.Exists(Path.Combine(p.FullName, "Mosaic.sln"))) p = p.Parent; return p!.FullName; }
    }
    private static string Executable => Environment.GetEnvironmentVariable("MOSAIC_SMOKE_EXE") ?? Path.Combine(Root, "artifacts/local-run/Mosaic.Desktop.exe");
    private static string NewRoot() { var path = Path.Combine(Root, "artifacts/smoke-data", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static Process StartExisting(string dataRoot, bool hidden = false)
    {
        var info = new ProcessStartInfo(Executable) { UseShellExecute = false };
        if (hidden)
        {
            info.WindowStyle = ProcessWindowStyle.Hidden;
            info.CreateNoWindow = true;
        }
        info.ArgumentList.Add("--data-root");
        info.ArgumentList.Add(dataRoot);
        return Process.Start(info)!;
    }
    private static Process Start(string dataRoot, bool presence = false)
    {
        var configPath = Path.Combine(dataRoot, "Config/appsettings.json");
        if (!File.Exists(configPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(Root, "src/Mosaic.Desktop/appsettings.json")))!;
            if (!presence)
            {
                config["modules"] = JsonSerializer.SerializeToElement(config["modules"].Deserialize<string[]>()!.Where(id => id != "desktop-presence"));
                config["providers"] = JsonSerializer.SerializeToElement(config["providers"].Deserialize<Dictionary<string, string>>()!.Where(item => item.Value != "desktop-presence").ToDictionary());
            }
            File.WriteAllText(configPath, JsonSerializer.Serialize(config));
        }
        return StartExisting(dataRoot);
    }
    private static async Task UntilCondition(Func<bool> condition, string description)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            try { if (condition()) return; } catch (IOException) { } catch (JsonException) { }
            await Task.Delay(75);
        }
        throw new TimeoutException(description);
    }
    private static bool HasAppliedPresenceMigration(string configPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        return document.RootElement.TryGetProperty("appliedMigrations", out var migrations) &&
            migrations.EnumerateArray().Any(item => item.GetString() == "desktop-presence-v1");
    }
    private static async Task<T> Until<T>(Func<T?> get, string description) where T : class
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            try { if (get() is { } result) return result; }
            catch (ElementNotAvailableException) { }
            catch (System.Runtime.InteropServices.COMException) { }
            catch (InvalidOperationException) { }
            await Task.Delay(75);
        }
        throw new TimeoutException(description);
    }
    private static AutomationElement[] Windows(Process process) =>
        AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id))
            .Cast<AutomationElement>()
            .ToArray();
    // N59：新建/编辑任务改为独立弹窗，弹窗标题是「新建任务/编辑任务」。主窗口标题以 "Mosaic" 开头，
    // 编辑/新建已内嵌在任务页里：不再有独立编辑窗口，编辑器控件都在主窗口表面内，
    // EditorWindow 直接返回主窗口，EditorControl 与 Control 等价。
    private static AutomationElement? Window(Process process) =>
        Windows(process).FirstOrDefault(w => w.Current.Name.StartsWith("Mosaic", StringComparison.Ordinal));
    private static AutomationElement? EditorWindow(Process process) => Window(process);
    // N59：编辑弹窗是 ShowInTaskbar=False 的工具窗口（WS_EX_TOOLWINDOW），UIA 的
    // 桌面根节点不会把它列为子窗口。这里用 Win32 枚举进程的可见顶层 HWND，
    // 再按句柄取 UIA 元素，既覆盖主窗口也覆盖编辑弹窗/消息框。
    private static AutomationElement[] Surfaces(Process process)
    {
        var result = new List<AutomationElement>(Windows(process));
        var known = result.Select(element => element.Current.NativeWindowHandle).ToHashSet();
        var handles = new List<IntPtr>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out uint owner);
            if (owner == (uint)process.Id && IsWindowVisible(handle)) handles.Add(handle);
            return true;
        }, IntPtr.Zero);
        foreach (var handle in handles)
        {
            if (!known.Add((int)handle)) continue;
            try { if (AutomationElement.FromHandle(handle) is { } element) result.Add(element); }
            catch (Exception) { }
        }
        return result.ToArray();
    }
    private static AutomationElement? Id(AutomationElement parent, string id) => parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    private static AutomationElement? Name(AutomationElement parent, string name) => parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
    // 任务行的自动化名称是整行无障碍标签（标题 + 完成状态 + 附件/时间），不再等于标题；
    // 按名称找元素会命中行内 TextBlock（没有 SelectionItemPattern）。这里限定列表项控件类型。
    private static AutomationElement? TaskRow(AutomationElement window, string title) =>
        Id(window, "TaskList") is { } list
            ? list.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                .Cast<AutomationElement>()
                .FirstOrDefault(element => element.Current.Name.Contains(title, StringComparison.Ordinal))
            : null;
    // N62：月历任务按钮的 AutomationId 形如 CalendarTask_{任务Id}，按标题过滤即可定位格内/无日期区条目。
    private static AutomationElement? CalendarTask(AutomationElement window, string title) =>
        window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
            .Cast<AutomationElement>()
            .FirstOrDefault(element => element.Current.AutomationId.StartsWith("CalendarTask_", StringComparison.Ordinal)
                && element.Current.Name.Contains(title, StringComparison.Ordinal));
    private static Task<AutomationElement> CalendarTaskControl(Process process, string title) =>
        Until(() => Window(process) is { } w ? CalendarTask(w, title) : null, "Missing calendar task: " + title);
    private static DateOnly? PlannedDateValue(AutomationElement picker)
    {
        var value = ((ValuePattern)picker.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        return string.IsNullOrWhiteSpace(value) ? null : DateOnly.FromDateTime(DateTime.Parse(value, CultureInfo.CurrentCulture));
    }
    // 编辑器内嵌在任务页：打开时主窗口里存在 TaskTitle（编辑器折叠后不在 UIA 树里）。
    private static AutomationElement? EditorSurface(Process process) =>
        Window(process) is { } w && Id(w, "TaskTitle") is not null ? w : null;
    private static async Task<DateOnly?> PlannedDateNow(Process process) => PlannedDateValue(await EditorControl(process, "EditorPlannedDatePicker"));
    private static async Task WaitPlannedDate(Process process, DateOnly? expected)
    {
        var label = expected?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "无日期";
        await UntilCondition(() =>
        {
            try { return EditorSurface(process) is { } w && Id(w, "EditorPlannedDatePicker") is { } picker && PlannedDateValue(picker) == expected; }
            catch (Exception) { return false; }
        }, "Planned date did not become " + label);
    }
    private static Task WaitEditorClosed(Process process) =>
        UntilCondition(() => { try { return EditorSurface(process) is null; } catch (Exception) { return false; } }, "Editor did not close");
    // 编辑页不再显示操作按钮：保存走 Ctrl+S，归档/重新加载/删除走编辑器右键菜单
    // （右键点在编辑器状态徽标 ToggleTask 上：文本框会拦截右键弹出自己的编辑菜单）。
    private static async Task SaveEditor(Process process)
    {
        var window = Window(process) ?? throw new InvalidOperationException("Main window not found");
        SetForegroundWindow((nint)window.Current.NativeWindowHandle);
        (Id(window, "TaskTitle") ?? window).SetFocus();
        await Task.Delay(120);
        SendKey(0x11, false); SendKey(0x53, false); SendKey(0x53, true); SendKey(0x11, true);
        await Task.Delay(120);
    }
    private static async Task<AutomationElement> EditorMenuCommand(Process process, string id)
    {
        var window = Window(process) ?? throw new InvalidOperationException("Main window not found");
        var anchor = Id(window, "ToggleTask") ?? throw new InvalidOperationException("ToggleTask not found");
        SetForegroundWindow((nint)window.Current.NativeWindowHandle);
        var bounds = anchor.Current.BoundingRectangle;
        SetCursorPos((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
        await Task.Delay(150);
        SendMouse(0, 0, 8); SendMouse(0, 0, 16);
        // 不在这里发 Esc 关菜单：返回后调用方还要 Click 该菜单项，Esc 会先一步把菜单关掉导致点击落空。
        return await Until(() => Surfaces(process).Select(w => Id(w, id)).FirstOrDefault(e => e is not null),
            "Missing editor menu command: " + id + " | " + DumpWindows(process));
    }
    // N62：编辑弹窗关闭后 Process.MainWindowHandle 偶发失效（CloseMainWindow 返回 false），
    // 改为对主窗口元素发 WindowPattern.Close，仍是等价的用户关窗路径。
    private static async Task CloseMainWindow(Process process)
    {
        var window = Window(process) ?? throw new InvalidOperationException($"Main window not found (exited={process.HasExited}, handle={process.MainWindowHandle}) | " + DumpWindows(process));
        ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); Assert.Equal(0, process.ExitCode);
    }
    // Esc 返回任务列表（编辑器没有未保存修改时不再弹未保存确认）。
    private static async Task CloseEditor(Process process)
    {
        if (EditorSurface(process) is { } surface)
        {
            SetForegroundWindow((nint)surface.Current.NativeWindowHandle);
            (Id(surface, "TaskTitle") ?? surface).SetFocus();
            await Task.Delay(120);
            SendKey(0x1B, false); SendKey(0x1B, true);
        }
        await WaitEditorClosed(process);
    }
    // 日历格「+」只在鼠标悬停当天格时显示（Collapsed 不进 UIA 树），且 Border 不暴露 UIA 节点；
    // 用 CalendarGrid 的矩形按 7 列 × 6 行（周日开头，固定 42 格）换算当天格坐标。
    private static Rect CalendarDayBounds(AutomationElement window, DateOnly day)
    {
        var grid = Id(window, "CalendarGrid") ?? throw new InvalidOperationException("CalendarGrid not found");
        var rect = grid.Current.BoundingRectangle;
        var first = new DateOnly(day.Year, day.Month, 1);
        var index = ((int)first.DayOfWeek + 7) % 7 + day.Day - 1;
        var width = rect.Width / 7;
        var height = rect.Height / 6;
        return new Rect(rect.Left + index % 7 * width, rect.Top + index / 7 * height, width, height);
    }
    private static async Task HoverCalendarDay(Process process, DateOnly day)
    {
        SetForegroundWindow((nint)Window(process)!.Current.NativeWindowHandle);
        await Task.Delay(200);
        var cell = CalendarDayBounds(Window(process)!, day);
        SetCursorPos((int)(cell.Left + cell.Width / 2), (int)(cell.Top + cell.Height / 2));
        await Task.Delay(350);
    }
    // N62：拖拽必须走真实鼠标（WPF DoDragDrop 要越过系统拖拽阈值），InvokePattern 不会触发拖放。
    private static async Task DragCalendarTaskTo(Process process, string title, string targetDay)
    {
        var source = await CalendarTaskControl(process, title);
        var target = CalendarDayBounds(Window(process)!, DateOnly.ParseExact(targetDay, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        SetForegroundWindow((nint)Window(process)!.Current.NativeWindowHandle);
        await Task.Delay(200);
        var from = source.Current.BoundingRectangle;
        var to = target;
        var x = (int)(from.Left + from.Width / 2);
        var y = (int)(from.Top + from.Height / 2);
        await PointerGesture(x, y, (int)(to.Left + to.Width / 2) - x, (int)(to.Top + to.Height / 2) - y, steps: 12, stepMs: 45);
    }
    private static void Click(AutomationElement element) => ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    private static void Select(AutomationElement element) => ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    private static void Text(AutomationElement element, string value) => ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);
    private static Task<AutomationElement> Control(Process process, string id) => Until(() => Window(process) is { } w ? Id(w, id) : null, "Missing control: " + id);
    private static async Task<AutomationElement> EditorControl(Process process, string id)
    {
        try
        {
            return await Until(() => EditorWindow(process) is { } w ? Id(w, id) : null, "Missing editor control: " + id);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Missing editor control: " + id + " | " + DumpWindows(process));
        }
    }
    private static string DumpWindows(Process process)
    {
        var parts = new List<string>();
        foreach (var window in Surfaces(process))
        {
            try
            {
                var names = window.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "TaskTitle"))
                    .Cast<AutomationElement>().Select(e => e.Current.AutomationId);
                parts.Add($"'{window.Current.Name}' title='{window.Current.AutomationId}' off={window.Current.IsOffscreen} taskTitles=[{string.Join(",", names)}]");
            }
            catch (Exception ex) { parts.Add(ex.GetType().Name); }
        }
        return string.Join(" | ", parts);
    }
    private static Task<AutomationElement> Message(Process process, string text) => Until(() =>
        Surfaces(process)
            .SelectMany(w => w.FindAll(TreeScope.Descendants,
                new OrCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "TaskMessage"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "ListMessage")))
                .Cast<AutomationElement>())
            .FirstOrDefault(m => m.Current.Name.Contains(text, StringComparison.Ordinal)),
        "Missing message: " + text);
    // N38 驻留守卫：驻留（隐藏主窗口）前若有未保存内容会先弹三键 MessageBox（#32770）。
    // 注意：Win32 MessageBox 不出现在 UIA 桌面树（RootElement.FindFirst 拿不到 #32770），
    // 必须走 Win32 EnumWindows/GetDlgItem；按钮控件 ID：是(IDYES)=6、否(IDNO)=7、取消(IDCANCEL)=2。
    private static bool IsProcessDialogWindow(IntPtr handle, int processId)
    {
        _ = GetWindowThreadProcessId(handle, out uint owner);
        if (owner != (uint)processId) return false;
        var className = new StringBuilder(64);
        _ = GetClassName(handle, className, 64);
        return className.ToString().StartsWith("#32770", StringComparison.Ordinal);
    }
    private static IntPtr FindUnsavedDialog(int processId)
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (IsProcessDialogWindow(handle, processId) && IsWindowVisible(handle)) { found = handle; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    private static bool DialogStillOpen(int processId) => FindUnsavedDialog(processId) != IntPtr.Zero;
    // 给三键框发 BM_CLICK（Win32 消息点击，等价用户点击；UIA InvokePattern 对该对话框不可用）。
    private sealed record DialogHandle(IntPtr Value);
    private static async Task AnswerUnsavedDialog(Process process, int buttonId, string description)
    {
        // MessageBox 窗口先于子按钮出现，刚捕获 #32770 时 GetDlgItem 仍可能为 0，需轮询到按钮就绪。
        var button = await Until(() =>
        {
            var dialog = FindUnsavedDialog(process.Id);
            if (dialog == IntPtr.Zero) return null;
            var handle = GetDlgItem(dialog, buttonId);
            return handle != IntPtr.Zero ? new DialogHandle(handle) : null;
        }, "Missing unsaved dialog button: " + description);
        _ = SendMessage(button.Value, 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero);
        await UntilCondition(() => !DialogStillOpen(process.Id), "Unsaved dialog did not close: " + description);
    }
    // 默认关闭行为已是“退出应用”；驻留相关的烟雾用例必须先把设置写成 Reside 再启动，
    // 否则点 X 会直接退出，边缘入口不会出现。写入 Reside 前先记录一次性迁移标记，模拟
    // 用户在新版里显式选择驻留，避免启动时被旧默认值归位迁回 Exit。
    private static async Task SeedCloseBehavior(string dataRoot, string value, bool markMigrated = true)
    {
        await using var storage = new Mosaic.Storage.Sqlite.SqliteModule(new(Path.Combine(dataRoot, "Data/mosaic.sqlite")), new FloatingDiagnostics());
        await storage.ActivateAsync();
        await using var settings = new Mosaic.Settings.Sqlite.SettingsSqliteModule(new(storage.Session));
        await settings.ActivateAsync();
        if (markMigrated)
            Assert.True((await settings.Repository.InitializeAsync(new("desktop.closeBehavior.exit-default.v1", "desktop.closeBehavior", "Exit", Overwrite: true))).IsSuccess);
        Assert.True((await settings.Repository.SaveAsync(new Dictionary<string, object?> { ["desktop.closeBehavior"] = value })).IsSuccess);
    }
    private static async Task Close(Process process)
    {
        process.Refresh(); Assert.True(process.CloseMainWindow());
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); Assert.Equal(0, process.ExitCode);
    }
    private static void Cleanup(Process? process) { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); process?.Dispose(); }

    [Fact]
    public async Task Published_application_crud_reopen_and_single_instance()
    {
        var root = NewRoot(); Process? process = null;
        try
        {
            process = Start(root);
            // N60：任务页内可在列表与月历之间切换；先确认月历可达，再切回列表继续 CRUD。
            Click(await Control(process, "ViewToggleCalendar"));
            await Control(process, "CalendarMonthTitle");
            Click(await Control(process, "ViewToggleList"));
            // 编辑/新建内嵌在任务页里：点「新建任务」在页内打开编辑器，保存走 Ctrl+S，
            // 保存后编辑器保持打开并留在当前任务上，继续内联修改。
            Click(await Control(process, "NewTask"));
            var title = await EditorControl(process, "TaskTitle"); Text(title, "中文烟雾任务 😀");
            Text(await EditorControl(process, "TaskNotes"), "重启后应保留的备注"); await SaveEditor(process); await Message(process, "已保存");
            await Until(() => Window(process) is { } w && TaskRow(w, "中文烟雾任务 😀") is not null ? new object() : null, "Created task not found");
            var editTitle = await EditorControl(process, "TaskTitle");
            await Until(() => ((ValuePattern)editTitle.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == "中文烟雾任务 😀" ? new object() : null, "Editor did not load");
            Text(editTitle, "编辑后的任务"); await SaveEditor(process); await Message(process, "已保存");
            await Until(() => Window(process) is { } w && TaskRow(w, "编辑后的任务") is not null ? new object() : null, "Edited task not found");
            Click(await EditorControl(process, "ToggleTask")); await Message(process, "已标记完成");
            Click(await EditorControl(process, "ToggleTask")); await Message(process, "已恢复");
            using (var secondary = Start(root + Path.DirectorySeparatorChar)) { await secondary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); Assert.Equal(0, secondary.ExitCode); }
            Assert.False(process.HasExited);
            await Close(process); process.Dispose(); process = Start(root);
            var item = await Until(() => Window(process) is { } w ? TaskRow(w, "编辑后的任务") : null, "Persisted task not found");
            Select(item);
            await Until(() => EditorWindow(process) is { } w && Id(w, "TaskTitle") is { } t && ((ValuePattern)t.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == "编辑后的任务" ? new object() : null, "Editor did not load");
            Assert.Equal("重启后应保留的备注", ((ValuePattern)(await EditorControl(process, "TaskNotes")).GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            Click(await EditorMenuCommand(process, "DeleteTask"));
            var confirm = await Until(() => Surfaces(process).SelectMany(w => w.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "6")).Cast<AutomationElement>()).FirstOrDefault(), "Delete confirmation not found");
            Click(confirm); await Message(process, "已删除");
            await Close(process); process.Dispose(); process = null;
            Assert.True(File.Exists(Path.Combine(root, "Data/mosaic.sqlite")));
        }
        finally { Cleanup(process); }
    }

    [Fact]
    public async Task Calendar_planned_date_flow_end_to_end()
    {
        var root = NewRoot(); Process? process = null;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var dayOne = new DateOnly(today.Year, today.Month, 15);
        var dayTwo = new DateOnly(today.Year, today.Month, 16);
        var oneLabel = dayOne.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string plainTitle = "无日期任务";
        const string datedTitle = "带日期任务";
        var oldDpi = SetThreadDpiAwarenessContext(-4); GetCursorPos(out var originalPointer);
        try
        {
            process = Start(root);
            await Control(process, "NewTask");
            Click(await Control(process, "ViewToggleCalendar"));
            await Control(process, "CalendarMonthTitle");
            // 1. 普通新建：日期区可见但没有预填日期，也没有清除按钮。
            Click(await Control(process, "NewTask"));
            var picker = await EditorControl(process, "EditorPlannedDatePicker");
            Assert.False(picker.Current.IsOffscreen);
            Assert.Equal("", ((ValuePattern)picker.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            Assert.Null(Id(EditorWindow(process)!, "EditorClearPlannedDate"));
            Text(await EditorControl(process, "TaskTitle"), plainTitle);
            await SaveEditor(process);
            // 编辑器内嵌在任务页里：保存后保持打开，按编辑器内的保存成功提示确认落库。
            await Message(process, "已保存");
            await CloseEditor(process);
            // 无日期区默认收起：展开前月历里没有这条任务，展开后才出现（唯一渲染位置就是无日期区）。
            Assert.Null(CalendarTask(Window(process)!, plainTitle));
            Click(await Control(process, "CalendarNoDate"));
            Click(await CalendarTaskControl(process, plainTitle));
            await WaitPlannedDate(process, null);
            await CloseEditor(process);
            // 2. 格内「+」：悬停当天格才显示，点击后编辑器预填该格日期。
            await HoverCalendarDay(process, dayOne);
            Click(await Control(process, "CalendarAdd_" + oneLabel));
            await WaitPlannedDate(process, dayOne);
            Text(await EditorControl(process, "TaskTitle"), datedTitle);
            await SaveEditor(process);
            await Message(process, "已保存");
            await CloseEditor(process);
            await CalendarTaskControl(process, datedTitle);
            // 3. 页内编辑器改期：日期选择器改到另一天后保存，重新打开确认已持久化。
            Click(await CalendarTaskControl(process, datedTitle));
            Text(await EditorControl(process, "EditorPlannedDatePicker"), dayTwo.ToString("d", CultureInfo.CurrentCulture));
            await WaitPlannedDate(process, dayTwo);
            await SaveEditor(process);
            await Message(process, "已保存");
            await CloseEditor(process);
            Click(await CalendarTaskControl(process, datedTitle));
            await WaitPlannedDate(process, dayTwo);
            await CloseEditor(process);
            // 4. 拖拽改期：从 dayTwo 格拖到 dayOne 的格内「+」（Border 是唯一的 AllowDrop 祖先）。
            var moved = false;
            for (var attempt = 0; attempt < 3 && !moved; attempt++)
            {
                await DragCalendarTaskTo(process, datedTitle, oneLabel);
                await Task.Delay(600);
                Click(await CalendarTaskControl(process, datedTitle));
                moved = await PlannedDateNow(process) == dayOne;
                if (!moved) await CloseEditor(process);
            }
            Assert.True(moved, "拖拽改期未落到目标日期");
            // 5. 清除日期：保存后任务回到无日期区（该区此前已展开）。
            Click(await EditorControl(process, "EditorClearPlannedDate"));
            await WaitPlannedDate(process, null);
            await SaveEditor(process);
            await Message(process, "已保存");
            await CloseEditor(process);
            await CloseMainWindow(process); process.Dispose(); process = null;
            // 6. 落库与同步 payload 验收：日期已清除，sync_outbox 的 task 命令不含 planned 字段。
            await using (var storage = new Mosaic.Storage.Sqlite.SqliteModule(new(Path.Combine(root, "Data/mosaic.sqlite")), new FloatingDiagnostics()))
            {
                await storage.ActivateAsync();
                var tasks = await storage.Session.QueryAsync(new SqlStatement("SELECT title, planned_date_utc FROM tasks"));
                Assert.True(tasks.IsSuccess, tasks.Error?.Message);
                foreach (var title in new[] { plainTitle, datedTitle })
                {
                    var row = Assert.Single(tasks.Value, row => row.String("title") == title);
                    Assert.Null(row.Value(1));
                }
                var total = await storage.Session.QueryAsync(new SqlStatement("SELECT COUNT(*) FROM sync_outbox WHERE kind='task'"));
                Assert.True(total.IsSuccess, total.Error?.Message);
                Assert.True(total.Value[0].Int64("COUNT(*)") > 0);
                var datedPayloads = await storage.Session.QueryAsync(new SqlStatement("SELECT COUNT(*) FROM sync_outbox WHERE kind='task' AND lower(command_json) LIKE '%planned%'"));
                Assert.True(datedPayloads.IsSuccess, datedPayloads.Error?.Message);
                Assert.Equal(0, datedPayloads.Value[0].Int64("COUNT(*)"));
            }
        }
        finally { try { SendMouse(0, 0, 4); SetCursorPos(originalPointer.X, originalPointer.Y); SetThreadDpiAwarenessContext(oldDpi); } finally { Cleanup(process); } }
    }

    [Fact]
    public async Task Tasks_database_upgrade_from_007_keeps_legacy_task()
    {
        var root = NewRoot(); var path = Path.Combine(root, "Data/mosaic.sqlite"); var id = Guid.NewGuid();
        Process? process = null;
        try
        {
            process = Start(root);
            await Control(process, "NewTask");
            await Close(process); process.Dispose(); process = null;
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await using (var storage = new Mosaic.Storage.Sqlite.SqliteModule(new(path), new FloatingDiagnostics()))
            {
                await storage.ActivateAsync();
                // 把任务库退回 007：删掉 008 迁移记录、计划日期列与索引，再写入一条旧任务。
                foreach (var sql in new[]
                {
                    "DELETE FROM mosaic_migrations WHERE module_id='tasks-sqlite' AND version=8",
                    "DROP INDEX IF EXISTS ix_tasks_planned_date",
                    "ALTER TABLE tasks DROP COLUMN planned_date_utc"
                })
                {
                    var step = await storage.Session.ExecuteAsync(new SqlStatement(sql));
                    Assert.True(step.IsSuccess, step.Error?.Message);
                }
                var insert = await storage.Session.ExecuteAsync(new SqlStatement(
                    "INSERT INTO tasks(id,title,notes,completed,created_at,updated_at,revision,completed_at,archived_at,restored_at) VALUES($id,$title,'迁移前备注',0,$now,$now,1,NULL,NULL,NULL)",
                    new Dictionary<string, object?> { ["$id"] = id.ToString(), ["$title"] = "升级前旧任务", ["$now"] = now }));
                Assert.True(insert.IsSuccess, insert.Error?.Message);
                var columns = await storage.Session.QueryAsync(new SqlStatement("PRAGMA table_info(tasks)"));
                Assert.True(columns.IsSuccess, columns.Error?.Message);
                Assert.DoesNotContain(columns.Value, row => row.String("name") == "planned_date_utc");
            }
            // 旧库启动后 008 自动补齐，旧任务仍在列表里，且没有计划日期。
            process = Start(root);
            var legacy = await Until(() => Window(process) is { } w ? TaskRow(w, "升级前旧任务") : null, "Legacy task missing after 008 upgrade");
            Select(legacy);
            await WaitPlannedDate(process, null);
            await CloseEditor(process);
            Assert.False(process.HasExited, "Process exited after closing editor | " + DumpWindows(process));
            await CloseMainWindow(process); process.Dispose(); process = null;
            await using (var storage = new Mosaic.Storage.Sqlite.SqliteModule(new(path), new FloatingDiagnostics()))
            {
                await storage.ActivateAsync();
                var columns = await storage.Session.QueryAsync(new SqlStatement("PRAGMA table_info(tasks)"));
                Assert.True(columns.IsSuccess, columns.Error?.Message);
                Assert.Contains(columns.Value, row => row.String("name") == "planned_date_utc");
                var migrations = await storage.Session.QueryAsync(new SqlStatement("SELECT COUNT(*) FROM mosaic_migrations WHERE module_id='tasks-sqlite' AND version=8"));
                Assert.True(migrations.IsSuccess, migrations.Error?.Message);
                Assert.Equal(1, migrations.Value[0].Int64("COUNT(*)"));
                var tasks = await storage.Session.QueryAsync(new SqlStatement("SELECT title, planned_date_utc FROM tasks WHERE id=$id", new Dictionary<string, object?> { ["$id"] = id.ToString() }));
                Assert.True(tasks.IsSuccess, tasks.Error?.Message);
                Assert.Single(tasks.Value);
                Assert.Equal("升级前旧任务", tasks.Value[0].String("title"));
                Assert.Null(tasks.Value[0].Value(1));
            }
        }
        finally { Cleanup(process); }
    }

    [Fact]
    public async Task Presence_parks_keeps_draft_restores_on_second_launch_and_exits_explicitly()
    {
        var root = NewRoot(); await SeedCloseBehavior(root, "Reside");
        using var process = Start(root, presence: true);
        try
        {
            Click(await Control(process, "NewTask"));
            Text(await EditorControl(process, "TaskTitle"), "未保存的驻留草稿");
            process.Refresh(); Assert.True(process.CloseMainWindow());
            // N38 驻留守卫：驻留前必须先过页面守卫。草稿未保存时点 X 会先弹三键框，
            // 选「是（保存并离开）」落库后再驻留；草稿标题随任务保留，恢复后仍可断言。
            await AnswerUnsavedDialog(process, 6, "before first park");
            var edge = await Until(() => AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "PresenceEdge"))), "Missing edge entry");
            Click(await Until(() => Id(edge, "PresenceTrigger"), "Missing overview trigger"));
            var popup = await Until(() => AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "PresencePopup"))), "Missing task overview");
            Assert.Null(Id(popup, "TaskTitle"));
            Click(await Until(() => Id(popup, "PresenceRestore"), "Missing restore control"));
            // 保存并驻留后弹窗已关闭；恢复后重新选中任务打开弹窗断言草稿标题。
            Select(await Until(() => Window(process) is { } w ? TaskRow(w, "未保存的驻留草稿") : null, "Persisted draft not found"));
            Assert.Equal("未保存的驻留草稿", ((ValuePattern)(await EditorControl(process, "TaskTitle")).GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            using (var secondary = Start(root, presence: true)) await secondary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            // 清空已保存任务的标题同样属于未保存修改：点 X 先弹三键框，选「否（放弃）」
            // 把编辑器重置回已保存内容后再驻留。
            Text(await EditorControl(process, "TaskTitle"), "");
            process.Refresh(); Assert.True(process.CloseMainWindow());
            await AnswerUnsavedDialog(process, 7, "before second park");
            edge = await Until(() => AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "PresenceEdge"))), "Missing second edge entry");
            Click(await Until(() => Id(edge, "PresenceTrigger"), "Missing second overview trigger"));
            popup = await Until(() => AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "PresencePopup"))), "Missing second overview");
            Click(await Until(() => Id(popup, "PresenceMore"), "Missing overview more control"));
            var exit = await Until(() => AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "PresenceExit")), "Missing exit menu");
            Click(exit);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, process.ExitCode);
        }
        finally { Cleanup(process); }
    }

    [Fact]
    public async Task Default_close_exits_instead_of_parking()
    {
        var root = NewRoot(); using var process = Start(root, presence: true);
        try
        {
            // N59：编辑器是独立弹窗，启动就绪以主窗口「新建任务」按钮为准。
            await Control(process, "NewTask");
            process.Refresh(); Assert.True(process.CloseMainWindow());
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, process.ExitCode);
            await UntilCondition(() => AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "PresenceEdge"))) is null, "Edge entry survived close");
        }
        finally { Cleanup(process); }
    }

    [Fact]
    public async Task Legacy_persisted_reside_default_closes_app_instead_of_parking()
    {
        // 旧库在未记录迁移标记时存着旧默认值 Reside；首次启动应归位为 Exit，点 X 直接退出。
        var root = NewRoot(); await SeedCloseBehavior(root, "Reside", markMigrated: false);
        using var process = Start(root, presence: true);
        try
        {
            await Control(process, "NewTask");
            process.Refresh(); Assert.True(process.CloseMainWindow());
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, process.ExitCode);
        }
        finally { Cleanup(process); }
    }

    [Theory]
    [InlineData("top-level")]
    [InlineData("host-overrides")]
    [InlineData("host-module-only")]
    [InlineData("host-provider-only")]
    [InlineData("already-migrated-disabled")]
    [InlineData("invalid-not-rewritten")]
    public async Task Configuration_presence_migration_is_validated_persisted_and_one_time(string scenario)
    {
        var root = NewRoot();
        var configDirectory = Path.Combine(root, "Config");
        Directory.CreateDirectory(configDirectory);
        var configPath = Path.Combine(configDirectory, "appsettings.json");
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            File.ReadAllText(Path.Combine(Root, "src/Mosaic.Desktop/appsettings.json")))!;
        var modules = config["modules"].Deserialize<string[]>()!
            .Where(id => scenario is "already-migrated-disabled" or "invalid-not-rewritten" || id != "desktop-presence")
            .ToArray();
        var providers = config["providers"].Deserialize<Dictionary<string, string>>()!
            .Where(item => scenario == "already-migrated-disabled"
                ? item.Key != "desktop.presence@1"
                : item.Key is not "presence.tasks-view@1" and not "desktop.presence@1")
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        config["modules"] = JsonSerializer.SerializeToElement(modules);
        config["providers"] = JsonSerializer.SerializeToElement(providers);
        if (scenario is "top-level" or "host-overrides" or "host-module-only" or "host-provider-only" or "invalid-not-rewritten")
            config.Remove("appliedMigrations");
        if (scenario is "host-overrides" or "host-module-only" or "host-provider-only")
        {
            var settings = new Dictionary<string, object?>();
            if (scenario is "host-overrides" or "host-module-only") settings["host.modules"] = modules;
            if (scenario is "host-overrides" or "host-provider-only") settings["host.providers"] = providers;
            config["settings"] = JsonSerializer.SerializeToElement(settings);
        }
        if (scenario == "invalid-not-rewritten")
            config["storage"] = JsonSerializer.SerializeToElement(new
            {
                engine = "sqlite",
                location = "local-app-data",
                filename = "../escape.sqlite"
            });
        var seededMigrations = config.TryGetValue("appliedMigrations", out var seededMarkers)
            ? seededMarkers.EnumerateArray().Select(item => item.GetString()).ToArray()
            : [];
        File.WriteAllText(configPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
        var original = File.ReadAllText(configPath);
        Process? process = null;
        try
        {
            process = StartExisting(root, hidden: true);
            if (scenario == "invalid-not-rewritten")
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                Assert.Equal(original, File.ReadAllText(configPath));
                Assert.False(File.Exists(configPath + ".pre-migration"));
                return;
            }
            if (scenario == "already-migrated-disabled")
            {
                // Every migration marker shipped with the app is already present, so no migration may
                // run again and no marker may be appended; the only permitted change is the startup
                // self-heal re-adding desktop.presence@1 from the enabled desktop-presence module.
                await UntilCondition(() => File.ReadAllText(configPath).Contains("desktop.presence@1", StringComparison.Ordinal),
                    "Startup repair did not add the desktop.presence@1 binding");
                using var healedDocument = JsonDocument.Parse(File.ReadAllText(configPath));
                Assert.Equal("desktop-presence",
                    healedDocument.RootElement.GetProperty("providers").GetProperty("desktop.presence@1").GetString());
                var applied = healedDocument.RootElement.GetProperty("appliedMigrations")
                    .EnumerateArray().Select(item => item.GetString()).ToArray();
                Assert.Equal(seededMigrations, applied);
                return;
            }

            await UntilCondition(() => HasAppliedPresenceMigration(configPath), "Presence migration was not persisted");
            using var migratedDocument = JsonDocument.Parse(File.ReadAllText(configPath));
            var migratedRoot = migratedDocument.RootElement;
            var hasModuleOverride = scenario is "host-overrides" or "host-module-only";
            var hasProviderOverride = scenario is "host-overrides" or "host-module-only" or "host-provider-only";
            var moduleScope = hasModuleOverride ? migratedRoot.GetProperty("settings") : migratedRoot;
            var providerScope = hasProviderOverride ? migratedRoot.GetProperty("settings") : migratedRoot;
            var enabledModules = moduleScope.GetProperty(hasModuleOverride ? "host.modules" : "modules")
                .EnumerateArray()
                .Select(item => item.GetString())
                .ToArray();
            var effectiveProviders = providerScope.GetProperty(hasProviderOverride ? "host.providers" : "providers");
            Assert.Contains("desktop-presence", enabledModules);
            Assert.Equal("tasks-ui", effectiveProviders.GetProperty("presence.tasks-view@1").GetString());
            Assert.Equal("desktop-presence", effectiveProviders.GetProperty("desktop.presence@1").GetString());
            if (hasModuleOverride)
                Assert.DoesNotContain("desktop-presence", migratedRoot.GetProperty("modules").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(original, File.ReadAllText(configPath + ".pre-migration"));
        }
        finally { Cleanup(process); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_summary_migration_updates_the_effective_layer_once(bool overrides)
    {
        var root = NewRoot();
        var configPath = Path.Combine(root, "Config/appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(Root, "src/Mosaic.Desktop/appsettings.json")))!;
        var modules = config["modules"].Deserialize<string[]>()!.Where(id => id != "release-summary").ToArray();
        var providers = config["providers"].Deserialize<Dictionary<string,string>>()!.Where(item => item.Key is not "tasks.create-once@1" and not "release.summary@1").ToDictionary();
        config["modules"] = JsonSerializer.SerializeToElement(modules);
        config["providers"] = JsonSerializer.SerializeToElement(providers);
        config["appliedMigrations"] = JsonSerializer.SerializeToElement(new[] { "desktop-presence-v1" });
        if (overrides) config["settings"] = JsonSerializer.SerializeToElement(new Dictionary<string,object> { ["host.modules"] = modules, ["host.providers"] = providers });
        File.WriteAllText(configPath, JsonSerializer.Serialize(config));
        using var process = StartExisting(root, hidden: true);
        try
        {
            await UntilCondition(() => File.ReadAllText(configPath).Contains("release-summary-v1", StringComparison.Ordinal), "Summary migration not persisted");
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            var scope = overrides ? doc.RootElement.GetProperty("settings") : doc.RootElement;
            Assert.Contains("release-summary", scope.GetProperty(overrides ? "host.modules" : "modules").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal("tasks-core", scope.GetProperty(overrides ? "host.providers" : "providers").GetProperty("tasks.create-once@1").GetString());
            Assert.True(File.Exists(configPath + ".pre-migration"));
        }
        finally { Cleanup(process); }
    }

    [Fact]
    public async Task Published_ai_chat_and_ai_mcp_settings_pages_render()
    {
        var root = NewRoot(); Process? process = null;
        try
        {
            process = Start(root);
            var window = await Until(() => Window(process), "Main window not found");
            Click(await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, "AI 聊天"))), "Missing AI chat navigation"));
            await Control(process, "AiChatInput");
            await Control(process, "AiChatSend");
            await Control(process, "AiChatNotConfigured");
            Click(await Control(process, "AiChatConnectApi"));
            Text(await Control(process, "AiBaseUrlBox"), "https://api.example.com/v1");
            Text(await Control(process, "AiApiKeyBox"), "sk-smoke");
            Text(await Control(process, "AiModelBox"), "gpt-smoke");
            Click(await Control(process, "AiSaveButton"));
            await UntilCondition(() => Window(process) is { } current && Id(current, "AiChatInput") is not null
                && Id(current, "AiChatNotConfigured") is null, "AI chat did not return after saving API settings");
            Click(await Control(process, "AiChatOpenSettings"));
            Click(await Control(process, "AiSettingsMcpTab"));
            var inlineEndpoint = await Control(process, "AiMcpEndpointBox");
            Assert.Contains("/mcp", ((ValuePattern)inlineEndpoint.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            Click(await Control(process, "AiChatCloseSettings"));
            await Control(process, "AiChatInput");

            Click(await Until(() => Window(process)!.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, "设置"))), "Missing settings navigation"));
            var section = await Until(() => Window(process)!.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>()
                .FirstOrDefault(button => (button.Current.Name ?? string.Empty).Contains("AI 与 MCP", StringComparison.Ordinal)),
                "Missing AI settings section");
            Click(section);
            await Control(process, "AiBaseUrlBox");
            var endpoint = await Control(process, "AiMcpEndpointBox");
            var value = ((ValuePattern)endpoint.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
            Assert.Contains("/mcp", value);
            Assert.StartsWith("http://127.0.0.1:", value);
        }
        finally { Cleanup(process); }
    }

    [Theory]
    [InlineData("top")]
    [InlineData("both")]
    [InlineData("modules")]
    [InlineData("providers")]
    public async Task Auth_sync_migration_binds_the_task_transfer_capabilities(string scenario)
    {
        // 0.16.0/0.16.1 shipped an auth-sync-v1 migration that registered the auth/sync modules but
        // never bound tasks.transfer-repository@1 / tasks.transfer@1, so every installation upgraded
        // from ≤0.15.3 failed to start with "Provider binding is missing or incompatible:
        // tasks.transfer-repository@1". This replays that exact 0.15.3-shaped configuration.
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var modules=config["modules"].Deserialize<string[]>()!
            .Where(id=>id is not ("auth-http" or "auth-windows" or "auth-core" or "sync-http" or "sync-core" or "auth-ui"))
            .ToArray();
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!
            .Where(item=>!item.Key.StartsWith("auth.",StringComparison.Ordinal)&&!item.Key.StartsWith("sync.",StringComparison.Ordinal))
            .ToDictionary();
        providers.Remove("tasks.transfer-repository@1");providers.Remove("tasks.transfer@1");
        config["modules"]=JsonSerializer.SerializeToElement(modules);
        config["providers"]=JsonSerializer.SerializeToElement(providers);
        config["appliedMigrations"]=JsonSerializer.SerializeToElement(new[]{"desktop-presence-v1","release-summary-v1","floating-windows-v1"});
        var settings=new Dictionary<string,object>();
        if(scenario is "both" or "modules")settings["host.modules"]=modules;
        if(scenario is "both" or "providers")settings["host.providers"]=providers;
        config["settings"]=JsonSerializer.SerializeToElement(settings);
        File.WriteAllText(path,JsonSerializer.Serialize(config));var before=File.ReadAllText(path);
        using var process=StartExisting(root,hidden:true);
        try
        {
            await UntilCondition(()=>File.ReadAllText(path).Contains("auth-sync-v1",StringComparison.Ordinal),"Auth-sync migration not persisted");
            using var doc=JsonDocument.Parse(File.ReadAllText(path));var json=doc.RootElement;
            var moduleScope=scenario is "both" or "modules"?json.GetProperty("settings"):json;
            var providerScope=scenario is "both" or "modules" or "providers"?json.GetProperty("settings"):json;
            var actual=moduleScope.GetProperty(scenario is "both" or "modules"?"host.modules":"modules").EnumerateArray().Select(item=>item.GetString()).ToArray();
            Assert.Contains("sync-core",actual);Assert.Contains("auth-ui",actual);
            var effective=providerScope.GetProperty(scenario is "both" or "modules" or "providers"?"host.providers":"providers");
            Assert.Equal("tasks-sqlite",effective.GetProperty("tasks.transfer-repository@1").GetString());
            Assert.Equal("tasks-core",effective.GetProperty("tasks.transfer@1").GetString());
            Assert.Equal("auth-http",effective.GetProperty("auth.transport@1").GetString());
            Assert.Equal("sync-http",effective.GetProperty("sync.transport@1").GetString());
            Assert.Equal(before,File.ReadAllText(path+".pre-migration"));
            // The migrated configuration must actually start: previously ModuleGraph.Resolve rejected it.
            await UntilCondition(() => !process.HasExited && !string.IsNullOrEmpty(process.MainWindowTitle), "Process exited after auth-sync migration");
        }
        finally{Cleanup(process);}
    }

    [Theory]
    [InlineData("top")]
    [InlineData("both")]
    [InlineData("modules")]
    [InlineData("providers")]
    public async Task Startup_repairs_capability_bindings_missing_from_an_upgraded_configuration(string scenario)
    {
        // The binding repair runs on every launch, independent of migration markers, so a module
        // upgrade that adds a Provided capability can no longer brick existing installations (the
        // 0.16.0 tasks.transfer-* incident). Every migration is already marked applied here: only
        // the always-on repair may fill the gaps.
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var modules=config["modules"].Deserialize<string[]>()!;
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!;
        providers.Remove("tasks.transfer-repository@1");providers.Remove("tasks.transfer@1");providers.Remove("sync.api@1");
        config["providers"]=JsonSerializer.SerializeToElement(providers);
        var settings=new Dictionary<string,object>();
        if(scenario is "both" or "modules")settings["host.modules"]=modules;
        if(scenario is "both" or "providers")settings["host.providers"]=providers;
        config["settings"]=JsonSerializer.SerializeToElement(settings);
        File.WriteAllText(path,JsonSerializer.Serialize(config));var before=File.ReadAllText(path);
        using var process=StartExisting(root,hidden:true);
        try
        {
            await UntilCondition(()=>File.ReadAllText(path).Contains("tasks.transfer-repository@1",StringComparison.Ordinal),"Provider binding repair not persisted");
            using var doc=JsonDocument.Parse(File.ReadAllText(path));var json=doc.RootElement;
            var effective=scenario is "both" or "modules" or "providers"
                ? json.GetProperty("settings").GetProperty("host.providers")
                : json.GetProperty("providers");
            Assert.Equal("tasks-sqlite",effective.GetProperty("tasks.transfer-repository@1").GetString());
            Assert.Equal("tasks-core",effective.GetProperty("tasks.transfer@1").GetString());
            Assert.Equal("sync-core",effective.GetProperty("sync.api@1").GetString());
            Assert.Equal(before,File.ReadAllText(path+".pre-migration"));
            await UntilCondition(() => !process.HasExited && !string.IsNullOrEmpty(process.MainWindowTitle), "Process exited after provider binding repair");
        }
        finally{Cleanup(process);}
    }

    [Theory]
    [InlineData("top")]
    [InlineData("both")]
    [InlineData("modules")]
    [InlineData("providers")]
    public void Maintenance_migration_registers_the_page_and_its_bindings(string scenario)
    {
        // 0.16.6 and earlier have neither maintenance-ui nor the storage.relocation/app.maintenance
        // bindings. storage-sqlite now also provides storage.relocation@1, so an upgraded install
        // without the binding would fail ModuleGraph.Resolve at startup.
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var modules=config["modules"].Deserialize<string[]>()!.Where(id=>id!="maintenance-ui").ToArray();
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!
            .Where(item=>item.Key is not ("storage.relocation@1" or "app.maintenance@1")).ToDictionary();
        config["modules"]=JsonSerializer.SerializeToElement(modules);
        config["providers"]=JsonSerializer.SerializeToElement(providers);
        config["appliedMigrations"]=JsonSerializer.SerializeToElement(new[]{"desktop-presence-v1","release-summary-v1","floating-windows-v1","auth-sync-v1"});
        var settings=new Dictionary<string,object>();
        if(scenario is "both" or "modules")settings["host.modules"]=modules;
        if(scenario is "both" or "providers")settings["host.providers"]=providers;
        config["settings"]=JsonSerializer.SerializeToElement(settings);
        File.WriteAllText(path,JsonSerializer.Serialize(config));

        var configuration=AppConfiguration.Load(new AppPaths(root));

        var effectiveModules=configuration.Settings!.TryGetValue("host.modules",out var moduleOverride)
            ? moduleOverride.Deserialize<string[]>()!
            : configuration.Modules;
        var effectiveProviders=configuration.Settings!.TryGetValue("host.providers",out var providerOverride)
            ? providerOverride.Deserialize<Dictionary<string,string>>()!
            : configuration.Providers;
        Assert.Contains("maintenance-ui",effectiveModules);
        Assert.Equal("storage-sqlite",effectiveProviders["storage.relocation@1"]);
        Assert.Equal("maintenance-ui",effectiveProviders["app.maintenance@1"]);
        Assert.Contains("maintenance-v1",configuration.AppliedMigrations!);
        using var document=JsonDocument.Parse(File.ReadAllText(path));var json=document.RootElement;
        var moduleScope=scenario is "both" or "modules"?json.GetProperty("settings").GetProperty("host.modules"):json.GetProperty("modules");
        var providerScope=scenario is "top"?json.GetProperty("providers"):json.GetProperty("settings").GetProperty("host.providers");
        Assert.Contains("maintenance-ui",moduleScope.EnumerateArray().Select(item=>item.GetString()));
        Assert.Equal("storage-sqlite",providerScope.GetProperty("storage.relocation@1").GetString());
        Assert.Equal("maintenance-ui",providerScope.GetProperty("app.maintenance@1").GetString());
        Assert.Contains("maintenance-v1",json.GetProperty("appliedMigrations").EnumerateArray().Select(item=>item.GetString()));
        Assert.True(File.Exists(path+".pre-migration"));
    }

    [Fact]
    public void Healthy_configuration_keeps_its_bindings_and_file_untouched()
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original=File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json"));
        File.WriteAllText(path,original);
        var configuration=AppConfiguration.Load(new AppPaths(root));
        Assert.Equal("tasks-sqlite",configuration.Providers["tasks.transfer-repository@1"]);
        Assert.Equal(original,File.ReadAllText(path));
        Assert.False(File.Exists(path+".pre-migration"));
    }

    [Fact]
    public void Repair_preserves_explicit_bindings_and_skips_disabled_modules()
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var modules=config["modules"].Deserialize<string[]>()!
            .Where(id=>id is not ("auth-http" or "auth-windows" or "auth-core" or "sync-http" or "sync-core" or "auth-ui")).ToArray();
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!
            .Where(item=>!item.Key.StartsWith("auth.",StringComparison.Ordinal)&&!item.Key.StartsWith("sync.",StringComparison.Ordinal)).ToDictionary();
        providers.Remove("tasks.changes@1");
        config["modules"]=JsonSerializer.SerializeToElement(modules);
        config["providers"]=JsonSerializer.SerializeToElement(providers);
        File.WriteAllText(path,JsonSerializer.Serialize(config));
        var configuration=AppConfiguration.Load(new AppPaths(root));
        Assert.Equal("tasks-core",configuration.Providers["tasks.changes@1"]);
        Assert.Equal("floating-windows-sqlite",configuration.Providers["floating.repository@1"]);
        // Capabilities of modules the user disabled must not gain orphan bindings.
        Assert.DoesNotContain("auth.transport@1",configuration.Providers.Keys);
        Assert.DoesNotContain("sync.api@1",configuration.Providers.Keys);
        using var doc=JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("tasks-core",doc.RootElement.GetProperty("providers").GetProperty("tasks.changes@1").GetString());
    }

    [Fact]
    public void Inspection_accepts_a_healthy_configuration_without_writing()
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original=File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json"));
        File.WriteAllText(path,original);

        var report=AppConfiguration.Inspect(new AppPaths(root));

        Assert.True(report.IsHealthy,string.Join(" | ",report.Issues));
        Assert.Empty(report.Issues);
        // The maintenance page relies on a check that never rewrites what it inspects.
        Assert.Equal(original,File.ReadAllText(path));
        Assert.False(File.Exists(path+".pre-migration"));
    }

    [Fact]
    public void Inspection_reports_a_binding_that_startup_repair_cannot_fix()
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!;
        providers["tasks.transfer@1"]="missing-provider";
        config["providers"]=JsonSerializer.SerializeToElement(providers);
        File.WriteAllText(path,JsonSerializer.Serialize(config));
        var before=File.ReadAllText(path);

        var report=AppConfiguration.Inspect(new AppPaths(root));

        Assert.False(report.IsHealthy);
        Assert.Contains(report.Issues,issue=>issue.Contains("tasks.transfer@1",StringComparison.Ordinal));
        Assert.Equal(before,File.ReadAllText(path));
    }

    [Fact]
    public void Inspection_reports_pending_migrations_and_invalid_configuration_files()
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        Assert.False(AppConfiguration.Inspect(new AppPaths(root)).IsHealthy); // no file at all

        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        config["appliedMigrations"]=JsonSerializer.SerializeToElement(Array.Empty<string>());
        File.WriteAllText(path,JsonSerializer.Serialize(config));
        var pending=AppConfiguration.Inspect(new AppPaths(root));
        Assert.False(pending.IsHealthy);
        Assert.Contains(pending.Issues,issue=>issue.Contains("maintenance-v1",StringComparison.Ordinal));

        File.WriteAllText(path,"{ not json");
        Assert.False(AppConfiguration.Inspect(new AppPaths(root)).IsHealthy);
    }

    [Theory]
    [InlineData("top")]
    [InlineData("both")]
    [InlineData("modules")]
    [InlineData("providers")]
    [InlineData("disabled")]
    [InlineData("empty")]
    public async Task Floating_configuration_migration_updates_effective_layer_once(string scenario)
    {
        var root=NewRoot();var path=Path.Combine(root,"Config/appsettings.json");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(Root,"src/Mosaic.Desktop/appsettings.json")))!;
        var modules=config["modules"].Deserialize<string[]>()!.Where(id=>id is not "floating-windows" and not "floating-windows-sqlite").ToArray();
        var providers=config["providers"].Deserialize<Dictionary<string,string>>()!.Where(item=>!item.Key.StartsWith("floating.",StringComparison.Ordinal)&&item.Key!="tasks.changes@1").ToDictionary();
        config["modules"]=JsonSerializer.SerializeToElement(scenario=="empty"?Array.Empty<string>():modules);
        config["providers"]=JsonSerializer.SerializeToElement(scenario=="empty"?new Dictionary<string,string>():providers);
        // "disabled" 验证 floating 已迁移且模块被禁用时文件不再被改写，因此其余迁移标记也必须全部就绪。
        config["appliedMigrations"]=JsonSerializer.SerializeToElement(scenario=="disabled"?new[]{"desktop-presence-v1","release-summary-v1","floating-windows-v1","auth-sync-v1","maintenance-v1","task-sync-store-v1","ai-assistant-v1"}:new[]{"desktop-presence-v1","release-summary-v1"});
        if(scenario=="disabled") {providers["tasks.changes@1"]="tasks-core";providers["floating.task-content@1"]="tasks-ui";providers["floating.detach-source@1"]="tasks-ui";config["providers"]=JsonSerializer.SerializeToElement(providers);}
        var settings=new Dictionary<string,object>();
        if(scenario is "both" or "modules")settings["host.modules"]=modules;
        if(scenario is "both" or "providers")settings["host.providers"]=providers;
        config["settings"]=JsonSerializer.SerializeToElement(settings);
        File.WriteAllText(path,JsonSerializer.Serialize(config));var before=File.ReadAllText(path);
        using var process=StartExisting(root,hidden:true);
        try
        {
            await UntilCondition(()=>File.ReadAllText(path).Contains("floating-windows-v1",StringComparison.Ordinal),"Floating migration not persisted");
            if(scenario=="disabled"){await Task.Delay(500);Assert.Equal(before,File.ReadAllText(path));return;}
            using var doc=JsonDocument.Parse(File.ReadAllText(path));var json=doc.RootElement;
            var moduleScope=scenario is "both" or "modules"?json.GetProperty("settings"):json;
            var providerScope=scenario is "both" or "modules" or "providers"?json.GetProperty("settings"):json;
            var actual=moduleScope.GetProperty(scenario is "both" or "modules"?"host.modules":"modules").EnumerateArray().Select(item=>item.GetString()).ToArray();
            if(scenario=="empty"){Assert.Empty(actual);Assert.False(File.Exists(Path.Combine(root,"Data/mosaic.sqlite")));return;}
            Assert.Contains("floating-windows",actual);Assert.Contains("floating-windows-sqlite",actual);
            Assert.Equal("tasks-core",providerScope.GetProperty(scenario is "both" or "modules" or "providers"?"host.providers":"providers").GetProperty("tasks.changes@1").GetString());
            Assert.Equal(before,File.ReadAllText(path+".pre-migration"));
        }
        finally{Cleanup(process);}
    }

    private sealed class FloatingDiagnostics:Mosaic.Contracts.IDiagnosticSink{public void Report(string correlationId,Exception exception){}}
    [Fact]
    public async Task Floating_published_restore_normal_exit_and_user_close_round_trip()
    {
        var root=NewRoot();var path=Path.Combine(root,"Data/mosaic.sqlite");var id=Guid.NewGuid();
        var reference=new Mosaic.FloatingWindows.Contracts.FloatingContentReference("tasks-ui",id.ToString("D"));
        await using(var storage=new Mosaic.Storage.Sqlite.SqliteModule(new(path),new FloatingDiagnostics()))
        {
            await storage.ActivateAsync();await using var tasks=new Mosaic.Tasks.Sqlite.TasksSqliteModule(storage.Session);await tasks.ActivateAsync();
            var now=DateTimeOffset.UtcNow;Assert.True((await tasks.Repository.InsertAsync(new(id,"悬浮恢复烟雾任务","可复制备注",false,now,now,1))).IsSuccess);
            await using var windows=new Mosaic.FloatingWindows.Sqlite.FloatingWindowsSqliteModule(storage.Session);await windows.ActivateAsync();
            Assert.True((await windows.Repository.SaveAsync(new(reference,true,Mosaic.FloatingWindows.Contracts.FloatingDisplayMode.Compact,320,320,360,"unplugged monitor",24,24,true,1),0)).IsSuccess);
        }
        AutomationElement? Main(Process process)=>AutomationElement.RootElement.FindAll(TreeScope.Children,new PropertyCondition(AutomationElement.ProcessIdProperty,process.Id)).Cast<AutomationElement>().FirstOrDefault(window=>window.Current.Name.StartsWith("Mosaic v",StringComparison.Ordinal));
        AutomationElement? Floating(Process process)=>AutomationElement.RootElement.FindFirst(TreeScope.Children,new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty,process.Id),new PropertyCondition(AutomationElement.AutomationIdProperty,"FloatingWindow")));
        Process? process=null;
        try
        {
            process=Start(root);var main=await Until(()=>Main(process),"Missing main window");await Until(()=>Floating(process),"Missing restored window");
            ((WindowPattern)main.GetCurrentPattern(WindowPattern.Pattern)).Close();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal(0,process.ExitCode);process.Dispose();
            process=Start(root);main=await Until(()=>Main(process),"Missing second main");var floating=await Until(()=>Floating(process),"Normal exit lost restoration");
            Click(Id(floating,"FloatingClose")!);await UntilCondition(()=>Floating(process) is null,"Floating close did not remove window");
            ((WindowPattern)main.GetCurrentPattern(WindowPattern.Pattern)).Close();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal(0,process.ExitCode);process.Dispose();
            process=Start(root);main=await Until(()=>Main(process),"Missing third main");Assert.Null(Floating(process));
            ((WindowPattern)main.GetCurrentPattern(WindowPattern.Pattern)).Close();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal(0,process.ExitCode);
        }
        finally{Cleanup(process);}
        await using(var storage=new Mosaic.Storage.Sqlite.SqliteModule(new(path),new FloatingDiagnostics()))
        {
            await storage.ActivateAsync();await using var tasks=new Mosaic.Tasks.Sqlite.TasksSqliteModule(storage.Session);await tasks.ActivateAsync();Assert.NotNull((await tasks.Repository.FindAsync(id)).Value);
            await using var windows=new Mosaic.FloatingWindows.Sqlite.FloatingWindowsSqliteModule(storage.Session);await windows.ActivateAsync();Assert.False(Assert.Single((await windows.Repository.LoadAsync()).Value).IsOpen);
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("backend")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("duplicate")]
    [InlineData("disabled-provider")]
    [InlineData("traversal")]
    public async Task Disabled_and_invalid_configurations_do_not_create_task_views(string scenario)
    {
        var root = NewRoot(); Directory.CreateDirectory(Path.Combine(root, "Config"));
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(Root, "src/Mosaic.Desktop/appsettings.json")))!;
        if (scenario == "empty")
        {
            config["modules"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
            config["providers"] = JsonSerializer.SerializeToElement(new Dictionary<string, string>());
        }
        if (scenario == "backend")
        {
            var enabled = new[] { "storage-sqlite", "settings-sqlite", "settings-core", "tasks-sqlite", "tasks-core" };
            config["modules"] = JsonSerializer.SerializeToElement(enabled);
            config["providers"] = JsonSerializer.SerializeToElement(config["providers"].Deserialize<Dictionary<string, string>>()!.Where(item => enabled.Contains(item.Value)).ToDictionary());
        }
        if (scenario == "disabled-provider") config["modules"] = JsonSerializer.SerializeToElement(new[] { "storage-sqlite", "tasks-sqlite" });
        if (scenario == "missing") config["modules"] = JsonSerializer.SerializeToElement(new[] { "tasks-ui" });
        if (scenario == "traversal") config["storage"] = JsonSerializer.SerializeToElement(new { engine = "sqlite", location = "local-app-data", filename = "../escape.sqlite" });
        var configPath = Path.Combine(root, "Config/appsettings.json");
        File.WriteAllText(configPath, scenario == "invalid" ? "{bad json" : JsonSerializer.Serialize(config));
        if (scenario == "duplicate") File.WriteAllText(configPath, File.ReadAllText(configPath).Replace("\"configVersion\":1", "\"configVersion\":1,\"configVersion\":1", StringComparison.Ordinal));
        var before = File.ReadAllText(configPath);
        using var process = Start(root);
        try
        {
            var window = await Until(() => Window(process) is { } w && (scenario is "empty" or "backend" ? w.Current.Name.StartsWith("Mosaic v", StringComparison.Ordinal) : w.Current.Name == "Mosaic · 无法启动") ? w : null, "Expected window not found");
            Assert.Null(Id(window, "TaskTitle"));
            Assert.Equal(scenario == "backend", File.Exists(Path.Combine(root, "Data/mosaic.sqlite")));
            Assert.Equal(before, File.ReadAllText(configPath));
            await Close(process);
        }
        finally { Cleanup(process); }
    }

    // N56：退出分支接受后主窗口必须保持启用，直到 ContextIdle 清理真正关闭窗口；重复 Exit 不重复清理。
    // 进程级 Smoke 用例只能看到关闭结果，无法在窗口关闭后观察 IsEnabled，因此在 STA 线程直接构造
    // ShellWindow + ShutdownCoordinator 断言状态机；真实进程的点 X 路径仍由其余窗口用例覆盖。
    [Fact]
    public async Task Accepted_exit_keeps_the_main_window_enabled_and_cleans_up_once()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await VerifyAcceptedExitAsync(); completion.TrySetResult(); }
                catch (Exception exception) { completion.TrySetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task VerifyAcceptedExitAsync()
    {
        EnsureShellTheme();
        var shell = new ShellWindow(new ContributionRegistry(), new ShutdownDialogs());
        var bootstrapper = new Bootstrapper();
        var failures = new List<Exception>();
        var cleanups = 0;
        var coordinator = new ShutdownCoordinator(
            shell,
            bootstrapper,
            () => { cleanups++; return Task.CompletedTask; },
            exception => failures.Add(exception));
        try
        {
            Assert.True(shell.IsEnabled);
            Assert.Equal(ExitRequestResult.Accepted, await coordinator.RequestExitAsync());
            Assert.True(shell.IsEnabled); // 根因回归：接受退出后不得立刻禁用窗口（原实现导致任务清单闪灰）。
            Assert.Equal(ExitRequestResult.Accepted, await coordinator.RequestExitAsync());
            Assert.True(shell.IsEnabled); // 重复退出请求同样不得改动窗口外观。
            var deadline = Stopwatch.StartNew();
            while (cleanups == 0 && failures.Count == 0 && deadline.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(25);
            Assert.Empty(failures);
            Assert.Equal(1, cleanups);
        }
        finally
        {
            try { await shell.DisposeAsync(); } catch { }
            try { shell.Close(); } catch { }
        }
    }

    // ShellWindow 的 BAML 在解析时用 StaticResource 取 Theme.xaml 的按钮样式；进程内直接构造窗口
    // 需要先保证 Application 资源存在。一个进程只能有一个 Application，因此复用已有实例。
    private static void EnsureShellTheme()
    {
        if (Application.Current is not null) return;
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative)
        });
    }

    private sealed class ShutdownDialogs : IUserDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }
}
