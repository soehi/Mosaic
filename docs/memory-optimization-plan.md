# Mosaic 桌面冷启动与空闲内存基线（N56）

本文件定义 Mosaic.Desktop 冷启动与空闲 Working Set 的可复现测量口径，并记录首次三轮基线数据。后续内存优化（N57 起的链路）以本文件第「三轮基线数据」节为对照基准；每次优化后按同一命令重跑同样三轮并另起一节记录。

## 指标口径

- **测量对象**：`Mosaic.Desktop.exe` 主进程的 `System.Diagnostics.Process.WorkingSet64`，单位为字节。Working Set 是进程当前驻留物理内存的工作集，反映真实物理占用，不等同于提交内存（Commit）或私有字节（Private Bytes）。
- **冷启动**：进程使用全新、空的数据目录启动（`--data-root <空目录>`），不携带任何既有设置、任务或登录状态；启动后不做任何点击、登录或窗口操作，仅静置。
- **峰值（peakWorkingSetBytes）**：观察窗口内所有采样点的最大值。
- **60 秒稳定值（stable60Bytes）**：采样时刻距启动后 60 秒最近的样本值。
- **300 秒稳定值（stable300Bytes）**：采样时刻距观察窗口结束（默认 300 秒）最近的样本值，即最后一次采样。
- **平均值（averageBytes）**：窗口内所有采样的算术平均值。
- **采样次数（samples）**：实际写入观察序列的样本数；间隔 1 秒、窗口 300 秒时理论 300 个，实际略少（进程启动与采样调度开销）。
- **进程退出码（exitCode）**：测量窗口结束后经正常关闭（`CloseMainWindow`）退出的被测进程退出码；0 表示正常退出。
- **标识**：`exeSha256` 为被测 exe 的 SHA-256；`commit` 为 exe 所在仓库的 `git rev-parse HEAD`。
- **单位约定**：JSON 一律字节；本文表格用 MiB（1 MiB = 1,048,576 字节，保留 1 位小数）。

## 测量场景

- 被测产物：`D:\Code\Mosaic\artifacts\local-run\Mosaic.Desktop.exe`，由 `build/publish.ps1` 以 `Release`、`win-x64`、`self-contained` 发布，版本 0.19.36。
- 被测提交：`039a2f04c1d7cca5afdb41f7e6d479f6d1eb1942`。
- exe SHA-256：`7e39828b0f4064bedeb2d125ca8cf16f054d72e2b209306ba92f98b6d38c1e1d`。
- 数据目录：`D:\Code\Mosaic\artifacts\memory-baseline\run1`、`run2`、`run3`，每轮启动前不存在（空目录）。应用在其中自动生成 `Config/appsettings.json`、`Data/mosaic.sqlite`、`Logs/`。
- 观察窗口 300 秒，采样间隔 1 秒；三轮串行执行，轮与轮之间前一轮进程已正常退出。
- 启动前关闭 `D:\Code\Mosaic\` 下其它 local-run 实例（测量工具预检，只匹配 `ExecutablePath` 以 `D:\Code\Mosaic\` 开头的 `Mosaic.Desktop` 进程）；不触碰已安装版 `C:\Users\ASUS\AppData\Local\Programs\Mosaic\`。
- 测量期间不做其它 dotnet 构建、测试或发布，减少对内存与 CPU 的干扰。

## 机器环境

| 项目 | 值 |
| --- | --- |
| OS | Windows 11 家庭中文版，10.0.26100，Build 26100，64 位 |
| CPU | Intel Core i7-14650HX，16 核 / 24 逻辑处理器 |
| 物理内存 | 16,763,228,160 字节（15.61 GiB） |
| GPU | NVIDIA GeForce RTX 5060 Laptop GPU（另有 GameViewer / MuMu 虚拟显示适配器） |
| 显示 | 2560×1600 物理分辨率，150% 缩放（逻辑 1707×1067，约 144 DPI） |
| 主题 | HKCU `AppsUseLightTheme=0`、`SystemUsesLightTheme=1`；全新数据目录使用默认「跟随系统」主题 |
| .NET SDK | 10.0.300（被测 exe 为 self-contained 发布，不依赖本机运行时） |
| 采样日期 | 2026-12-13 21:40–21:55（+08:00） |

## 测量工具与复现命令

工具：`tests/Mosaic.Desktop.MemoryBaseline`（.NET 10 控制台，仅依赖 BCL）。

构建（串行，`-m:1`）：

```powershell
dotnet build tests/Mosaic.Desktop.MemoryBaseline/Mosaic.Desktop.MemoryBaseline.csproj -c Release -m:1
```

发布被测产物（exe 缺失或早于当前提交时）：

```powershell
powershell -NoProfile -File build/publish.ps1
```

单轮测量：

```powershell
tests/Mosaic.Desktop.MemoryBaseline/bin/Release/net10.0/Mosaic.Desktop.MemoryBaseline.exe `
  --exe D:/Code/Mosaic/artifacts/local-run/Mosaic.Desktop.exe `
  --data-root D:/Code/Mosaic/artifacts/memory-baseline/runN `
  --duration 300 --interval 1 `
  --out D:/Code/Mosaic/artifacts/memory-baseline/runN.json
