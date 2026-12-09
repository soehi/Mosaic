# 贡献指南

Mosaic 是本地优先的 Windows 桌面任务工作台，包含 WPF 桌面端、ASP.NET 服务端与两代 Android 客户端。本文档说明如何搭建开发环境、跑测试、提交改动与发布版本。

## 许可

提交任何改动即表示你同意该改动以 [Apache License 2.0](LICENSE) 授权，且你确认自己有权这样做。第三方组件与许可证清单见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 开发环境

| 组件 | 要求 |
| --- | --- |
| .NET SDK | 10.0.300 或更新（`Directory.Build.props` 固定 `net10.0` / `net10.0-windows`） |
| Windows | Windows 10 2004（Build 19041）或更新；WPF 项目需要桌面会话 |
| Node.js | 20 或更新（仅任务图脚本使用） |
| Python | 3.10 或更新（发布与安装包校验脚本） |
| Android 构建 | Android Gradle Plugin 9.5.2 + Kotlin 2.2.10，需 JDK 17 与 Android SDK 36 |

依赖全部按锁文件还原：

```powershell
dotnet restore Mosaic.sln --locked-mode
```

## 构建

```powershell
# 桌面端（含 WPF）
dotnet build src/Mosaic.Desktop -c Release

# 服务端
dotnet build server/src/Mosaic.Server/Mosaic.Server.csproj -c Release

# 全量解决方案
dotnet build Mosaic.sln -c Release
```

仓库开启 `TreatWarningsAsErrors`，警告即构建失败。不要用 `NoWarn` 或 `<TreatWarningsAsErrors>false</TreatWarningsAsErrors>` 绕过——如果是未使用参数一类的警告，直接改代码。

## 测试

**只跑受影响的测试项目，不要每次全量跑。** 全量只在发布前跑一次。

```powershell
dotnet test tests/Mosaic.Wpf.Tests -c Release
dotnet test tests/Mosaic.Desktop.SmokeTests -c Release
dotnet test tests/Mosaic.Architecture.Tests -c Release
```

本机约定：

- 串行跑 dotnet。同一时刻只跑一个 `dotnet build` / `dotnet test`，并行 .NET 进程会卡死机器。
- 不要设置 `DOTNET_CLI_UI_LANGUAGE=en`，会让中文本地化断言失败。
- 测试项目使用 xunit v3 + Microsoft.Testing.Platform。`dotnet test --filter` / `--logger` 不可用；筛选直接跑测试可执行文件：`tests/Mosaic.Wpf.Tests/bin/Release/net10.0-windows/Mosaic.Wpf.Tests.exe -class <全名>`。改完测试源码必须先 `dotnet build`，否则 `--no-build` 会用旧 DLL 得到假通过。
- 任何会读写真实注册表、真实用户目录的测试，必须用隔离键名（`Software\Mosaic.Test.<guid>`）或写前快照、写后还原，`finally` 清理。
- 异步测试写 `public async Task X() => await Sta.Run(() => { ...; return Task.CompletedTask; });`；写成 `public void X() => Sta.Run(...)` 会丢弃返回的 Task，测试立刻通过、断言不执行。

## 代码约定

- 模块边界由 `docs/architecture-principles.md` 定义。跨模块只走公开契约（`Mosaic.Contracts`、`Mosaic.*.Contracts`），不要在模块间直接引用实现类型。
- 用户可见文案一律落到 `src/Mosaic.Shell.Wpf/Localization/{zh,en}.xaml`，两字典键集必须一致；不要在代码里写死中文或英文提示。
- 注册本地化 owner 用稳定模块标识，不要用进程内自增序号；注销时必须同时清理字典工厂。
- 改动优先可逆：先备份、给出回滚方式；原始产物与派生产物分开存放。
- 中文注释与提交信息；代码标识符、命令、日志保持原文。

## 提交

- 一次需求变更作为一个完整交付单元：源码、测试、用户可见行为、发布说明与实施记录同一次提交。
- 提交信息格式：`<type>(<scope>): <中文摘要>`，type 取 `feat`、`fix`、`docs`、`chore`、`release` 之一。
- 修复类提交必须写明两处位置：**根因位置**（`文件:行号` 或 `类型.方法`，含触发条件与出错原因）与**改动位置**（每个被修改文件及对应类型/方法/行号）。
- 影响旧数据目录、配置文件、安装升级或模块装配的改动，必须同时交付迁移逻辑与迁移验收项。
- 不要提交 `.env`、凭据、`local.properties` 等含密钥的文件。

## 发布

发布由维护者执行，流程固定：

```powershell
# 1. 更新 build/release-content.json：新增一条 release，写 currentReleaseId
# 2. 版本号同步到 Directory.Build.props、build/installer/Mosaic.Installer.wixproj
# 3. 跑发布流程（会重写发布说明、README 与第三方声明）
powershell -File build/publish.ps1
powershell -File build/package.ps1
```

发布流程自动完成：

- `scripts/release_content_verify.py` 校验发布内容指纹、生成 `docs/releases/v<version>.md`，并调用 `scripts/update_readme_release.py` 与 `scripts/update_third_party_notices.py` 刷新 [README.md](README.md) 与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
- `build/package.ps1` 生成 MSI 并用 `build/test-package-shortcuts.ps1`、`build/test-package-maintenance.ps1` 校验安装包结构。

发布 tag 打在 `main` 目标下的工作分支提交上。安装包版本号必须高于本机已安装版本，否则 MSI 会按降级保护拒绝安装。

## 报告问题

请提供：复现步骤、期望行为、实际行为、Mosaic 版本号（应用内「设置 → 关于」或 `Directory.Build.props` 的 `Version`）、Windows 版本，以及相关日志（默认在 `%LOCALAPPDATA%\Mosaic\Logs`）。不要附带凭据、服务器地址或个人数据。