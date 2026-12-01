# Mosaic 手机端完整客户端计划（Material 3 Expressive）

日期：2026-12-01
状态：边界已确认，待实现
基线：手机端 `0.3.17`（无界面宿主 + AppWidget），服务端同步 v2，桌面 `0.19.17`
取代关系：本文件取代 `docs/mobile-refactor-plan.md` 中「无 Activity、无页面」的产品边界；该文件的技术结论（数据隔离、投影格式、配对协议、安全边界）继续有效。

## 0. 已确认的产品边界（2026-12-01）

| 议题 | 决定 | 含义 |
|---|---|---|
| 任务模型 | 只做现有字段 | 标题、备注、完成状态、归档、删除、时间戳、附件；不新增项目/标签/优先级/截止时间 |
| 写入与离线 | 完整读写 + 离线队列 | 新建、编辑、完成、归档、取消归档、删除都可离线排队，联网后按 v2 协议推送 |
| 附件 | 查看与下载 | 详情页列出附件并下载、调用系统应用打开；上传与删除后置 |
| 技术栈 | Kotlin + Jetpack Compose | 按 Material 3 Expressive 实现；现有 .NET 手机内核只作协议参考，不参与新客户端 |

## 1. 功能包含

### 1.1 任务
- 列表：未完成 / 已完成 / 已归档 三个范围切换；按更新时间或标题排序；标题搜索；下拉刷新；同步状态条。
- 新建：标题必填，备注可选；离线时先入队并乐观显示。
- 详情与编辑：修改标题与备注；完成 / 取消完成；归档 / 取消归档；删除（二次确认，走软删除同步）。
- 冲突：409 时展示服务端当前版本，覆盖本地或保留本地重试；以服务端 revision 为准。
- 空状态、加载态、错误态与重试。

### 1.2 账户
- 扫码配对：复用 `/device/mobile/connect#<43 位 reference>` 深链与 6 位确认码。
- 邮箱登录 / 注册 / 忘记密码：复用 `/v1/auth/login`、`/v1/auth/register`、`/v1/auth/email-code`、`/v1/auth/forgot-password`。
- 会话：刷新令牌、`/v1/auth/me` 校验、会话失效提示、退出登录并清除本地令牌。
- 服务器地址：默认留空并给出建议值；不静默连接，沿用桌面端「不替用户编造服务器」的原则。

### 1.3 同步
- v2 协议：能力探测（protocol/epoch/migrationState）、设备快照引导、`/v1/sync/pull` 增量、`/v1/sync/changes` 写入、`/v1/sync/items/*` 对账。
- 本地 outbox：按操作幂等键排队，指数退避重试；应用重启后恢复。
- epoch 变化或游标失效时全量重建；迁移状态按服务端契约展示，不自行推断。
- 后台同步：WorkManager 周期任务 + 前台操作立即触发；网络约束与省电策略可配置。

### 1.4 附件
- 详情页展示附件文件名与大小；点击下载到应用私有目录后用 FileProvider 打开。
- 下载走认证请求；离线时提示需联网。
- 服务端删除或权限不足时给出明确错误，不缓存过期文件。

### 1.5 设置
- 外观：跟随系统 / 浅色 / 深色；动态取色（Android 12+，可关闭）。
- 语言：简体中文 / English，跟随系统为默认。
- 同步：自动（周期）或仅手动；自动间隔。
- 数据：清除本地数据（保留账户或一并退出，需二次确认）。
- 关于：版本号、协议版本、服务器地址、开源许可。

### 1.6 系统形态
- 桌面小组件：改用 Glance 重做，M3 Expressive 视觉，保留数量概览、任务行、完成/归档动作。
- App Link 与扫码配对保留；二维码由桌面端展示。
- 无障碍：TalkBack 标签、48dp 触控目标、动态字号。

## 2. 明确不包含

- 项目、标签、优先级、截止时间、任务提醒与日历集成。
- 附件上传、删除附件、附件预览排版。
- 桌面端独有的浮窗、速览、托盘、多窗口、维护与备份恢复界面。
- 服务端管理接口（`/v1/admin/*`）、多人协作与共享。
- iOS、HarmonyOS、OPPO 流体云等厂商实时呈现（保留接口边界，不实现）。
- 应用内自动更新；继续走下载页与手动安装。
- 旧 `mobile/` .NET 客户端的数据迁移（账号重新登录一次，旧本地投影不读取）。

## 3. 技术架构

