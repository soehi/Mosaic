# Mosaic Android 客户端（M3 附件与导航动效预览）

Kotlin + Jetpack Compose（Material 3 Expressive）的原生手机客户端。旧 `mobile/`（.NET 无界面宿主 + AppWidget）作为协议与配对语义参考。

M2 提供账户登录、注册与找回密码、扫码配对、v2 双向同步、任务读写、离线 outbox、409 冲突处理和桌面小组件。M3 预览可从任务详情选择文件上传、下载已有附件并交给系统应用打开，也加入任务详情进退、底部标签和任务列表动效。上传文件需要联网，上传成功后任务引用交由 outbox 同步。

## 1. 环境与构建

| 项 | 本机已验证值 |
|---|---|
| JDK | 21（`C:\Program Files\Microsoft\jdk-21.0.13.102-hotspot`） |
| Gradle | 9.9.2（wrapper，已在本机缓存） |
| AGP | 9.5.2（内置 Kotlin 2.2.10） |
| KSP | 2.2.10-2.0.2（Room codegen） |
| compileSdk | 37.1（`compileSdkMinor = 1`），targetSdk 36，minSdk 26 |
| Android SDK | `D:\Android\Sdk`（`local.properties`） |

```powershell
$env:JAVA_HOME = "C:\Program Files\Microsoft\jdk-21.0.13.102-hotspot"
cd D:\Code\Mosaic\mobile-android
.\gradlew.bat assembleDebug
.\gradlew.bat :core:testDebugUnitTest :app:testDebugUnitTest
```

产物：`app/build/outputs/apk/debug/app-debug.apk`（Debug `applicationId = app.mosaic.tasks.debug`，Release 仍为 `app.mosaic.tasks`）。

### 发布签名（Release）

Release 使用正式证书签名，证书与 0.3.17 相同（SHA-256 `33:48:6E:…:D6:01`），包名保持 `app.mosaic.tasks`，供已有安装直接覆盖升级。Keystore 与口令不进仓库，构建前必须设置四个环境变量：

```powershell
$env:MOSAIC_KEYSTORE = "E:\keystore\mosaic-release.keystore"
$env:MOSAIC_KEY_ALIAS = "mosaic-release"
$env:MOSAIC_KEYSTORE_PASS = "<keystore 口令>"
$env:MOSAIC_KEY_PASS = "<私钥口令，PKCS12 通常与库口令相同>"
# 配对 App Link 域名，必须与线上 assetlinks.json 的 host 一致；默认已是 mosaic.bansonic.top。
$env:MOSAIC_PAIRING_HOST = "mosaic.bansonic.top"
cd D:\Code\Mosaic\mobile-android
.\gradlew.bat --offline :app:assembleRelease
```

配对域名解析优先级：`-Pmosaic.pairingHost=<host>`（最高）→ 环境变量 `MOSAIC_PAIRING_HOST` → 默认 `mosaic.bansonic.top`。三者都缺省时不再回落到示例域名，正式包清单里的 `https://<pairingHost>/device/mobile/connect` 默认指向线上域名。换域名部署时改 `MOSAIC_PAIRING_HOST` 或 Gradle 属性，并同步更新服务器 `/.well-known/assetlinks.json`。

签名配置在 `app/build.gradle.kts` 的 `signingConfigs.release`，只读取上述环境变量，不读取 `gradle.properties` 或本地文件。任一签名变量缺失时 `:app:assembleRelease` 会在 `packageRelease` 前明确失败（提示缺少的变量名），不会产出 `app-release-unsigned.apk`。已签名包用 `apksigner verify --print-certs -v` 检查，应显示 v2/v3 通过且证书指纹为 `33486efa…b3dd601`；再用 `aapt2 dump xmltree --file AndroidManifest.xml` 确认配对 intent-filter 的 `android:host` 与 `android:scheme`。

