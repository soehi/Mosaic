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

## 回滚

- 本文与 `tests/Mosaic.Desktop.MemoryBaseline/` 均为只读测量设施，不参与生产运行时；回滚只需删除新增文件，恢复 `docs/implementation-status.md` 中对应 N56 段。
- 测量本身不修改桌面应用源码、设置默认值、任务数据与同步协议；各轮数据目录位于 `artifacts/memory-baseline/`，可直接删除。