```

三轮完整复跑：

```powershell
foreach ($n in 1,2,3) {
  tests/Mosaic.Desktop.MemoryBaseline/bin/Release/net10.0/Mosaic.Desktop.MemoryBaseline.exe `
    --exe D:/Code/Mosaic/artifacts/local-run/Mosaic.Desktop.exe `
    --data-root "D:/Code/Mosaic/artifacts/memory-baseline/run$n" `
    --duration 300 --interval 1 `
    --out "D:/Code/Mosaic/artifacts/memory-baseline/run$n.json"
  if ($LASTEXITCODE) { throw "run$n failed: $LASTEXITCODE" }
}
```

工具行为：

- 预检在启动被测进程之前运行：`D:\Code\Mosaic\` 下所有 local-run `Mosaic.Desktop` 实例（它们共用同一 exe 路径）都按残留关闭，不豁免任何实例；`C:\Users\ASUS\AppData\Local\Programs\Mosaic\` 安装版不受影响。
- 数据目录必须为绝对路径且为空（或不存在）；含文件的目录直接拒绝，避免覆盖用户数据。
- 观察窗口结束后先 `CloseMainWindow` 正常关闭；15 秒内未退出则强制结束并以非零码（4）返回。
- 被测进程在窗口结束前退出时返回非零码（3），仍会输出已采集到的部分数据。
- 参数错误或启动失败返回 2；JSON 写入失败返回 5。
- 输出 JSON 字段固定为：`commit, exeSha256, dataRoot, samples, peakWorkingSetBytes, stable60Bytes, stable300Bytes, averageBytes, exitCode`；同时向 stdout 打印人类可读摘要与同一份 JSON。

原始 JSON 保存在 `artifacts/memory-baseline/run1.json`、`run2.json`、`run3.json`（`artifacts/` 已被 `.gitignore` 忽略，不提交大体积原始采样）。

## 三轮基线数据

| 轮次 | 采样次数 | 峰值 | 60 秒稳定值 | 300 秒稳定值 | 平均值 | 进程退出码 |
| --- | --- | --- | --- | --- | --- | --- |
| run1 | 298 | 180.3 MiB (189,046,784 B) | 165.1 MiB (173,096,960 B) | 163.1 MiB (171,057,152 B) | 163.6 MiB (171,580,216 B) | 0 |
| run2 | 298 | 161.7 MiB (169,533,440 B) | 154.4 MiB (161,853,440 B) | 161.7 MiB (169,533,440 B) | 155.3 MiB (162,799,959 B) | 0 |
| run3 | 298 | 157.3 MiB (164,978,688 B) | 152.3 MiB (159,715,328 B) | 155.3 MiB (162,852,864 B) | 154.5 MiB (161,998,092 B) | 0 |

三轮均使用同一 exe（SHA-256 `7e39828b…38c1e1d`）与同一提交 `039a2f0`；每轮数据目录独立。

### 预检修正后的重复性验证（2026-12-13）

- 背景：首版预检按 exe 路径跳过了「被测实例」，但所有 local-run 实例共用 `artifacts/local-run/Mosaic.Desktop.exe`，预检实际上不会关闭任何 local-run 残留实例；首次 `build/publish.ps1` 被 local-run 进程锁定产物即由此暴露。修正为启动被测进程前关闭所有路径以 `D:\Code\Mosaic\` 开头的 `Mosaic.Desktop` 实例（不豁免同路径实例，仍不触碰 `%LocalAppData%` 安装版）。
- 步骤：先用 `--data-root D:\Code\Mosaic\artifacts\n54-live` 启动一个 local-run 预览实例（PID 574680，主窗口句柄 23267504），再运行工具 300 秒一轮，数据目录 `artifacts/memory-baseline/run-preflight`。
- 结果：工具输出 `preflight: closed 1 stray local-run Mosaic.Desktop process(es).`，预览实例被关闭；测量正常完成，298 采样，工具退出码 0，被测进程退出码 0；峰值 157.9 MiB（165,605,376 B）、60s 153.9 MiB（161,357,824 B）、300s 154.7 MiB（162,254,848 B）、平均 154.3 MiB（161,840,560 B）；结束后仅剩已安装版进程（PID 3296）。
- 本次为预检修正后的重复性验证，**不替换**上方三轮基线数据；后续对照仍以 run1–run3 为准，原始 JSON 为 `artifacts/memory-baseline/run-preflight.json`（gitignore）。

## 初读结论

- 冷启动峰值 157–180 MiB，300 秒空闲稳定值 155–163 MiB（平均 154–164 MiB）；峰值与稳定值差距主要来自启动期 UI 框架、模块装配与 JIT 的瞬时占用，以及 GC 回收时机。
- 轮间波动（run1 峰值较 run3 高约 23 MiB，run1 的 300 秒稳定值较 run3 高约 7.8 MiB）说明单轮峰值可比性弱于 300 秒稳定值；后续优化验收以 300 秒稳定值与平均值为主要对照，峰值作参考。
- 取三轮中位数作为后续对照基准：峰值约 161.7 MiB、60 秒约 154.4 MiB、300 秒约 161.7 MiB、平均约 155.3 MiB。
- 后续优化不得改变测量口径（全新数据目录、300 秒、1 秒采样、WorkingSet64）；需要调整口径时必须在本文新增一节说明并重跑基线。

## 冷启动内存热点诊断（N57，2026-12-13）

本节回答一个问题：N56 的 161.7 MiB 空闲 Working Set 里，哪些部分是可归因、可削减的。结论先行：**托管堆只有 5.47 MiB（3.4%），self-contained .NET 10 + WPF 空窗口本身就有 93.3–93.7 MiB（约 58%）；相对 161.7 MiB 的框架外增量约 68 MiB（按本次全量 154.0 MiB 计约 60 MiB），其中最大可控块是「启动时全量装配的模块」和「Shell/默认页的原生渲染与程序集映射」，不是数据库、缓存或日志对象。**

### 诊断口径与证据来源

- 被测产物与 N56 完全相同：`artifacts/local-run/Mosaic.Desktop.exe`，SHA-256 `7e39828b0f4064bedeb2d125ca8cf16f054d72e2b209306ba92f98b6d38c1e1d`，提交 `039a2f0`。
- 对照实验统一采用：全新空数据目录（`--data-root`）、启动后不点击不登录、静置 90 秒采样 `WorkingSet64`/`PrivateMemorySize64`/线程数/句柄数/已加载模块数。90 秒口径只为同一台机器、同一次会话内的横向比较；**绝对验收仍以 N56 的 300 秒三轮为准**，两者在 run3 上吻合（本次全量 154.0–155.5 MiB vs N56 run3 155.3 MiB）。
- 工具：
  - `dotnet-gcdump collect -p <pid> -o <file>.gcdump` + `dotnet-gcdump report <file>.gcdump`（托管堆总量与类型分布；.NET 10 目标运行时提示 lossy buffering，总量按近似值使用）。
  - PowerShell `Get-Process`（WorkingSet64、PrivateMemorySize64、Threads.Count、HandleCount、Modules.Count），`GetGuiResources`（GDI/USER 对象数）。
  - 受控模块变体：只在独立数据目录的 `Config/appsettings.json` 中裁剪 `modules`/`providers`，不改生产默认值、不改源码、不复用用户数据；变体目录位于 `artifacts/n57-diag/`（gitignore）。
  - 空载基线：`%TEMP%\n57-wpf-baseline` 下的空白 WPF 模板应用，`dotnet publish -c Release -r win-x64 --self-contained true`，`RuntimeFrameworkVersion 10.0.15`，`coreclr.dll` 文件版本 `10.0.1526.53008`，与 Mosaic 完全一致；窗口设为 1504×1012（与 ShellWindow 默认一致）和默认 800×450 各测一次。
- 机器环境与 N56 相同：Windows 11、64 GiB、2560×1600 @150% 缩放、无其他 local-run 实例并行测量（安装版进程 3296 保留运行，不影响单进程 Working Set 读数）。

分层测量结果（90 秒，单轮；同一配置取两次时列两个值）：

| 配置（模块数） | Working Set | Private | 线程 | 已加载模块 | 托管堆 |
| --- | --- | --- | --- | --- | --- |
| 全量 18 模块 | 154.0 / 155.5 MiB | 128.8 MiB | 27 / 23 | 248 | 5.47 MiB / 70,627 对象 |
| 去掉 auth/sync/auth-ui（12 模块） | 145.6 / 149.4 MiB | 130.2 MiB | 21 | 222 | — |
| 最小可用（6 模块：storage/settings/tasks 核心 + tasks-ui） | 137.2 / 140.6 MiB | 118.3 MiB | 21 | 218 | 4.22 MiB / 58,043 对象 |
| 去掉 tasks-ui，仅 tasks-sqlite/core（5 模块） | 130.2 MiB | 81.5 MiB | 22 | 210 | — |
| 仅 Shell（3 模块：storage + settings） | 125.0 / 125.6 MiB | 79.9 MiB | 21 | 209 | — |
| 空 WPF 窗口 1504×1012 | 93.7 MiB | 66.7 MiB | 17 | 128 | 1.24 MiB / 18,241 对象 |
| 空 WPF 窗口 800×450 | 93.3 MiB | 57.8 MiB | 22 | 127 | — |

由同一会话数据可拆出的增量（相对全量 154.0 MiB，误差约 ±2 MiB）：

| 增量块 | 计算 | 结果 | 占 N56 中位数 161.7 MiB |
| --- | --- | --- | --- |
| 空载 .NET/WPF 框架 | 空 WPF 窗口 | 93.3–93.7 MiB | 57.7%–58.0% |
| Shell + 主题 + 设置/日志/SQLite 基础设施 | 125.0 − 93.7 | 31.3 MiB | 19.4% |
| tasks-sqlite/core（无 UI） | 130.2 − 125.0 | 5.2 MiB | 3.2% |
| tasks-ui 默认页 | 137.2 − 130.2 | 7.0 MiB | 4.3% |
| 其余可选模块（presence/settings-ui/release-summary/floating/maintenance/auth/sync 等） | 154.0 − 137.2 | 16.8 MiB | 10.4% |

表中单项增量在重复测量间的波动可达 4–5 MiB（例如 tasks 页增量 7.0 MiB 由 137.2−130.2 得出，另一次最小配置为 140.6 MiB，对应页面增量约 10 MiB）；因此下文一律使用区间，不把单次差值当作精确预算。

启动链核对（源码）：`App.OnStartup`（`src/Mosaic.Desktop/App.xaml.cs:26`）先 `MosaicThemeManager.Attach`（`:30`）并弹出一个只含 `TextBlock` 的启动窗口（`:32-47`），随后 `Bootstrapper.StartAsync`（`src/Mosaic.Desktop/Bootstrapper.cs:33`）→ `StartCoreAsync`（`:84`）→ `ModuleRuntime.StartAsync` 按依赖顺序逐个 `ActivateAsync`（`src/Mosaic.Kernel/ModuleRuntime.cs:31-41`）→ 构造 `ShellWindow`（`Bootstrapper.cs:66` 附近）→ `ShellWindow.InitializeAsync`（`src/Mosaic.Shell.Wpf/ShellWindow.xaml.cs:58`）→ `ShellViewModel.InitializeAsync`（`src/Mosaic.Shell.Wpf/ShellViewModel.cs:74`）读设置并导航默认页（`:86-99`）→ `NavigationService.NavigateAsync`（`src/Mosaic.Shell.Wpf/NavigationService.cs:15`）→ `TaskViewFactory.Create`（`src/Modules/Tasks/Mosaic.Tasks.Wpf/Internal/TaskViewFactory.cs:8-13`）实例化 `TasksViewModel` 与 `TasksView`。默认页是 `tasks.list` 时，任务页在首帧之前就已创建，不属于“懒加载”。

### 热点一：空闲期常驻对象

| # | 热点 | 位置 | 证据 | 预计可削减 | 验证方式 | 风险 |
| --- | --- | --- | --- | --- | --- | --- |
| A1 | 启动时激活全部 18 个模块，无按需激活 | `src/Mosaic.Desktop/Bootstrapper.cs:56`（`_runtime.StartAsync`）、`src/Mosaic.Kernel/ModuleRuntime.cs:31-41` | 受控裁剪实验：去掉 12 个可选模块后 154.0→137.2 MiB（−16.8 MiB），其中 auth/sync/auth-ui 去后 145.6–149.4 MiB（−5~−10 MiB） | 8–15 MiB（5%–9%），可把 auth/sync/presence/floating/release-summary/maintenance 的激活推迟到首次使用 | 同配置两侧各跑 N56 三轮 300 秒；目标 median ≤149 MiB | 模块依赖图要求 provider 在激活后才可解析；推迟会改变其他模块启动时可用性，需保持 `host.providers` 契约 |
| A2 | 即使模块未启用，其程序集仍被加载：仅 3 模块配置也加载 31 个 `Mosaic.*` 程序集（含 Auth.Http、Sync.Http、Presence.Wpf、FloatingWindows.Wpf、Maintenance.Wpf、ReleaseSummary、Tasks.Wpf） | `src/Mosaic.Desktop/BuiltInModuleCatalog.cs:40-170`（同一个工厂方法引用全部模块类型）；实测 shell-only 配置 `Modules.Count=209` vs 空 WPF 128 | 模块清单实验（15 秒时 `Get-Process.Modules`）；实测配置裁剪不能阻止程序集装载，**推断**原因是同一工厂方法的类型引用在 JIT 时被解析 | 3–8 MiB（2%–5%，**推断**：上限 18.1 MiB 为 shell-only 相对空窗口的共享页增量，其中含主题/Shell 内容，不能全归因于程序集） | 在 shell-only 配置下对比加载的 `Mosaic.*` 清单；改造后同一命令应只剩基础程序集；再跑 N56 三轮 | 需要拆分模块工厂为按模块惰性构造；WPF 资源字典/本地化仍引用模块程序集，拆分不彻底会无收益 |
| A3 | Shell 视觉树 + 主题资源常驻 | `src/Mosaic.Desktop/App.xaml:8` 合并 `Theme.xaml`；`src/Mosaic.Presentation.Wpf/Themes/Theme.xaml`（849 行、109 处 Style/ControlTemplate、55 KB）；`src/Mosaic.Shell.Wpf/ShellWindow.xaml`（512 行、36 KB，窗口 1504×1012）；`ShellWindow.xaml:14` 的系统字体键、`:99/:138/:263` 的 `Segoe MDL2 Assets` 图标字体 | shell-only 125.0 MiB − 空窗口 93.7 MiB = 31.3 MiB；其中 Private 增量 13.2 MiB、共享页（WS−Private）增量 18.1 MiB（**推断**：共享页来自额外 81 个已加载模块与 WPF 主题程序集） | 3–8 MiB（2%–5%，**推断**）：精简视觉树、减少首屏模板/图标字体实例、评估只加载当前主题所需资源 | N56 三轮；同时用 gcdump 确认托管堆不升、模块数与共享页下降 | 视觉与主题回归；`Theme.xaml` 被所有页面共享，拆分后需覆盖浅色/深色/高对比度 |
| A4 | 默认任务页在首帧前创建（空数据目录也会实例化整个页面） | `ShellViewModel.cs:86-99`；`NavigationService.cs:15-26`；`TaskViewFactory.cs:8-13`；`src/Modules/Tasks/Mosaic.Tasks.Wpf/Views/TasksView.xaml:151`（`ItemsSource`）、`:166`（`VirtualizingStackPanel`） | tasks-ui 页增量 7.0 MiB（137.2−130.2）；tasks-sqlite/core 另 5.2 MiB | 3–5 MiB（2%–3%，**推断**）：空列表时仅保留骨架/延迟绑定图标与行模板；不能整页延迟（默认页语义） | 空数据目录 N56 三轮；对照首次导航耗时不得回退 | 默认页首屏空白或闪烁；行模板精简影响已有多行任务场景 |
| A5 | SQLite 单连接 + 有界队列常驻 | `src/Modules/Storage/Mosaic.Storage.Sqlite/SqliteModule.cs:17`（默认 `ReusedSingle`）；`Internal/DatabaseWorker.cs:24`（Channel）、`:80-89`（`OpenConnection`） | tasks-sqlite/core 增量 5.2 MiB 中数据库只占一部分；managed heap 中无 `Sqlite*` 大对象 | <1 MiB（**推断**） | gcdump 前后对比 + SQLite 缓存/连接计数 | 改连接模式会引入每次操作建连开销，不建议 |
| A6 | Presence/浮窗/更新摘要/维护/设置 UI 常驻对象 | `src/Modules/DesktopPresence/Mosaic.DesktopPresence.Wpf/DesktopPresenceModule.cs:32-60`；`PresenceSurface.cs:21-27`（3 个 `DispatcherTimer`）、`:194`/`:276`（边缘窗/弹窗懒创建）；`Bootstrapper.cs:61-62`（更新摘要请求、浮窗恢复）；`src/Modules/ReleaseSummary/Mosaic.ReleaseSummary/ReleaseSummaryModule.cs:33-40` | 可选模块合计 16.8 MiB；去掉 auth 组后其余可选模块两次配对差值为 5.0 MiB 与 12.2 MiB；静态确认空数据目录不会创建边缘窗/弹窗（`RequestRefreshAsync` 在 `MainVisible` 下提前返回） | 5–8 MiB（3%–5%），与 A1 同一改动合并计量 | 裁剪对照 + N56 三轮 | 边缘页签/浮窗恢复/更新摘要的启动时机与用户可见行为 |
| A7 | 文件日志 | `Bootstrapper.cs:109`（`FileLoggerProvider`）；`src/Mosaic.Desktop/FileLogging.cs:23-35`（每次 `File.AppendAllText`，不常驻句柄） | 静态分析；空数据目录启动日志仅 6 行 | 约 0（<0.2 MiB） | 无需优化；可改为按需等级 | 无 |
| A8 | 更新检查 | `App.xaml.cs:73` 调用、`:109` 在未登录时直接返回 | 静态分析：冷启动未登录数据目录不发起 HTTP；登录后也只有一次短生命周期请求 | 约 0 | 无 | 无 |

### 热点二：瞬时分配（启动期）

| # | 热点 | 位置 | 证据 | 预计可削减 | 验证方式 | 风险 |
| --- | --- | --- | --- | --- | --- | --- |
| B1 | 启动期 JIT 与本机代码映射（未启用 ReadyToRun） | `src/Mosaic.Desktop/Mosaic.Desktop.csproj:2`（无 `PublishReadyToRun`，`PublishTrimmed=false`）；`build/publish.ps1:16` 仅 self-contained 发布 | N56 峰值与 300 秒稳定值之差：run1 +17.2 MiB、run2 0、run3 +2.0 MiB；本会话全量峰值未单采，不作为数字依据 | 稳态 0–3 MiB，峰值 0–5 MiB（**推断**） | `-p:PublishReadyToRun=true` 发布后同机 N56 三轮，比较峰值与稳定值 | R2R 会增大安装包与映射镜像，稳态可能不降反升；WPF 反射/XAML 兼容性需回归 |
| B2 | 启动期 XAML 解析与模板实例化 | `Theme.xaml`（55 KB/849 行）、`ShellWindow.xaml`（36 KB）、`TasksView.xaml`（31 KB） | 托管堆稳态仅 5.47 MiB（全量）/4.22 MiB（最小）/1.24 MiB（空窗口）；启动窗口 `App.xaml.cs:32-47` 在 shell 创建前关闭 | 稳态 <2 MiB（**推断**） | gcdump 在 90 秒与 300 秒各采一次，堆总量差应 <0.5 MiB | 解析器缓存是 WPF 内部行为，代码层可调空间小 |
| B3 | 列表实体化 | `src/Modules/Tasks/Mosaic.Tasks.Wpf/Internal/TasksViewModel.cs:1055-1056`（`Items.Clear`/逐项 `Add`） | 冷启动空数据目录任务数为 0，不存在实体化；A4 的 7.0 MiB 与行数据无关 | 0（本基线场景） | 有 1000 条任务的对照数据目录另测，不纳入本基线 | 不要把热态任务列表的结论套到冷启动 |
| B4 | GC 峰值与段提交 | CLR 默认工作站 GC；托管堆 5.47 MiB | 全量 gcdump 70,627 对象，Top 类型是 CLR 字典/数组与 WPF DependencyProperty 表，无 `Mosaic.*` 类型进入前 15；WS 与 Private 的差值（共享页）从空窗口 27.0 MiB 增至 shell-only 45.1 MiB，主要对应额外装载的程序集，说明提交/映射量大于托管堆 | 稳态 <1 MiB | `DOTNET_GCConserveMemory` 对照实验（未做） | 堆本身很小，GC 调参收益有限 |

### 热点三：框架固定开销

| # | 热点 | 位置 | 证据 | 预计可削减 | 验证方式 | 风险 |
| --- | --- | --- | --- | --- | --- | --- |
| C1 | self-contained .NET 10 + WPF 运行时与空窗口 | `Mosaic.Desktop.csproj:2`（`UseWPF`、`SelfContained`）；`build/publish.ps1:10` | 空 WPF 1504×1012：93.7 MiB WS/66.7 MiB Private/128 模块；800×450：93.3 MiB/57.8 MiB/127 模块 | 0（除非更换 UI 栈或改为框架依赖部署） | 同版本空窗口基线即上限；换栈方案另立节点 | 框架依赖部署依赖用户机器安装 .NET 10 Desktop Runtime，改变安装契约 |
| C2 | OS/GPU/DWM/字体驱动开销 | 进程内 | 空窗口已包含；GDI 对象 24、USER 对象 41（全量），空窗口 16/35，均很低 | 0 | `GetGuiResources` 已测 | 不是杠杆 |
| C3 | 窗口面积与 DPI 渲染面 | `ShellWindow.xaml` 1504×1012；150% 缩放 → 2256×1518 物理像素 | 把空窗口放大到同尺寸，WS 仅 93.3→93.7 MiB（+0.4），Private +8.9；最小化全量窗口 158.7→159.6→160.9 MiB，WS 不下降 | 0（对空闲 WS 无杠杆；只影响 Private/GPU 提交） | 已用同尺寸空窗口与最小化实验证伪 | 不要以“缩小窗口/最小化”作为 WS 优化项 |
| C4 | JIT W^X 双映射（候选已被实验否决） | 运行时开关 `DOTNET_EnableWriteXorExecute=0` | 全量配置下 155.0 MiB WS、151.2 MiB Private，对比默认 154.0/128.8 MiB：WS 无收益、Private 增加约 22 MiB | 0 | 已测，结论为不采用 | 关闭 W^X 还削弱 JIT 代码写保护 |

### 可达优化目标

以 N56 中位数 161.7 MiB 为基准（下文百分比均相对它）：

- **保守目标：下降 8%–10%（13–16 MiB，稳定值约 146–149 MiB）**。依据：可选模块激活实测占 16.8 MiB（10.4%），把 auth/sync/presence/floating/release-summary/maintenance 的激活推迟到首次使用，即可拿走其中大部分；A4/A3 的轻量精简补足余量。此档不改 UI 结构、不改测量口径。
- **激进目标：下降 15%–20%（24–32 MiB，稳定值约 130–138 MiB）**。依据：可选模块 16.8 MiB + 模块程序集惰性装载 3–8 MiB + Shell/默认页精简 6–13 MiB 的组合。20% 是组合上界，只有在 A1+A2+A3+A4 全部落地且不回退功能时才可能达到；任何一项不达标就回落到 10%–15%。
- **20%–40% 区间**：只有 20% 端可达；30% 目标为 161.7−48.5=113.2 MiB，距空窗口地板只剩 19.5 MiB；40% 目标为 97.0 MiB，距地板只剩 3.3 MiB，等价于把应用 UI 删到接近空窗口，不属于可用产品目标。
- **50%–70%：不可达**。50% 对应 80.9 MiB、70% 对应 48.5 MiB，均低于空 WPF 窗口实测 93.3–93.7 MiB 的框架地板；在不更换 UI 栈、不把进程拆小的前提下没有任何实现路径。
- **理论天花板：约 42%（161.7→93.7 MiB）**，即所有 Mosaic 代码、XAML、模块与页面成本归零、只剩空 WPF 窗口；这是归因意义上的上界，不是可交付目标。

验收统一使用 N56 的 300 秒三轮口径（全新数据目录、1 秒采样、`WorkingSet64`），以三轮 `stable300Bytes` 中位数对照 161.7 MiB；每落地一项热点，先跑一次 90 秒同配置快测筛选，再跑三轮 300 秒定论。峰值只作参考（N56 轮间峰值差可达 23 MiB）。

### “100 倍”可行性结论

**技术上不可行，差约 58 倍，不存在含糊空间。** 161.7 MiB / 100 = 1.617 MiB。实测同版本 self-contained .NET 10 + WPF 的空窗口（无任何 Mosaic 代码、无数据库、无网络、无主题，coreclr 版本 `10.0.1526.53008`）Working Set 为 93.3–93.7 MiB，是 1.617 MiB 的 57.7–58.0 倍；即便只算空窗口的托管堆，也有 1.24 MiB / 18,241 个对象，已接近 1.617 MiB 的总预算，而进程还必须装载 CoreCLR、WPF、DWM 与图形驱动。因此 100 倍（以及任何低于约 93 MiB 的目标）在本技术栈上不可能；本链路可争取的上限就是上文 15%–20%（激进）与 42%（理论归因上界）。

### 推断与未测量项

- 已实测：各配置 WS/Private/线程/句柄/模块数、三档托管堆总量与对象数、GDI/USER 数、窗口最小化与同尺寸空窗口对照、`DOTNET_EnableWriteXorExecute=0` 对照。
- **推断（有依据但未单独测量）**：A2 的 3–8 MiB（依据：shell-only 相对空窗口共享页增量 18.1 MiB 是上限，且模块清单证明未启用程序集已加载）；A3 的 3–8 MiB（依据：31.3 MiB Shell 增量扣掉 13.2 MiB Private 后的共享页与 JIT/渲染成分无法用现有工具再拆）；A4 的 3–5 MiB（依据：7.0 MiB 页面增量中行模板/图标占比未知）；A5、B1、B2、B4 的小幅区间。
- **未测量**：每个程序集的独立 WS 贡献、JIT 代码与 WPF 原生堆的精确拆分（需要 VMMap/ETW 原生分配跟踪，当前机器未安装）、GPU/DWM 显存、R2R 发布后的实际收益、软件渲染模式收益。以上任何一项在实施前都应先做对照实验，不得直接写入收益承诺。

## 回滚

- 本文与 `tests/Mosaic.Desktop.MemoryBaseline/` 均为只读测量设施，不参与生产运行时；回滚只需删除新增文件，恢复 `docs/implementation-status.md` 中对应 N56/N57 段。
- 测量本身不修改桌面应用源码、设置默认值、任务数据与同步协议；各轮数据目录位于 `artifacts/memory-baseline/`，可直接删除。

## 结论（N59，2026-12-14）

### 被测产物与口径

- 产物：`artifacts/local-run/Mosaic.Desktop.exe`，版本 0.19.36，SHA-256 `c2cdfb40dc5f49e28c6430fd65c69b4cfc28336a58cdbe1cd7f764b2194c4031`（与 N58 被测二进制相同）。
- 提交：测量工具记录的 `commit` 为 `eca41f82be9c56b2d1bbc11b230df95b4b4c577f`（测量时的 HEAD）；`git diff --stat ce05295..HEAD -- src/` 为空，即 HEAD 的 `src/` 与 N58 交付提交 `ce05295` 相同。N58 的 `BuiltInModuleCatalog` 改动已在产物内，N60 无源码改动，因此该二进制即当前 HEAD 产物，未重新发布。
- 口径与 N56 完全一致：全新空 `--data-root`、观察窗口 300 秒、采样间隔 1 秒、`Process.WorkingSet64`、串行执行；测量期间不做其它 dotnet 构建、测试或发布。
- 命令（每轮替换 `X`）：

```powershell
tests/Mosaic.Desktop.MemoryBaseline/bin/Release/net10.0/Mosaic.Desktop.MemoryBaseline.exe `
  --exe D:/Code/Mosaic/artifacts/local-run/Mosaic.Desktop.exe `
  --data-root D:/Code/Mosaic/artifacts/n59-baseline/runX `
  --duration 300 --interval 1 `
  --out D:/Code/Mosaic/artifacts/n59-baseline/stable-X.json
