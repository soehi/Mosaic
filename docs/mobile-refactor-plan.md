# Mosaic 手机端完全重构计划（核对后基线）

日期：2026-11-26  
状态：待实现；§2 的前置项未解除前不得开始编码  
需求来源：用户对核对问题的四条答复（2026-11-26）  
目标版本：待定（不沿用 `0.2.1` / `versionCode=4`）  
范围：`mobile/` 全量删除后重建；桌面 `src/`、服务端 `server/`、桌面发布产物冻结。下载方式、安装渠道、连接方式后置，不阻塞本轮，但必须保留可替换的接口边界。  
本文件只定义需求、根因与技术路线，不代表源码已修改、测试已通过或实现已完成。

## 0. 需求基线与纠正记录

### 0.1 用户核对后的答案

| 核对问题 | 用户答案 | 对实现的硬约束 |
|---|---|---|
| “卡片/组件”具体指哪一种 | 桌面小组件 + 流体云 | 两种系统级形态都要覆盖；只做其中一种不算完成 |
| 手机端还需要保留 App 界面吗 | 完全不需要 | 无页面、无 App 内卡片列表、无设置页；登录/配置不能依赖用户打开 Activity |
| 小组件/卡片上需要哪些操作 | 只展示任务、标记完成、归档 | 不做取消归档、不做创建/编辑/删除、不做定时通知、不做完整冲突选择 |
| 现有手机版代码如何处理 | 先全部删除 `mobile/` 后重做 | 旧 0.2.0/0.2.1 代码、投影、widget、发布说明都不作为保留基座 |

### 0.2 被否决的旧理解（不得再作为实现依据）

1. 把“组件（卡片）”直接等同于 Android AppWidget。
2. 保留 `TaskListViewModel` / `TaskCardView` 等 App 内视图，只把 widget 当作附加入口。
3. 保留 0.2.0 投影层并在其上叠加 0.2.1 widget。
4. 在 `mobile/` 原地修补，而不是先删除重建。
5. 支持“取消归档”作为核心操作。
6. 以 `0.2.1` / `versionCode=4` 作为新版本基线。

### 0.3 术语澄清

- **卡片**：承载内容的 UI 容器，不等于系统组件。App 内的卡片视图已被排除。
- **组件**：可复用 UI 控件或操作系统级组件。本需求指后者，且特指两种系统级呈现。
- **桌面小组件**：Android `AppWidgetProvider` + `RemoteViews`，由系统桌面宿主渲染；点击通过 `PendingIntent` 广播回应用进程。
- **流体云**：系统级实时服务呈现能力，中文语境最明确指向 OPPO ColorOS 的“流体云”；它不是桌面 AppWidget。HarmonyOS 官方对应术语是“实况窗 / Live View Kit”与“服务卡片”，不能直接把流体云等同于 HarmonyOS 实况窗。Android 16 的 Live Updates 是另一条可能路线。

## 1. 根因位置（必须随实现交付写入实施记录）

| 编号 | 根因位置 | 触发条件与出错原因 |
|---|---|---|
| R1 | `docs/mobile-refactor-plan.md:10-16`（旧版） | 用户说“用组件（卡片）的形式同步任务”时，未先确认术语，直接把目标写成 Android AppWidget，漏掉流体云。 |
| R2 | 旧工作树 `mobile/src/Mosaic.Mobile.Presentation/ViewModels/TaskListViewModel.cs`、`mobile/src/Mosaic.Mobile.App/Controls/TaskCardView.xaml` | 把 App UI 当作同步主路径，与用户“完全不需要 App 界面”冲突；无 UI 场景下的会话恢复与动作入口不可用。 |
| R3 | 已推送提交 `8bc0acd`（`feat: 手机端 Android 小组件与窄写（0.2.1 / versionCode 4）`）中的 `TaskWidgetActionReceiver.OnReceive` | 该提交在需求核对前完成了旧方案；其动作集包含取消归档，版本固定 0.2.1，且以保留 `mobile/` 为前提，全部与新基线冲突。 |
| R4 | 代码库全文检索：`main` 与当前工作树对 `流体云|流体|fluid|live update|liveupdate|动态岛|实时活动` 零命中 | 调研范围只覆盖仓库内代码，未覆盖厂商 SDK 与系统能力，导致方案缺少平台决策和权限前置。 |
| R5 | `docs/releases/v0.2.0-mobile.md`、`docs/releases/v0.2.1-mobile.md` | 发布说明承诺 App UI、0.2.0→0.2.1 覆盖升级与 v2 投影继承；全量删除 `mobile/` 后这些承诺失效。 |
| R6 | 旧方案 `mobile/src/Mosaic.Mobile.App/Platforms/Android/Widgets/WidgetTaskRepository.cs` | 依赖旧投影 schema 与 `ProjectionStoreFactory`；删除 `mobile/` 后不能假设这些类型仍存在，必须重建数据访问边界。 |