发布步骤：构建后把 `app-release.apk` 复制为 `deploy/mosaic-mobile-<version>-release.apk`，更新 `deploy/release.json` 的 `apk` 与 `sha256`；`deploy/assetlinks.json` 仅在换证书时需要改。当前发布版本为 `0.4.0`（versionCode 23），清单与 SHA-256 见 `deploy/release.json`。

Debug 包名的 `.debug` 后缀是硬性约定：正式 .NET Android 客户端（0.3.17）使用 `app.mosaic.tasks` 且签名不同。不带后缀的 Debug APK 安装时会要求先卸载正式版，正式版的小组件实例与本地数据会一并消失。带后缀后两个版本可在同一设备共存，正式版的小组件不受影响。

构建约定（不要随手改）：

- AGP 9 内置 Kotlin，**不要**再应用 `org.jetbrains.kotlin.android`。
- KSP 2.2.10 仍通过 `kotlin.sourceSets` 注册生成目录，因此 `gradle.properties`
  保留了 `android.disallowKotlinSourceSets=false`；升级到支持内置 Kotlin 的 KSP 后可移除。
- 本机 `repo.maven.apache.org` 无法解析，`settings.gradle.kts` 显式使用
  `https://repo1.maven.org/maven2`；换网络环境可按需恢复 `mavenCentral()`。
- 配对域名默认 `mosaic.bansonic.top`。发布/联调时覆盖（`-P` 优先于环境变量）：

```powershell
$env:MOSAIC_PAIRING_HOST = "tasks.example.com"
.\gradlew.bat assembleDebug -Pmosaic.pairingHost=tasks.example.com
```

- 服务器地址输入框默认**留空**（仅预填上次成功地址）；`-Pmosaic.suggestedServer=https://...`
  可给占位建议值，但不会自动连接。

## 2. 模块与后续拆分点

M1 合并为两个模块，边界按计划 §3.1 预留：

```
mobile-android/
  core/   # Android library：wire DTO、地址/深链、Ktor API、Keystore 会话、Room、同步引擎
  app/    # Compose UI、ViewModel、偏好、主题、手工依赖装配
```

计划中的拆分点（M2/M3 按需落地，不影响当前包结构）：

| 计划模块 | 当前所在位置 | 拆分触发条件 |
|---|---|---|
| `:protocol` | `core/wire` + `core/network` | 需要独立 JVM 编译或第二个客户端复用 |
| `:storage` | `core/data`（Room + `RoomSyncStore`） | 引入写队列/迁移工具时 |
| `:sync` | `core/sync`（`SyncEngine`、`SyncRunner`） | 加入写命令与冲突合并时 |
| `:auth` | `core/auth`（KeystoreTokenStore、SessionManager） | 接入生物识别/多账户时 |
| `:design` | `app/ui/theme` + `app/ui/common` | UI 组件被多个入口复用 |
| `:navigation` | `app/ui/MosaicApp.kt` | 页面超过 3 个 Tab + 详情层级时引入 Navigation |
| 依赖注入 | `app/AppContainer.kt` 手工装配 | 模块拆分或后台 Worker 增多时迁移 Hilt |

## 3. 目录与数据流

```
core/
  config/     ServerAddress（HTTPS/回环规则）、PairingDeepLink（43 位 reference + server origin）
  wire/       v2/auth DTO、WireJson（ignoreUnknownKeys）、ApiException
  network/    MosaicApi（`/v1` 映射）、HttpClientFactory（OkHttp、无重定向）
  auth/       TokenStore/KeystoreTokenStore、DeviceIdentity、SessionManager（刷新/401/恢复）
  data/       Room 实体/DAO、TaskMapper、TaskRepository、RoomSyncStore、
              TaskWriter（本地优先写入）、TaskMutations、RoomOutboxStore、ConflictPlanner
  sync/       SyncGateway、SyncStore、SyncEngine、SyncRunner、SyncCoordinator、
              TaskCommands（命令 JSON）、Outbox（PendingOperation/OutboxPusher）
app/
  ui/auth/      登录/注册/忘记密码
  ui/pairing/   深链、应用内扫码与 6 位确认码轮询
  ui/tasks/     未完成/已完成/已归档 + 搜索 + 下拉刷新 + 详情读写 + 新建/编辑/删除对话框 + 冲突横幅
  ui/account/   会话信息、重新校验、退出
  ui/settings/  主题/动态取色/语言/清缓存/关于
  widget/       TaskWidgetProvider（桌面小组件：未完成数量 + 最多 3 条标题）
```