```

### 最终三轮数据

| 轮次 | 采样次数 | 峰值 | 60 秒稳定值 | 300 秒稳定值 | 平均值 | 进程退出码 |
| --- | --- | --- | --- | --- | --- | --- |
| run1b | 298 | 177.9 MiB (186,552,320 B) | 163.1 MiB (170,999,808 B) | 162.6 MiB (170,496,000 B) | 161.8 MiB (169,634,822 B) | 0 |
| run2b | 298 | 156.5 MiB (164,114,432 B) | 152.7 MiB (160,067,584 B) | 152.9 MiB (160,329,728 B) | 152.6 MiB (160,043,310 B) | 0 |
| run3c | 298 | 164.2 MiB (172,204,032 B) | 164.2 MiB (172,204,032 B) | 157.1 MiB (164,683,776 B) | 157.2 MiB (164,866,419 B) | 0 |

- 三轮 `stable300` 中位数：**157.1 MiB（164,683,776 字节）**。
- 相对 N56 中位 161.7 MiB（169,533,440 字节）：下降 **4.6 MiB（4,849,664 字节），2.86%**。达到 N58 设定的 ≥2% 改善目标。
- 与 N58 中位 155.6 MiB（163,151,872 字节）相比：本轮中位高 1.5 MiB（0.9%）。N58 相对基线降 3.76%，本轮降 2.86%；两组方向一致（均低于 N56 基线），绝对幅度差落在轮间波动内。本轮三轮区间 152.9–162.6 MiB（9.7 MiB）大于 N58 的 155.1–156.8 MiB（1.7 MiB），单轮不具定论性，按 N56 约定仍以三轮中位数对照。

### 无效轮次与排除规则

- 批次 A（09:41–09:50）：run1 完整 300 秒（见补充数据）；run2 在 282.8 秒、run3 在 3.2 秒提前退出。应用日志均为 `Application is shutting down...` 的正常关闭记录，无异常或崩溃；工具按契约返回退出码 3、`stable300` 为空。该批次后两轮被外部关闭，整批不纳入正式对照。
- 批次 B（09:57–10:10）：run1b、run2b 完整 300 秒；run3b 在 199.2 秒提前正常退出（退出码 3），按 N58 的 run3→run3b 先例，以 run3c（300 秒、157.1 MiB）1:1 替换。
- 原始证据全部保留且不提交：`artifacts/n59-baseline/stable-run1.json`、`stable-run2.json`、`stable-run3.json`、`stable-1b.json`、`stable-2b.json`、`stable-3b.json`、`stable-3c.json` 及对应 `run*.log`；`artifacts/` 已被 `.gitignore` 忽略。

### 补充数据（不计入中位数）

- 批次 A run1：300 秒完整，`stable300` 149.2 MiB（156,413,952 字节），相对基线下降 7.74%。该轮与同批次两轮被外部关闭相邻，且会话期间系统存在还原点/更新活动，仅作参考，不纳入正式中位数。

### 100 倍不可达的原因

- 161.7 MiB / 100 = 1.617 MiB。N57 实测同版本 self-contained .NET 10 + WPF 空窗口（无任何 Mosaic 代码、数据库、网络与主题）Working Set 为 93.3–93.7 MiB，已是 1.617 MiB 的 57.7–58.0 倍；即使只算空窗口托管堆，也有 1.24 MiB / 18,241 个对象，接近 1.617 MiB 的总预算。进程还必须装载 CoreCLR、WPF、DWM 与图形驱动。
- 因此 100 倍（及任何低于约 93 MiB 的目标）在本技术栈上不存在实现路径，差距约 58 倍；可争取的归因上限仍是 N57 的「约 42%（161.7→93.7 MiB）」，且那要求所有 Mosaic 代码成本归零。

### N60 不可达说明

- N60 要求在 N58 中位 155.6 MiB 基础上再降 2%（≈3.1 MiB）。按冻结契约，只有维护页、设置扩展页、账户页三个纯页面模块可以延迟激活；实测将这三个模块整组删除、完全不加载也不激活的收益上界仅 0.0–0.8 MiB（0%–0.5%），低于 3.1 MiB 门槛。延迟激活只能在该删除上界内再扣除保留清单解析与占位成本，因此 N60 目标不可达，未提交源码改动。证据见 `docs/implementation-status.md` 的 N60 段与 `artifacts/n60-feas/`。

### 未达标项

- N60 的「再降 2%」未达成（不可达，上界 0.0–0.8 MiB < 3.1 MiB）。
- N57 的保守目标 8%–10% 与激进目标 15%–20% 未追求：本链路实际落地且可复现的优化只有 N58 的模块目录惰性化，实测 2.86%（N59 中位）/3.76%（N58 中位）。
- 50%–70% 与 100 倍目标不可达（低于空 WPF 窗口 93.3–93.7 MiB 的框架地板）。

### 后续可选方向（不做承诺）

- A1 推迟可选模块激活（auth/sync/presence/floating/release-summary/maintenance）：N57 受控裁剪上界 16.8 MiB（10.4%），但会改变启动时可用性与 `host.providers` 契约，实施前必须先做 N56 口径三轮对照。
- A3 Shell 视觉树与主题资源精简：N57 推断 3–8 MiB，需用同版本空窗口与 shell-only 对照验证，并覆盖浅色/深色/高对比度回归。
- B1 ReadyToRun：N57 推断稳态 0–3 MiB、峰值 0–5 MiB，需发布后三轮对照，存在安装包增大与稳态不降反升的风险。
- 框架依赖部署（C1）：可减少运行时映射，但改变安装契约，需另立节点评估。
- 以上任何方向在实施前都必须先跑 90 秒同配置快测筛选，再按本文件口径跑三轮 300 秒定论；本段不构成收益承诺。

### 数字追溯

- 内存三轮原始 JSON：`artifacts/n59-baseline/stable-1b.json`、`stable-2b.json`、`stable-3c.json`（无效轮为 `stable-run2.json`、`stable-run3.json`、`stable-3b.json`，补充数据为 `stable-run1.json`）。
- 功能回归记录：`artifacts/n59-baseline/wpf-tests.log`（284 通过、0 失败）、`smoke-tests.log`（65 通过、0 失败）、`release-content-verify.log`（退出码 0）。
- N56 基线：`artifacts/memory-baseline/run1.json`、`run2.json`、`run3.json`；N58 对照：`artifacts/n58-baseline/stable-run1.json`、`stable-run2.json`、`stable-run3b.json`；N60 对照：`artifacts/n60-feas/base.json`、`base2.json`、`nopages.json`、`nopages2.json`。