## 2. 前置调查（阻塞项，先于编码）

### 2.1 必须确认的平台决策

| 候选 | 能力形态 | 需要确认的具体项 | 判定标准 |
|---|---|---|---|
| OPPO ColorOS 流体云 | 状态栏胶囊 / 通知中心卡片 / 锁屏与息屏呈现 | ColorOS 版本下限、第三方接入是否开放、OPPO 开放平台资质、`ClientId`/`ClientSecret` 获取路径、是否支持点击回传完成/归档、是否需厂商推送通道、上架与分发限制 | 能在目标真机上免打开 App 展示任务，并能把“完成/归档”动作回传到本应用 |
| Android 16 Live Updates | promoted ongoing notification | `setRequestPromotedOngoing()` / `EXTRA_REQUEST_PROMOTED_ONGOING` 资格、OEM 额外门槛、`setDeleteIntent()`、系统版本覆盖 | 在支持的 Android 版本/机型上呈现为系统级实时任务，并能承载两个动作 |
| HarmonyOS 实况窗 / 服务卡片 | Live View Kit / 元服务卡片 | 是否属于用户所说“流体云”、ArkTS 工程与现有 .NET 工程的关系、签名与上架、动作回调方式 | 只有在用户确认术语指向 HarmonyOS 时才作为候选 |

### 2.2 已知调研结论

- OPPO 文档中心的“流体云”栏目对当前公开访问显示“您暂无权限查看该文档”，说明接入文档受开发者权限控制。
- 阿里云移动研发平台有 OPPO 流体云推送指南，要求先接入 Android SDK 与 OPPO 厂商通道，配置流体云 `ClientId`/`ClientSecret`，并要求 ColorOS 15 及以上。
- ColorOS 16 相关公开报道称流体云采用开放生态设计，遵循 Android 16 Live Updates 规范的应用可直接适配；该说法需以可获得的官方接口为准。
- HarmonyOS 官方资料使用“实况窗 / Live View Kit”“服务卡片 / 元服务卡片”，未见“流体云”术语。
- 代码库中没有任何流体云或 Live Updates 实现，不能复用既有抽象。

### 2.3 前置项交付物（未交付则不得进入编码）

1. 一页平台决策记录：选定平台、系统版本下限、SDK 与凭证获取方式、动作回传机制、真机型号清单。
2. 若任一候选无法确认接入资格，明确写出“不可实现”及依据，并把该形态的验收项标为未验证；不得用桌面 AppWidget 冒充流体云。
3. 认证与连接方式的接口边界定义：真实连接方式后置，但必须定义 `ServerConfigProvider` / 会话恢复接口，后续可替换，不得把配置逻辑硬编码进组件适配层。

## 3. 现状与服务端契约（已核验，勿重复调研）

### 3.1 可用写路径