### 3.1 工程布局
新工程放在 `mobile-android/`（Gradle + Kotlin），现有 `mobile/` .NET 工程保留到新客户端达到功能对等后再归档，避免同时改动两套构建。

```
mobile-android/
  app/                 Compose UI、导航、ViewModel、Di 装配
  core-network/        Ktor、序列化、认证/同步/配对/附件客户端
  core-data/           Room：任务、附件元数据、outbox、同步状态
  core-model/          DTO 与领域模型，协议字段与 v2 契约一一对应
  feature-tasks/       列表、详情、编辑器
  feature-account/     登录、注册、配对、会话
  feature-settings/    外观、语言、同步、数据
  widget/              Glance 小组件与动作广播
```

### 3.2 关键依赖
- Kotlin 2.x、Jetpack Compose（Material3 1.4+，启用 Expressive 组件与动效）。
- 架构：MVVM + 单向数据流；依赖注入用 Hilt。
- 网络：Ktor Client + kotlinx.serialization；HTTPS 强制，仅回环地址允许 http 供本地开发。
- 存储：Room（任务、附件、outbox、同步状态）；令牌用 EncryptedSharedPreferences/Keystore。
- 后台：WorkManager；小组件 Glance。
- 测试：JUnit + Kotlin coroutines test；Android 仪器测试覆盖 Room 迁移与令牌存储。

### 3.3 协议约束
- 任务 key 为 32 位 GUID；写入带 `baseServerRevision`、`clientRevision` 与 `idempotencyKey`。
- 快照附件按 `AttachmentRef`（fileName/sizeBytes/sha256/addedAtUtc/serverRevision/deleted）解析。
- `migrationState` 只认契约值（ready 等），原始状态放 `migrationStateDetail` 仅作诊断。
- 任何请求失败都必须落到明确的用户文案与可重试状态，不静默丢操作。

## 4. 数据与升级

- 包名保持 `app.mosaic.tasks`，必须沿用现有正式签名证书（`apksigner verify --print-certs` 证书 SHA-256 `33486efaac7543ea5df61f958daa895fbf7489f6337adc9b39bbfa43b3dd601` 一致的私钥），否则无法覆盖升级。私钥与口令只从环境读取，不写入仓库、日志或聊天记录。
- `versionCode` 从 23 起（0.3.17 为 22），`versionName` 从 `0.4.0` 起。
- 升级后首次启动要求重新登录；旧投影、旧 Keystore 别名与旧小组件数据不迁移。旧 `RemoteViews` 小组件实例会失效，需重新添加；发布说明必须写明。
- 服务端无数据库结构变更；新客户端只使用既有 v2 与认证接口。

## 5. 里程碑

| 阶段 | 范围 | 验收 |
|---|---|---|
| M1 骨架与账户 | Gradle 工程、Compose 导航、登录/注册/配对、令牌存储、只读任务列表与同步引导 | 真机登录或配对后看到服务端任务；令牌重启后仍有效；离线显示缓存 |
| M2 任务读写与离线 | 新建/编辑/完成/归档/删除、outbox、409 冲突、epoch 重建 | 断网操作后联网按序补交；重复点击只产生一条；冲突有明确选择 |
| M3 附件与设置 | 附件下载与打开、外观/语言/同步设置、清除数据 | 附件可下载并打开；主题与语言即时生效；设置重启保留 |
| M4 小组件与打磨 | Glance 小组件、M3 Expressive 动效、无障碍、性能 | 小组件动作入队同步；TalkBack 全程可用；冷启动与列表滚动达标 |
| M5 发布 | 0.4.0 / versionCode 23、同证书签名、下载页与清单、发布说明 | 覆盖安装 0.3.17 成功；下载页清单校验通过；发布记录完整 |

## 6. 验收与风险

- 每个阶段先跑 JVM 单测与编译，再跑对应仪器测试；发布前按项目惯例跑全量测试与 APK 校验。
- 风险：正式签名私钥是否可获取（打包前置）；OEM 动态取色差异；旧小组件实例失效的用户提示；无 Google Play 分发时的升级引导。
- 不做承诺：本轮不实现流体云、不做跨平台 UI、不改服务端协议。

## 7. 保留的旧结论

- 投影与令牌的目录隔离、owner 校验、HTTPS-only、日志脱敏、App Link 域名与资产校验继续沿用。
- 配对的 43 位 reference、6 位确认码、300 秒有效期、设备标签与重放语义不变。
