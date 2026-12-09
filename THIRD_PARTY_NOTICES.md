# 第三方组件与许可证声明

Mosaic 依据 [Apache License 2.0](LICENSE) 发布。本文档列出随产品分发、或用于构建与测试的第三方组件及其许可证。

> 本文件由 `scripts/update_third_party_notices.py` 生成。发布流程会在每次发布时重新生成；依赖变更后重跑该脚本即可，不要手工编辑本文件。

## 随产品分发的运行时组件

| 组件 | 版本 | 许可证 | 说明 |
| --- | --- | --- | --- |
| .NET Runtime（Microsoft.NETCore.App） | 10.0.x | MIT | 自包含安装包内置；其第三方声明文本位于运行时包内 `THIRD-PARTY-NOTICES.TXT` |
| Windows Desktop Runtime（Microsoft.WindowsDesktop.App，含 WPF） | 10.0.x | MIT | 自包含安装包内置；其第三方声明文本位于运行时包内 `THIRD-PARTY-NOTICES.TXT` |
| SQLite（经 SQLitePCLRaw 打包为 e_sqlite3） | 3.53.4 | Public Domain | 本地任务与设置数据库 |
| WiX Toolset（安装包构建，不随产物分发） | 4.0.6 | Microsoft Reciprocal License (MS-RL) | 仅构建期使用 |

- 随安装包分发的 .NET 运行时包含微软自己的第三方声明，完整文本在运行时包内的 `THIRD-PARTY-NOTICES.TXT`。
- SQLite 为 Public Domain（https://sqlite.org/copyright.html）。
- WiX Toolset 仅用于构建安装包，不随 Mosaic 产物分发。

## 桌面端与服务端 NuGet 依赖

下表来自各工程 `packages.lock.json` 的解析结果，许可证取自包内 `.nuspec`。测试工程依赖一并列出，便于完整审计。

| 包 | 版本 | 许可证 |
| --- | --- | --- |
| `CommunityToolkit.Mvvm` | 8.4.2 | MIT |
| `Microsoft.ApplicationInsights` | 2.23.0 | MIT |
| `Microsoft.Bcl.AsyncInterfaces` | 6.0.0 | MIT |
| `Microsoft.CodeCoverage` | 18.12.0 | MIT |
| `Microsoft.Data.Sqlite` | 10.0.9 | MIT |
| `Microsoft.Data.Sqlite.Core` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.Binder` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.CommandLine` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.EnvironmentVariables` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.FileExtensions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.Json` | 10.0.9 | MIT |
| `Microsoft.Extensions.Configuration.UserSecrets` | 10.0.9 | MIT |
| `Microsoft.Extensions.DependencyInjection` | 10.0.9 | MIT |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Diagnostics` | 10.0.9 | MIT |
| `Microsoft.Extensions.Diagnostics.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.FileProviders.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.FileProviders.Physical` | 10.0.9 | MIT |
| `Microsoft.Extensions.FileSystemGlobbing` | 10.0.9 | MIT |
| `Microsoft.Extensions.Hosting` | 10.0.9 | MIT |
| `Microsoft.Extensions.Hosting.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.Configuration` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.Console` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.Debug` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.EventLog` | 10.0.9 | MIT |
| `Microsoft.Extensions.Logging.EventSource` | 10.0.9 | MIT |
| `Microsoft.Extensions.Options` | 10.0.9 | MIT |
| `Microsoft.Extensions.Options.ConfigurationExtensions` | 10.0.9 | MIT |
| `Microsoft.Extensions.Primitives` | 10.0.9 | MIT |
| `Microsoft.NET.Test.Sdk` | 18.12.0 | MIT |
| `Microsoft.Testing.Extensions.Telemetry` | 2.5.2 | MIT |
| `Microsoft.Testing.Extensions.TrxReport.Abstractions` | 2.5.2 | MIT |
| `Microsoft.Testing.Platform` | 2.5.2 | MIT |
| `Microsoft.Testing.Platform.MSBuild` | 2.5.2 | MIT |
| `Microsoft.TestPlatform.ObjectModel` | 18.12.0 | MIT |
| `Microsoft.TestPlatform.TestHost` | 18.12.0 | MIT |
| `Microsoft.Win32.Registry` | 5.0.0 | MIT |
| `SQLite` | 3.53.4 | LICENSE.txt |
| `SQLitePCLRaw.bundle_e_sqlite3` | 3.0.5 | Apache-2.0 |
| `SQLitePCLRaw.config.e_sqlite3` | 3.0.5 | Apache-2.0 |
| `SQLitePCLRaw.core` | 3.0.5 | Apache-2.0 |
| `SQLitePCLRaw.provider.e_sqlite3` | 3.0.5 | Apache-2.0 |
| `System.Security.AccessControl` | 6.0.1 | MIT |
| `xunit.analyzers` | 2.3.0 | Apache-2.0 |
| `xunit.runner.visualstudio` | 4.0.1 | Apache-2.0 |
| `xunit.v3` | 4.0.3 | Apache-2.0 |
| `xunit.v3.assert` | 4.0.3 | Apache-2.0 |
| `xunit.v3.common` | 4.0.3 | Apache-2.0 |
| `xunit.v3.core.mtp-v2` | 4.0.3 | Apache-2.0 |
| `xunit.v3.extensibility.core` | 4.0.3 | Apache-2.0 |
| `xunit.v3.mtp-v2` | 4.0.3 | Apache-2.0 |
| `xunit.v3.runner.common` | 4.0.3 | Apache-2.0 |
| `xunit.v3.runner.inproc.console` | 4.0.3 | Apache-2.0 |