- 唯一单任务写接口：`POST /v1/sync/changes`，位置 `server/src/Mosaic.Server/Sync/SyncEndpoints.cs:13-27`。
- 请求形状见 `server/src/Mosaic.Server/Sync/SyncService.cs:10-18`：`deviceId`、`kind`、`key`、`payload`、`deleted`、`baseServerRevision`、`clientRevision`、`idempotencyKey`。
- `kind` 只允许 `task|setting`；归档必须写 `deleted=false` 且 `archivedAtUtc != null`，绝不能用 tombstone 表达。
- `baseServerRevision` 必须等于当前 `sync_items.server_revision`（不存在视为 0），否则 `409 sync.conflict`，`details.current={kind,key,serverRevision,deleted,payload}`。
- 幂等键作用域是 `(user_id, idempotencyKey)`；命中时返回首次写入的 change，`replayed=true`。
- `clientRevision` 服务端接收但不参与逻辑。
- 响应为 `{change, replayed}`，`change` 含 `cursor/serverRevision/kind/key/deleted/payload/deviceId/createdAt`。
- 错误信封 `{code,message,traceId}`（可带 `details`），`details` 同时平铺到根级以兼容 0.1.0，见 `server/src/Mosaic.Server/Http/ApiPipeline.cs:42-51,87-142,125-139`。
- `Authorization: Bearer <accessToken>`，见 `server/src/Mosaic.Server/Auth/AuthSupport.cs:10-22`；认证端点全集在 `server/src/Mosaic.Server/Auth/AuthEndpoints.cs:20-422`，设备流在 `server/src/Mosaic.Server/Auth/DeviceEndpoints.cs:22-132`。

### 3.2 不可用路径

- `PUT /v1/backups`（`server/src/Mosaic.Server/Backups/BackupEndpoints.cs:12-73`）只写 `backups`/`backup_items`，不写 `sync_items`、不产生 `sync_changes`，不能作为写回路径。
- `GET /v1/sync/changes?cursor=&limit=` 是历史变更页，不是当前状态快照；`limit` 1–500，默认 200；无效 cursor 返回 400 且 `details.requiresSnapshot=true`。
- 桌面共享契约 `src/Modules/Sync/Mosaic.Sync.Contracts/SyncContracts.cs` 的 `ISyncApi` 只有 backup 上传/查询/下载，没有增量 push，不能复用。
- 服务端不校验 task payload 内的 `isCompleted` / `completedAtUtc` / `archivedAtUtc` / `restoredAtUtc` / `revision` 业务一致性，不提供单任务 GET，也不阻止并发覆盖。窄写是弱语义命令。

### 3.3 payload 形状

- 权威 DTO 字段见 `src/Modules/Tasks/Mosaic.Tasks.Contracts/TaskRequests.cs:5-13`。
- 服务端 backup 条目用 `JsonSerializerDefaults.Web`（camelCase），见 `src/Modules/Sync/Mosaic.Sync.Core/Internal/SyncService.cs:36,127`。
- 手机端 JSON 配置同样用 camelCase，见旧工作树 `mobile/src/Mosaic.Mobile.Wire/WireJson.cs:21-29`；重建时必须重新定义，不可假定旧文件保留。

## 4. 目标架构（无 App UI）

```
系统桌面 AppWidget ─┐
                    ├─ CardActionDispatcher ── WriteCommandService ── IMosaicApi.PostAsync("v1/sync/changes")
流体云 / 实况窗 ────┘                              │
                                                  ├─ SessionBootstrap（无 UI 恢复会话）
                                                  └─ TaskProjection（只读、按身份隔离）
                                                         └─ ServerConfigProvider（真实连接方式后置，接口先定）
```

### 4.1 分层约束

1. **无 UI 内核**：所有逻辑放在可被系统广播或系统卡片回调直接驱动的库中；不得依赖 `MainActivity`、`AppShell`、页面导航或前台服务保活。
2. **身份边界**：投影按 `sha256(normalizedServerOrigin + "\0" + userId)` 隔离；文件名不含邮箱、用户名或服务器明文。打开前校验 owner 与 schema；不匹配则隔离文件并拒绝展示。
3. **会话恢复**：入口语义等价于旧 `AuthSessionManager.InitializeAsync(string? serverUrl, CancellationToken)`，但需在新工程中重建。刷新令牌与 access token 只存安全存储，不写日志、普通文件或系统备份。
4. **只读投影**：任务展示源为 backup bootstrap + 后续增量变更的投影，不把 `sync_items` 直接当任务源；快照级 `serverRevision` 只作来源元数据，不能下放给每条 task。
5. **窄写**：完成与归档都提交完整 camelCase task payload，`deleted=false`，每次新动作生成新 GUID `idempotencyKey`。
6. **无 outbox**：失败不本地假写、不排队重试。
7. **刷新触发**：`onUpdate`、尺寸变化、手动刷新、同步完成、写成功都触发两种卡片刷新；`updatePeriodMillis=0`，系统最小 30 分钟轮询不可靠。
8. **配置边界**：服务器地址、登录方式、凭证获取不得写死在卡片适配层；通过可替换的 `ServerConfigProvider` 注入，真实连接方式后置。
9. **禁止项**：App 内卡片视图、WebView 收集密码、读取桌面 `mosaic.sqlite`、引用桌面 Shell/Tasks 内部程序集、忽略 TLS 错误、明文记录令牌/邮箱、取消归档。