桌面小组件：`widget/TaskWidgetProvider` 读取当前账号 Room 缓存，显示未完成数量与最多 3 条标题，同步完成与会话变化时刷新，点按打开应用。设置页「添加桌面组件」调用 `AppWidgetManager.requestPinAppWidget`；桌面不支持时回退到长按桌面的「微件」列表。

同步语义（与 `server/src/Mosaic.Server/Sync` 对齐）：

1. `GET /v1/sync/capabilities` 取 `protocol/epoch/migrationState`；
2. 无基线、`bootstrapped=false` 或 epoch 变化 → `POST /v1/sync/snapshots`（返回自包含体）整体替换；
3. 先发送 outbox：`POST /v1/sync/changes` 串行逐条，成功后应用回执；
4. `GET /v1/sync/pull?deviceId&cursor&epoch&limit` 循环，直到 `hasMore=false`；
5. 每页“应用变更 + 推进游标”在同一个 Room 事务内；游标/epoch 409 时重建快照一次，
   流程见 `docs/mobile-complete-client-plan.md` §3；
6. 只处理 `kind=task`；附件元数据来自任务 payload / 快照 `attachments`；`setting` 与未知 kind 跳过。

写入与离线（M2）：

- 所有修改先写 Room（界面立即生效），再在同一个事务里写 `outbox`；同一任务只保留一条 pending
  命令（重复点击合并），`operationId` 为 32 位幂等键，重试沿用同一值。
- 发送失败按 1s→2s→…→60s 指数退避；进程重启后 `sending` 自动恢复为 `pending`。
- 409 `sync.conflict` 暂停队列并在任务列表显示冲突横幅：服务端当前版本、覆盖本地、保留本地重试
  （以服务端 revision 为基线换新 `operationId` 重发）。
- 409 `sync.epoch_floor_mismatch` 触发快照重建；重建时快照不会覆盖有 outbox 的任务，
  本地意图重新叠加后 outbox 重排到新基线。
- 状态条优先级：正在同步 → 离线修改（N 条）→ 同步失败（错误码）→ 最近同步时间。

附件（M3 预览）：

- 添加：系统文件选择器选文件 → manifest（`GET /v1/attachments`）预检 `maxBytes` 与剩余配额 →
  流式复制到 `cache/attachment-upload-tmp` 并计算 SHA-256 → `PUT /v1/attachments/{id}?taskId&fileName`
  带 `X-Mosaic-Sha256` → 同一事务写附件行、payload 引用（revision+1）与 outbox。每任务最多 10 个。
- 上传与同步共用同一账号锁；任务仍有已尝试但回执不明的命令时拒绝上传，避免 409 `sync.attachment_conflict`。
- PUT 前在 `noBackupFilesDir/attachment-uploads` 落盘意图：服务端已收件但引用未落库（进程被杀）时，
  下次同步按服务端清单核对后补写引用。
- 下载：按 server+account 隔离缓存；必须有本地附件行；大小与 SHA-256 双校验后 `.part` 原子发布，
  再经 FileProvider 交给系统应用打开。服务端 DELETE 已禁用，客户端不提供删除入口。

安全边界：

- 令牌：AES-256/GCM 密钥在 Android Keystore，密文写私有 SharedPreferences；Keystore 失效直接报错，不回退明文。
- 会话：重启先读本地令牌（离线可用），`/v1/auth/me` 成功后解除 `degraded`；401 刷新一次，`auth.*` 失败清会话。
- 地址：HTTPS 必须；HTTP 只允许 localhost/127.x/::1；不提供忽略证书选项。
- 配对：只接受 HTTPS 深链与 43 位 reference；回环 HTTP 明确拒绝；6 位确认码由 `/claim` 返回、`/poll` 轮询。
- 日志：不打印令牌、密码、验证码与完整邮箱。

