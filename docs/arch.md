# Mosaic 架构入口

[全项目任务图](../graph/graph.json)记录职责归属、执行依赖和验收状态。[Project Graph 文件](../graph/graph.prg)展示各职责分支。节点详情包含执行依赖和证据。

- Windows 桌面采用 C#、WPF 和模块化装配。`Mosaic.Desktop` 装配内核与模块，Shell 消费导航和页面贡献。各模块的职责与数据边界见[整体架构原则](architecture-principles.md)，依赖约束见[项目边界清单](../build/project-boundaries.json)。
- 服务端采用 ASP.NET Core 和 SQLite，负责账户、设备配对、附件、备份和同步。快照、增量、写入与单项对账入口见[同步 v2 路由](../server/src/Mosaic.Server/Sync/SyncEndpoints.cs)，官网静态页以嵌入资源由[站点端点](../server/src/Mosaic.Server/Site/WebsiteEndpoints.cs)在 `/download` 提供并输出只读 `/device/release.json`，运行和部署方式见[服务端说明](../server/README.md)。
- 原生 Android 客户端位于 `mobile-android/`。`:app` 负责 Compose 界面与依赖装配，`:core` 负责 Room 账号缓存、Keystore 会话和同步。构建与联调方式见[原生 Android 说明](../mobile-android/README.md)，里程碑与同签名升级条件见[完整手机客户端计划](mobile-complete-client-plan.md)。
- 旧 .NET Android 客户端位于 `mobile/`，承担已发行的小组件、设备配对、任务投影和离线操作。构建方式及写入边界见[旧 Android 说明](../mobile/README.md)。
- Windows 交付通过发布脚本和 WiX 生成 MSI，内置版本摘要读取发布清单。服务镜像打包 Android 下载资源，下载清单记录文件和签名摘要。入口见[桌面打包脚本](../build/package.ps1)、[服务端 Dockerfile](../server/Dockerfile)和[Android 下载清单](../deploy/release.json)。