## 5. 两种系统形态

### 5.1 Android 桌面小组件

- `AppWidgetProvider` 处理 `onUpdate`、`onAppWidgetOptionsChanged`、`onReceive`；广播耗时操作用 `goAsync()`，并设置取消令牌。
- `appwidget-provider`：`updatePeriodMillis=0`、`minWidth/minHeight`、`resizeMode`、`targetCellWidth/Height`、`widgetCategory="home_screen"`。
- `RemoteViews` 布局只显示数量、任务标题预览和状态文案；不得放用户邮箱、令牌或大段备注。
- 点击用 `PendingIntent.getBroadcast` + `FLAG_IMMUTABLE`，request code 由 `(taskId, action)` 派生。
- 广播接收器只接受 `标记完成`、`归档`、`刷新` 三类动作；`android:exported="false"`。
- 免打开 App 冷启动：进程内完成 DI 初始化 → 恢复会话 → 按身份打开投影 → 渲染；不创建 Activity。

### 5.2 流体云 / 系统级实时呈现

- 具体实现由 §2 的平台决策决定，不能直接复制 5.1 的代码。
- 必须覆盖：任务提示（标题/状态/数量）、标记完成、归档三个动作；展示与动作都必须免打开 App。
- 凭证（如 `ClientId`/`ClientSecret`）只存服务端或安全存储，不进 APK 明文配置、不进日志、不进系统备份。
- 若平台只支持展示而不支持点击回传，必须明确记录该限制，并说明两个动作无法实现；不得把“看不到按钮”当作已支持。
- 平台不支持的设备要给出降级行为：至少桌面 AppWidget 可用，流体云形态显示明确的“不可用”状态，不崩溃。
- 每种候选平台的 SDK 依赖、权限声明、系统版本下限、真机型号与验证证据要在实施记录中逐项列出。

## 6. 窄写命令语义

| 动作 | payload 变更 | `deleted` | 备注 |
|---|---|---|---|
| 标记完成 | `isCompleted=true`、`completedAtUtc=now`、`restoredAtUtc=null`、`updatedAtUtc=now`、`revision=旧+1`，其余字段原样保留 | false | `archivedAtUtc` 保持不变 |
| 归档 | `archivedAtUtc=now`、`updatedAtUtc=now`、`revision=旧+1`，其余字段原样保留 | false | 保留既有完成状态；不写 tombstone |
| 取消归档 | 不实现 | — | 用户明确排除 |

- `baseServerRevision=SyncedTask.ServerRevision`；`clientRevision=Revision+1`。
- 409：`Error.DetailsAs<SyncConflictDetailsDto>()?.Current` 解析成功时提示“任务已被其他设备修改”，不做本地假写。
- 401 / 身份失效：停止使用投影、清理令牌，卡片显示会话失效；残留 `PendingIntent` 点击不得写任意账号。
- 网络错误/超时：显示“离线，操作未提交”，状态保持不变。
- 幂等重放 `replayed=true` 按成功处理，不重复改本地 revision。
- 快速连续点击同一 `(taskId, action)` 不得产生重复本地状态或跨账号写入。

## 7. 删除、迁移与数据影响

### 7.1 删除范围与保护

1. 在实现工作树 `D:\Code\Mosaic\.claude\worktrees\practical-blackwell-0abb42`（分支 `claude/practical-blackwell-0abb42`）执行，不在主检出 `fix/peek-detach-0.18.8` 误删。
2. 删除前在旧 HEAD `8bc0acdee39fcb643e0461165ee0ba230c7e52a6` 建立备份分支或 tag，例如 `backup/mobile-pre-refactor-20261126`。
3. 删除整个 `mobile/`（源码、测试、文档、项目文件、旧 widget 资源、旧发布说明入口），并清理 `docs/mobile-auth-sync-plan.md`、`docs/releases/v0.2.0-mobile.md`、`docs/releases/v0.2.1-mobile.md` 中已失效的承诺；保留 git 历史作为回滚依据。
4. 主检出的未跟踪规划文件 `docs/mobile-refactor-plan.md` 由本规划会话维护，实现会话不得改动。