## 4. 配对深链

Manifest 声明：

- `https://<pairingHost>/device/mobile/connect#<43 位 reference>`（`autoVerify=true`）
- `mosaic://pair?reference=<43>`（无域名部署/调试）

HTTPS 深链用链接里的 scheme、host 和 port 预填服务器地址，并更新 reference。自定义 scheme 只更新 reference。点击开始后才发送 `/claim`。返回或取消会停止本机申请与轮询，轮询以服务端给出的剩余有效期为上限。
正式发布需要服务器 `/.well-known/assetlinks.json` 与本应用签名一致，并把 `pairingHost` 指到实际域名。

配对页另有「扫描二维码」入口：应用内用 CameraX 预览，ZXing 直接解码相机 Y 平面，不依赖系统相机、浏览器或 App Link 校验，因此没有 `assetlinks.json` 的调试环境也能扫码。首次打开扫描时申请 `CAMERA` 权限；拒绝权限或设备无相机时提示改用下方 reference 手动配对。扫码成功后自动填入服务器地址与 reference 并发起 `/claim`，随后仍由桌面端输入 6 位确认码确认。

## 5. 本机联调

```powershell
# 终端 1：服务端（示例数据目录，勿写入仓库）
$env:MOSAIC_DATA_DIR = "$env:TEMP\mosaic-mobile-m1"
dotnet run --project D:\Code\Mosaic\server\src\Mosaic.Server --urls http://127.0.0.1:5080

# 终端 2：模拟器/真机端口反向，让手机上的 127.0.0.1:5080 指向本机
adb reverse tcp:5080 tcp:5080
adb install -r D:\Code\Mosaic\mobile-android\app\build\outputs\apk\debug\app-debug.apk
```

登录页服务器地址填 `http://127.0.0.1:5080`（仅回环允许 HTTP）。配对接口要求 HTTPS；
本机开发用登录即可，配对需反向代理出 HTTPS 地址。

## 6. 缓存升级与账号切换

- 每组规范化服务器地址与服务端账号 ID 有独立的 Room 数据库。任务、附件、epoch、游标与 outbox 随账号隔离，离线重启读取当前账号的缓存。
- 数据库 v1→v2 只新增 `outbox` 表（`MIGRATION_1_2`），已有任务缓存、账号库与同步游标保留；升级后待发送队列为空，已有的本地修改不受影响。
- 从旧 M1 Debug APK 覆盖安装时，旧 `mosaic-tasks.db` 留在应用私有目录。旧库没有可信的账号归属信息，新版首次在线同步从服务端重新建立快照。原令牌仍有效时可以继续使用，首次同步前离线列表为空。
- 旧版 M1 Debug（无后缀，`app.mosaic.tasks`）与新版（`app.mosaic.tasks.debug`）是两个独立应用，升级前先卸载旧版，避免桌面上留下两份 Mosaic。
- 退出登录保留各账号缓存。设置页的清缓存仅清理当前账号。卸载应用由系统删除该应用的数据。
- 已安装正式 .NET Android 客户端的设备不需要卸载正式版：Debug 以 `.debug` 后缀共存。正式覆盖升级仍等 M5 的同证书、更高版本号 APK。
- 如果此前误装过无后缀的 M1 Debug，正式版已被替换：先卸载 `app.mosaic.tasks`，安装 `deploy/mosaic-mobile-0.3.17-release.apk` 恢复正式版与桌面小组件，再安装新的 `app.mosaic.tasks.debug`。

## 7. M2 明确不做

- 附件下载/打开/上传；
- 小组件的完成/归档动作与 Glance 重做（当前为只读 RemoteViews 组件）、WorkManager 周期同步、推送；
- 服务端、桌面端、`mobile/` .NET 工程改动。