## Android 依赖

下表来自 `mobile-android/gradle/libs.versions.toml`。

| 组件组 | 版本 | 许可证 |
| --- | --- | --- |
| `androidx.activity:activity-compose` | 1.12.3 | Apache-2.0 |
| `androidx.camera:**（3 个模块）` | 1.4.2 | Apache-2.0 |
| `androidx.compose:compose-bom` | 2026.11.01 | Apache-2.0 |
| `androidx.compose.animation:animation` | 2026.11.01 | Apache-2.0 |
| `androidx.compose.foundation:foundation` | 2026.11.01 | Apache-2.0 |
| `androidx.compose.material:material-icons-extended` | 1.7.8 | Apache-2.0 |
| `androidx.compose.material3:material3` | 2026.11.01 | Apache-2.0 |
| `androidx.compose.ui:**（6 个模块）` | 2026.11.01 | Apache-2.0 |
| `androidx.core:core-ktx` | 1.19.0 | Apache-2.0 |
| `androidx.lifecycle:**（2 个模块）` | 2.8.7 | Apache-2.0 |
| `androidx.room:**（3 个模块）` | 2.8.5 | Apache-2.0 |
| `androidx.test:runner` | 1.6.2 | Apache-2.0 |
| `androidx.test.ext:junit` | 1.2.1 | Apache-2.0 |
| `androidx.work:work-runtime` | 2.12.0 | Apache-2.0 |
| `com.google.zxing:core` | 3.5.3 | Apache-2.0 |
| `com.squareup.okhttp3:okhttp` | 5.2.1 | Apache-2.0 |
| `com.squareup.okio:okio` | 3.16.2 | Apache-2.0 |
| `io.ktor:**（4 个模块）` | 3.3.3 | Apache-2.0 |
| `junit:junit` | 4.13.2 | Eclipse Public License 1.0 |
| `org.jetbrains.kotlinx:**（3 个模块）` | 1.10.2, 1.9.0 | Apache-2.0 |

Android 构建工具（Android Gradle Plugin 9.5.2、Kotlin 2.2.10、KSP 2.2.10-2.0.2）均为 Apache-2.0，只在构建期使用，不随应用分发。

## 许可证文本

| 许可证 | 文本位置 |
| --- | --- |
| Apache License 2.0 | [LICENSE](LICENSE) |
| MIT | 各组件包内 `LICENSE` / `licenseUrl`（多数为 https://licenses.nuget.org/MIT） |
| EPL 1.0 | JUnit 4 包内 `LICENSE-junit.txt` |
| MS-RL | WiX Toolset 安装目录内的许可证文件 |