### 7.2 迁移验收项（AGENTS.md 强制）

- 旧安装的投影库、令牌、widget provider、快捷方式与旧 APK 不再被新版本读取；必须明确写“不迁移”而不是静默失败。
- 升级后首次运行需要从服务器 backup 重建；无 backup 时显示 `NeedsRestore`，不得展示旧缓存或空列表冒充同步成功。
- 旧账号 A 的投影不得被账号 B 读取；旧 `PendingIntent` 不得写入新身份。
- 卸载重装、覆盖安装、换号、撤销设备四种场景各给一条验收记录。
- 桌面与服务端的任务数据不受影响；回滚路径必须写清如何恢复旧分支/旧 APK 以及旧投影的归属校验。

## 8. 预计改动位置（实现时写最终文件、类型、方法与行号）

### 删除

- `mobile/` 全部内容。
- `docs/mobile-auth-sync-plan.md`、`docs/releases/v0.2.0-mobile.md`、`docs/releases/v0.2.1-mobile.md` 中失效内容；如需保留历史，改为明确标注“已作废”。

### 新增（路径按平台决策细化）

- `mobile/src/Mosaic.Mobile.Core/`：无 UI 内核（会话、配置边界、投影、只读任务查询）。
- `mobile/src/Mosaic.Mobile.Sync/`：backup bootstrap、增量分页、cursor 恢复、窄写命令。
- `mobile/src/Mosaic.Mobile.App/Platforms/Android/Widgets/`：AppWidget provider、动作接收器、RemoteViews 布局与资源、manifest 注册。
- `mobile/src/Mosaic.Mobile.App/Platforms/Android/FluidCloud/` 或按平台决策新建的工程：流体云/实时呈现适配器、凭证安全存储、动作回传。
- `mobile/tests/`：窄写请求构造、409 解析、幂等重放、身份隔离、两种卡片适配器的单元测试。
- `docs/implementation-status.md`（或对应发布说明）：逐项写根因位置（§1）与改动位置。
- 新版本发布说明（版本号待定）。

### 改动

- 工程解决方案与构建配置：按新模块装配，不沿用旧 `versionCode`。
- 安全约束检查清单：令牌不落日志/备份、仅 HTTPS、无 WebView 密码、退出/切号/撤销清理缓存与令牌。

## 9. 验收矩阵

所有项必须给出自动化测试或明确手工验证证据；未执行项写“未验证”。

| ID | 场景 | 预期 |
|---|---|---|
| P01 | 平台决策记录 | 明确选定平台、系统版本下限、SDK、凭证、动作回传方式、真机型号；未完成则后续项不得标通过 |
| P02 | 流体云接入资格 | 有官方或可核验的接入依据；权限门未解除时写明不可实现，不用 AppWidget 冒充 |
| H01 | 无 UI 冷启动 | 不打开 App，系统回调可完成会话恢复、投影打开、任务渲染 |
| H02 | 无界面 | 新工程无 Activity 页面、无 App 内卡片列表、无设置页 |
| H03 | 连接方式后置 | 服务器配置通过可替换接口注入；更换方式不改动卡片适配层 |
| H04 | 身份隔离 | owner 不匹配、投影损坏、库缺失分别显示明确状态，不读其他 identity |
| H05 | 换号 / 退出 / 撤销 | 旧任务不可见、旧 `PendingIntent` 不写新账号、令牌与投影清理 |
| D01 | 任务提示 | 展示未归档任务数量与标题；无任务显示空状态；不展示其他账号数据 |
| D02 | 标记完成 | `isCompleted=true`、`completedAtUtc=now`、`deleted=false`、`archivedAtUtc` 不变；写后卡片更新 |
| D03 | 归档 | `archivedAtUtc=now`、`deleted=false`；不进 tombstone；完成状态保留 |
| D04 | 不支持的操作 | 无取消归档、无创建/编辑/删除、无定时通知入口 |
| W01 | AppWidget 添加 | 系统小组件列表出现 provider，可添加、可调整尺寸、可刷新 |
| W02 | AppWidget 布局 | 小/大尺寸无半行截断，深色模式与字体放大可读，文案无用户敏感信息 |
| W03 | AppWidget 广播 | 仅完成/归档/刷新三类动作被接受；`android:exported=false`；request code 按 taskId+action 派生 |
| F01 | 流体云展示 | 选定平台的真机上免打开 App 显示任务提示 |
| F02 | 流体云动作 | 标记完成、归档两个动作在该平台真机上实际回传成功 |
| F03 | 平台降级 | 不支持的设备显示明确不可用，不崩溃；AppWidget 仍可用 |
| S01 | 失败语义 | 离线/超时/409/401 分别映射明确文案；失败不本地假写、不排队 |
| S02 | 幂等 | 重放 `replayed=true` 按成功处理，不重复改本地 revision |
| S03 | 安全 | 无令牌/邮箱进日志、备份或布局资源；仅 HTTPS；无 WebView 密码入口 |
| M01 | 删除范围 | `mobile/` 全量删除；旧发布说明承诺已作废；备份分支存在 |
| M02 | 升级/回滚 | 覆盖安装、卸载重装、换号、撤销设备四条路径有验收记录；回滚不串身份 |
| B01 | 构建与测试 | 受影响项目构建与定向测试通过；不设 `DOTNET_CLI_UI_LANGUAGE`；未跑项写“未验证” |
| B02 | 交付单元 | 源码、测试、用户可见行为、发布说明、实施记录在同一次提交；含根因位置与改动位置 |

## 10. 实施顺序与分发边界

1. **阶段 0（阻塞）**：完成 §2 平台决策与接口边界；不写功能代码。若平台不可接入，明确回报而不是替换成 AppWidget。
2. **阶段 1**：在备份分支保护后删除 `mobile/` 全量内容与失效文档承诺。
3. **阶段 2**：重建无 UI 内核（配置边界、会话恢复、只读投影、备份 bootstrap 与增量分页）。
4. **阶段 3**：实现窄写命令与两类卡片适配器（桌面 AppWidget、平台决策后的流体云/实时呈现）。
5. **阶段 4**：测试、发布说明、实施记录、版本号与构建配置；按 AGENTS.md 一次提交完成全部交付。
6. 由一个实现会话独占完成上述改动，不跨会话或跨代理拆分同一次需求变更。
7. 测试只跑受影响项目；全量测试只在发布前执行；不得设置 `DOTNET_CLI_UI_LANGUAGE=en`。

## 11. 发布与回滚

- 版本号待定；不得沿用 `0.2.1` / `versionCode 4`。新版本号由实施记录与发布说明统一。
- 发布说明必须列出：§1 的根因位置、§8 的改动位置、`mobile/` 全量删除对旧安装的影响、平台决策与未验证项。
- 本轮不生成或发布桌面 MSI，不改 `main`，不改 Coolify 分支。
- 下载方式、安装渠道、连接方式后置；发布说明中明确写“未配置”。
- 回滚：回退到备份分支 `backup/mobile-pre-refactor-20261126` 或旧提交 `8bc0acd`，重装旧 APK；恢复旧投影前必须校验身份归属，禁止把账号 A 的缓存恢复给账号 B。

## 12. 边界与安全约束

- 操作范围仅限 `mobile/` 与计划涉及的手机端文档；桌面 `src/`、`server/`、发布流水线冻结。
- 不向外部服务发送用户名、项目名、邮箱或其他个人细节；不提交 `.env`、`credentials.json`、`.claude/settings.local.json`。
- 密码、邮箱验证码、授权码、access/refresh token、deviceCode 不写日志、普通文件或系统备份。
- 正式环境只允许 HTTPS，不提供忽略证书错误的继续选项；不在应用内嵌 WebView 收集密码。
- 退出、切换服务器、设备撤销时清理对应账号缓存和令牌。
- 手机端不得读取桌面 `mosaic.sqlite`，不得引用桌面 Shell/Tasks 内部程序集。
- “任务提示”本轮只做常驻展示；定时提醒需要 due date 与服务端支持，不在范围内。
- `attachmentCount` 不是稳定 wire 字段，不展示。
- Windows PowerShell 5.1 下含中文无 BOM 脚本需带 BOM 或用 Python 复算。
