# Mosaic 跨端同步、迁移与恢复契约（阶段 0）

状态：**阶段 0 验收基线，功能未实现**。基线为 `fix/peek-detach-0.18.8@3b7617d`；本阶段只交付协议文档和 golden fixture，不声称任何功能已经实现。阶段 1 的三个实现会话只能在本契约内补实现细节，变更 wire 或迁移语义必须先回到本文件。当前没有已知的协议矛盾；第 10 节列出尚待实现与故障验证的开放风险。

## 1. 根因与不可破坏的不变量

### 1.1 根因位置

以下行号均对应上述基线，不是本次已修改的功能位置：

| 根因位置 | 触发条件 | 出错原因 |
|---|---|---|
| `server/src/Mosaic.Server/Backups/BackupService.cs:57-270`（`BackupService.UploadAsync`） | 桌面整包上传 | `backup_items` 独立写入，`revision` 来自桌面；不更新 `sync_items`，也不校验手机已提交的逐项版本。 |
| `server/src/Mosaic.Server/Backups/BackupService.cs:145-188,243-252`（`UploadAsync`） | 同秒上传、历史裁剪后建快照 | 最新快照按 `created_at,rowid` 排序，`sync_cursor=MAX(seq)` 可能把未纳入快照内容的增量当作已覆盖。 |
| `server/src/Mosaic.Server/Sync/SyncService.cs:88-101`（`PushAsync`） | 同一幂等键发送不同请求 | 只按 `(user_id,idempotency_key)` 查回第一条日志，没有请求摘要，误判为 replay。 |
| `server/src/Mosaic.Server/Sync/SyncService.cs:69-82,296-334`（`PushAsync/PruneHistoryAsync`） | 回执随日志裁剪 | 回执与日志同生命周期，裁剪后无法区分“已提交”与“可重做”。 |
| `server/src/Mosaic.Server/Sync/SyncService.cs`（全文件） | 非法任务进入同步日志 | 未校验 `TaskItemDto` 的 key/id、必填时间、状态和字段范围。 |
| `src/Modules/Sync/Mosaic.Sync.Core/Internal/SyncService.cs:117-178,180-267`（桌面 `UploadCoreAsync/DownloadAndReplaceAsync`） | 自动备份或手动恢复 | 桌面没有增量 outbox；恢复在完整校验前删附件、替换任务和设置，失败留下半套状态。 |
| `src/Modules/Storage/Mosaic.Tasks.Sqlite/Internal/SqliteTaskRepository.cs:86-87`（`DeleteAsync`） | 删除后离线或旧客户端重放 | 物理删除且没有服务端版本/tombstone，无法阻止旧任务复活。 |
| `mobile/src/Mosaic.Mobile.Core/Commands/TaskCommandService.cs:32-43,95-128` | 手机离线点击、超时、双击或进程死亡 | 无持久 outbox；每次生成新幂等键；把传输失败写成“未提交”，可能重复执行。 |
| `mobile/src/Mosaic.Mobile.Core/Sync/SnapshotBootstrapService.cs:24-31,154-164` | 手机从快照建立基线 | 每项 `serverRevision` 被置 0，之后写入的基准不是该项真实版本。 |
| `mobile/src/Mosaic.Mobile.Core/Projection/TaskProjection.cs:171-200,423-483` | 重复页、迟到响应、删除后旧响应 | upsert 不拒绝旧 `serverRevision`；tombstone 被直接删除，迟到旧响应可复活任务。 |
| `src/Modules/Sync/Mosaic.Sync.Core/Internal/SyncService.cs:411-449` 与 `server/src/Mosaic.Server/Attachments/AttachmentService.cs:61-230` | 旧桌面镜像附件或同 ID 重传 | 无版本基准的镜像删除会删其他设备新文件；DB 提交和文件移动分离，可能出现行在文件不在。 |

### 1.2 冻结不变量

1. **服务端唯一事实源**：每个 `(ownerKey,kind,key)` 只有 `sync_items` 一行权威当前状态；客户端本地意图不自动成为权威。`ownerKey=SHA-256(normalizedOrigin + NUL + userId)` 仅用于客户端分区，wire 仍以认证后的 `user_id` 为权威身份。
2. **快照只是一致物化**：`backup_items` 不得独立演化。v2 快照项及 cursor 从同一 SQLite 事务的同一一致性视图生成；每项真实 `serverRevision>0`，不得写 0、客户端 Revision 或快照级版本替代。变更日志需保留一条连续 `seq` 链；删除历史时只推进 floor，不能留下“游标附近缺一行但客户端不知情”的静默空洞。
3. **版本只增不倒退**：账户级 `sync_counters.revision` 是一次原子命令的分配序号；`sync_changes.seq` 是每条 change 的日志 cursor。同一 aggregate 的 task/attachments 共享一个 serverRevision，因此服务端事务修订与 cursor 数值不再保证相等。cursor 对客户端是不透明十进制字符串，不能按时间解释。
4. **基准是写入的版本条件**：客户端用 `baseServerRevision` 记录产生本地修改时依据的权威版本。若 B 编辑的是 r2，拉取 r3 后仍须保留 r2 基准，直到基于 r3 重新物化意图。服务端在写事务内比较认证账号下同一项目的当前版本。版本相符即可写入，`baseProof` 仍参与请求摘要，供兼容旧客户端。服务端为已接受的命令持久化 `{baseServerRevision,requestSha256,resultingServerRevision}`。
5. **删除是一等状态**：服务端和桌面保留 tombstone；手机展示投影可移除行，但必须保留版本墓碑。相同 ID 的新创建只有显式携带已见 tombstone 版本才能进行，不能由旧快照缺行推导删除。
6. **离线用户意图持久化**：本地任务变更和 outbox 同事务提交。手机断网也能完成/归档并显示“待同步”；超时、断连、进程死亡均为 Unknown 或待重试，绝不显示“确定未提交”。
7. **重放不比摘要不得成功**：`clientOperationId` 与旧 `idempotencyKey` 同值；同键同摘要返回原回执，同键不同摘要永远 `409 sync.idempotency_mismatch`。
8. **冲突不静默覆盖**：本地意图、权威项及基准都保留到用户处理或明确的冲突策略完成。禁止“收到 409 就删除 outbox/覆盖本地意图”。
9. **恢复不先破坏**：任务、设置、同步元数据、附件全部下载并校验到暂存区后，一次本地事务切换；任一点失败或取消，原库不变。
10. **不承诺新旧无损混用**：保留 `/v1` 旧读取和响应字段，新服务端拒绝旧整包写入。新旧客户端混合部署是受限升级窗口，不是支持的长期拓扑。

## 2. 数据模型与规范化

### 2.1 服务端追加表/列

仅追加迁移，不改 `Schema.Migration1..4`。推荐新增表如下；实现可调整 SQL 类型，不得改变约束：

```sql
-- 每个账户只有一个权威日志；sequence_epoch 防恢复/重建把旧 cursor 当新 cursor。
CREATE TABLE sync_epochs(
    user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    epoch TEXT NOT NULL,                 -- 随机 128-bit，小写 hex
    migration_state TEXT NOT NULL,       -- legacy|ready
    created_at INTEGER NOT NULL);

-- 旧整包只能作为迁移证据保存，不在 sync/backups 的可恢复链内。
CREATE TABLE legacy_backup_archives(
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    device_id TEXT NOT NULL,
    content_sha256 TEXT NOT NULL,
    body_json TEXT NOT NULL,
    received_at INTEGER NOT NULL,
    import_state TEXT NOT NULL DEFAULT 'pending', -- pending|reviewed|adopted
    UNIQUE(user_id,device_id,content_sha256));

CREATE TABLE sync_commands(
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    base_server_revision INTEGER NOT NULL,
    base_proof_json TEXT NOT NULL,        -- 快照/已接受回执链的来源证据
    kind TEXT NOT NULL,
    item_key TEXT NOT NULL,
    request_sha256 TEXT NOT NULL,        -- 64 位小写 hex
    outcome TEXT NOT NULL,               -- applied|conflict|rejected
    server_revision INTEGER,             -- applied 时为该项真实版本
    receipt_json TEXT NOT NULL,          -- 含完整原始 changes；账户生命周期内物理保留
    created_at INTEGER NOT NULL,
    PRIMARY KEY(user_id, operation_id));

-- 本阶段统一 attachments 增加同步版本，而不是客户端全库镜像。
ALTER TABLE attachments ADD COLUMN server_revision INTEGER NOT NULL DEFAULT 0;
ALTER TABLE attachments ADD COLUMN deleted INTEGER NOT NULL DEFAULT 0;
ALTER TABLE attachments ADD COLUMN deleted_at INTEGER;
ALTER TABLE attachments ADD COLUMN added_at_utc TEXT; -- 原 created_at 的 RFC3339 原值，迁移可重建

-- 首次接管证据，不随同步日志清理。
CREATE TABLE sync_migration_conflicts(
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    kind TEXT NOT NULL,
    item_key TEXT NOT NULL,
    base_server_revision INTEGER NOT NULL,
    authoritative_json TEXT,             -- null 表示当前不存在；tombstone 也保留
    local_payload_json TEXT,             -- 原始桌面/快照候选
    local_client_revision INTEGER NOT NULL,
    source TEXT NOT NULL,                -- legacy_snapshot|legacy_desktop|legacy_incremental
    provenance_json TEXT NOT NULL,
    status TEXT NOT NULL,                -- pending|resolved|abandoned
    created_at INTEGER NOT NULL,
    resolved_at INTEGER,
    resolution_operation_id TEXT);
CREATE INDEX ix_sync_migration_pending
    ON sync_migration_conflicts(user_id,status,kind,item_key);
```

现有 `sync_items` 增加 `origin_operation_id TEXT NULL`、`schema_version INTEGER NOT NULL DEFAULT 2`；`sync_changes` 增加 `epoch TEXT NULL`、`origin_operation_id TEXT NULL`、`schema_version INTEGER NOT NULL DEFAULT 2`。`sync_cursors` 只作遥测，不能当作客户端已确认权限或安全边界。

**索引与事务约束**：

- `sync_items PRIMARY KEY(user_id,kind,item_key)`；`sync_changes UNIQUE(user_id,seq)`，索引 `(user_id,server_revision,seq)`；v2 行 `server_revision>0`。同一原子命令可产生多条 change，共享一个 serverRevision，但每条有唯一 seq。附件在 `sync_items` 以 `kind=attachment,item_key=id` 保存，现有 `attachments` 表是 blob/元数据的实现投影，不能成为另一份可独立推进的同步事实源。
- `sync_commands` 回执独立保存；日志裁剪不得删回执。**本协议不设日期过期，回执在账户生命周期内物理保留**，仅账户删除或显式销毁整账户同步数据时级联删除。`sync_items.origin_operation_id` 必须有索引 `(user_id,origin_operation_id)`，以支持 Unknown 对账；不是每个设备一条记录的唯一约束。
- 成功命令在**一个 `Database.WriteAsync` 事务**中依次完成：校验回执摘要 → 读当前项 → 比较基准 → 分配版本 → 写 `sync_items` → 写 `sync_changes` → 写 `sync_commands.receipt_json`。任何一步失败都整体回滚。
- 生成快照在**同一个读事务**中读取 epoch、`MAX(seq)`、`sync_items` 当前行、附件 tombstone 和保留的迁移冲突数；先固定 `cursor`，再只读 `seq<=cursor` 对应状态。禁止先取 MAX 后另开连接读内容。
- 服务端时间只用于展示、过期和审计，不参与“谁更新谁赢”。

### 2.2 桌面本地 schema

新增 `sync_local_items`、`sync_attachment_changes`、`sync_outbox`、`sync_conflicts`、`sync_meta`、`sync_restore_sessions`；任务业务表与 outbox 必须共用 `IDatabaseSession.TransactionAsync`：

```text
sync_local_items(
  owner_key,kind,key, payload_json NULL, local_revision INTEGER,
  server_revision INTEGER NOT NULL DEFAULT 0,
  deleted INTEGER NOT NULL, sync_state TEXT, -- clean|dirty|conflict
  base_payload_json NULL, base_deleted INTEGER NOT NULL,
  updated_at_utc TEXT, PRIMARY KEY(owner_key,kind,key))
sync_attachment_changes(
  owner_key,operation_id,attachment_id,base_server_revision,
  payload_json NULL,deleted INTEGER NOT NULL,base_proof_json NULL,
  PRIMARY KEY(owner_key,operation_id,attachment_id))
sync_outbox(
  owner_key,operation_id,device_id,kind,key,request_json,request_sha256,base_proof_json NULL,
  base_server_revision,client_revision,depends_on NULL,
  state TEXT, -- queued|in_flight|unknown|conflict|blocked
  attempt_count,next_attempt_at_utc,last_error_code,created_at_utc,
  PRIMARY KEY(owner_key,operation_id))
sync_conflicts(
  owner_key,conflict_id,kind,key,base_server_revision,
  local_operation_id NULL,authoritative_json NULL,local_payload_json NULL,
  reason,status,created_at_utc,resolved_at_utc)
sync_meta(owner_key,epoch,cursor,baseline_snapshot_id,render_version,migration_state)
```

- `local_revision` 仅本机递增，绝不当全局版本。`server_revision=0` 只表示本机从未见过该项，不是可上传整个数据库的许可。
- 每次本地创建/更新/完成/归档/删除，任务数据、`sync_local_items` 和 outbox 必须同库事务提交。删除写 `deleted=1,payload_json=NULL`，保留 `base_payload_json` 供冲突展示。
- **意图与已物化命令分开标识**：`intentId/intentGeneration` 标识用户最新意图；`clientOperationId` 标识一条不可变 HTTP 命令。未发送且尚未物化请求的意图可以合并/替换，此时可复用尚未发送的 operationId，并在最终物化时一次性生成 request/digest。请求一旦物化（尤其进入 `in_flight/unknown`）operationId/request/digest 永久不可变；confirmed 之后的新意图必须使用新 operationId。重试永远复用完整 `request_json`。登录前也可入队；未登录不访问网络。
- 每项 only-one-inflight；严格按 `depends_on` 和创建顺序发送。收到 confirmed 后原子地删除/标记回执、更新基准并推进下一项；拉取不能越过未处理 dirty 项直接清除本地意图。
- `sync_conflicts` 至少保存“保留远端、保留本地、复制本地副本、放弃删除”所需的原始数据，不能只保存一句错误文案。

### 2.3 手机本地 schema 与同任务连续操作

手机按 owner 使用 SQLite 新 schema（不复用 SharedPreferences 为任务事实源）：`tasks`、`task_tombstones`、`projection_meta`、`command_queue`、`sync_conflicts`。`tasks` 存原始 payload、真实 `server_revision`、`render_version`；每页任务、cursor、renderVersion 同一事务提交。

```text
command_queue(
  owner_key,item_key,intent_generation,intent_kind,intent_json,
  operation_id,request_json NULL,request_sha256 NULL,
  base_server_revision,client_revision,
  state, -- pending|ready|in_flight|unknown|conflict|blocked
  attempt_count,next_attempt_at_utc,last_error_code,
  created_at_utc,updated_at_utc,
  PRIMARY KEY(owner_key,item_key))
```

同任务只保留**一条未确认意图**，`intent_generation` 本机严格递增：

1. 点击时先读最新任务和队列，再在一个事务中更新展示意图与队列。
2. 无 `ready/in_flight/unknown` 请求时，新的 `complete/archive` 合并同一**尚未发送**意图，保留该未发送命令的 operationId 占位并更新 intentGeneration；若请求已物化但尚未发送，必须重新物化请求和摘要，保留 operationId 只表示同一次尚未发出的操作。重复相同目标为 no-op，不新增请求。
3. 已有 `in_flight/unknown` 时，旧请求的 `operation_id/request_json` **永不修改**；新点击只更新 `intent_json/intent_generation`，旧请求保持唯一 in-flight。
4. 旧请求 confirmed 后，在同事务落权威项并比较展示意图：若最新意图已满足则清空队列，否则以刚确认的 `server_revision` 重新物化一条新请求、生成新 operationId，再发送。
5. `complete → archive` 的 archive 在已展示完成的基础上保留 `isCompleted/completedAtUtc`；`archive → complete` 只修改完成字段，不擅自取消归档。需要“恢复未归档”是另一个显式操作，不由 complete 隐式实现。
6. 旧请求 conflict 时，队列保留最新意图为 `conflict`，展示服务端项与本地意图，不自动循环覆盖。用户选择“保留我的操作”后，针对最新权威 payload 重新计算请求并使用新 operationId；原 conflict 留审计。
7. 删除 tombstone 到达时停止未发送旧意图；若该操作已 Unknown，则仍须先对账。只有确认删除后，才可把旧意图标为 `blocked=task_deleted` 并提示，禁止复活。
8. 本地展示由持久意图与权威 payload 合成，`render_version` 随每次提交递增。迟到响应仅当其 `serverRevision` 大于该项已知版本且不属于已被新意图替代的展示结果时更新权威基线；不能清除新意图。

## 3. `/v1` wire 契约（syncProtocol=2）

### 3.1 通用约束

- 路径仍为 `/v1`；JSON 字段 camelCase；新客户端必须发送并理解 `protocol=2`。未知响应字段必须忽略，未知请求字段在新写入端点拒绝。
- Guid 使用小写 `D` 格式（key）或小写 `N` 格式（随机 operationId/snapshotId）；`clientOperationId` 是客户端生成的随机 128-bit 小写 hex，不允许计数器、时间戳或任务 ID 代替。
- `cursor` 是十进制字符串；`epoch` 是服务端快照返回的随机标识。客户端只在同 epoch 内增量拉取，epoch 不同必须重建快照，outbox 不丢。
- `serverRevision/clientRevision` 是 JSON 非负整数且 ≤ `2^53-1`；任务 wire 所有 UTC 时间统一 `yyyy-MM-dd'T'HH:mm:ss'Z'`，禁止依赖本机时区。
- 认证仍由 Bearer session 推导账户；请求不得通过 userId/ownerKey 越权。

### 3.2 任务与附件 payload

`task` 的 payload 为完整任务快照，而不是 JSON Merge Patch；手机修改时保留未知字段。冻结通用字段：

```json
{
  "id": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "title": "任务标题",
  "notes": "备注",
  "isCompleted": false,
  "createdAtUtc": "2026-01-01T00:00:00Z",
  "updatedAtUtc": "2026-01-01T00:00:00Z",
  "revision": 1,
  "completedAtUtc": null,
  "archivedAtUtc": null,
  "restoredAtUtc": null,
  "attachmentCount": 1,
  "attachments": [{
    "id": "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    "taskId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
    "fileName": "a.txt",
    "sizeBytes": 4,
    "sha256": "64 位小写 hex",
    "addedAtUtc": "2026-01-01T00:00:00Z"
  }]
}
```

- 必须字段：`id,title,notes,isCompleted,createdAtUtc,updatedAtUtc,revision,attachments`；可空时间字段必须存在或为 null。未知扩展字段保留，但服务端不把 `attachmentCount/hasAttachments` 当权威。
- 通用上限：title ≤200、notes ≤20,000 个 Unicode scalar；revision 为正整数；附件每任务 ≤10，文件名 ≤260，sizeBytes ≥0，sha256 为小写 hex。桌面可配置更严格限制，仍由桌面自己执行，服务端不复制这些配置。
- `key` 必须与 `payload.id` 完全一致；`taskId` 必须与所属任务一致；附件 ID 在该任务内唯一。`isCompleted=false ⇒ completedAtUtc=null`；`isCompleted=true ⇒ completedAtUtc` 必填。`archivedAtUtc` 为空表示当前未归档，`restoredAtUtc` 可以记录上次恢复时间。
- 手机完成：设 `isCompleted=true,completedAtUtc=now,updatedAtUtc=now,revision=old+1`，保留归档及其他字段；手机归档：设 `archivedAtUtc=now,updatedAtUtc=now,revision=old+1`，不改变完成字段。**两种操作都完整预读该任务的 payload 及 attachments 元数据，原样回传完整保留清单**；顶层 `attachments=[]` 只表示无元数据变更，不表示删除附件。
- 手机 bootstrap/pull 必须同时持久化每个引用附件的 `{id,taskId,fileName,sizeBytes,sha256,addedAtUtc,serverRevision}`。若任务有 `attachmentCount>0` 而本地元数据不完整，禁止生成完成/归档命令，状态为 `blocked=attachment_metadata_required`；先按任务查询完整 v2 项，不能上传空附件清单。
- 服务端以任务 base 读取该版本对应的完整附件集合，并与 payload 清单逐项比对。显式删除的附件只需在删除前的活跃集合中，提交后的清单已不含它；任务清单只与未删除附件比对，整任务 tombstone 不要求清单。任何未被引用的活跃附件、删除非本任务活跃附件或错误 taskId 都返回 `409 sync.attachment_conflict`，禁止用服务端当前清单静默补全客户端未读内容。
- `setting` 保持 `{value:<json 标量>}`，键仍使用既有 14 项白名单；手机忽略设置。setting 删除用 tombstone，恢复默认值的语义由桌面定义，不能用缺行推断。
- 二进制仍不进任务 payload 或快照 body；`attachments` 是完整元数据集合。没有附件时为 `[]`。v2 必须携带该集合，避免元数据与任务状态分叉。

### 3.3 能力协商

`GET /v1/sync/capabilities`：

```json
{
  "protocol": 2,
  "minClientProtocol": 2,
  "epoch": "0123456789abcdef0123456789abcdef",
  "migrationState": "ready",
  "features": ["commands","reconcile","materializedSnapshots","attachmentVersions","legacyRead"],
  "legacyWritesAccepted": false,
  "serverVersion": "[SERVER_VERSION]"
}
```

- 新客户端开始同步前获取能力；`migrationState!=ready` 时只读迁移冲突/等待，不上传整库。
- `404`、`405` 或响应缺少 `protocol=2` ⇒ `capability_unsupported`，队列保持 pending/Unknown，不发送 v1 写请求、不把路由 404 当操作失败。
- 服务端升级后 legacy `PUT /v1/backups` **只允许隔离归档，绝不允许修改 `sync_items/sync_changes/sync_counters`**。服务端将原始 body、来源 deviceId、contentSha256 和接收时间写入 `legacy_backup_archives`，返回 `409 backup.legacy_write_unsupported`，details 为 `{requiresProtocol:2,archiveId,archived:true,migrationRequired:true}`。相同 deviceId+contentSha256 重复上传只复用 archiveId，不重复归档。归档成功不等于接受任务状态；归档失败返回 5xx，不得伪装已保存。禁止再调用旧 `SaveItemsAsync` 写入可恢复备份链。
- 受控迁移通过 `POST /v1/sync/migrations/legacy-backups/{archiveId}/import` 发起，body 为 `{mode:"review"|"adopt",clientOperationId,idempotencyKey,decisions?:[{conflictId,choice,expectedServerRevision,payload?}]}`。`review` 只生成冲突/预览；`adopt` 只接受已经 review 且有显式 decisions 的项，每一项仍经过 v2 schema、来源基准、CAS 和回执事务，禁止整包 replace。用户“采用旧备份”的选择只决定冲突处理方向，不是跳过版本校验的授权；一旦权威版本变化，继续返回冲突。归档文件永不进入 `/v1/backups/latest` 的可恢复候选。
- **legacy 读取与 v2 读取完全分离**：`GET /v1/backups/latest`、`GET /v1/backups/{id}` 永久只返回升级前已经写入的 legacy `backups`，`hasSnapshot` 的语义不变。新服务端不再向该表写可恢复快照，隔离归档和 v2 快照都不进入 latest；老客户端因此只能看到旧静态内容，可能陈旧但不会误读 v2 tombstone。旧手机继续从该入口 bootstrap 时必须视为只读/不兼容，收到 v1 写的 `sync.protocol_required` 后停止 Worker，不能用本地空清单覆盖服务端。每次 legacy 读取都必须按 `backups.content_sha256` 的算法重算 `backup_items` 的规范内容摘要；`legacy_backup_archives` 读取也必须重算并比对 `content_sha256`。任一不一致返回 `409 backup.corrupt`（受控错误、不得 500、不得返回可疑内容），restore/import 不得继续。
- v2 快照的读取入口固定为 `GET /v1/sync/snapshots/{snapshotId}`；客户端读取传输不得再使用 legacy `/v1/backups/{id}`。
- 新客户端只使用 `POST /v1/sync/snapshots`、`GET /v1/sync/snapshots/latest`、`GET /v1/sync/snapshots/{snapshotId}`。这些响应含 `protocol=2,format,epoch,floor,cursor,items`；只有它们可以含 tombstone。老客户端若直接请求新入口得到 404/405/机器错误，不能当空快照。
- `GET /v1/sync/changes` 保留原查询/响应字段，新增 `epoch,protocol`；v2 客户端必须校验 epoch。`POST /v1/sync/changes` 接受 v2 单命令；`protocol=2` 时执行本契约，否则在 ready 服务端返回 `409 sync.protocol_required`，不走旧的无摘要写入。即使旧手机继续以 v1 格式 POST，服务端也一律拒绝，不能为了保持兼容而开放无摘要旧写。

### 3.4 命令请求、响应与查询

`POST /v1/sync/changes` 的请求：

```json
{
  "protocol": 2,
  "deviceId": "desktop-a",
  "baseProof": {"snapshotId":"32 位小写 hex","itemServerRevision":11},
  "kind": "task",
  "key": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "payload": {"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"},
  "deleted": false,
  "baseServerRevision": 11,
  "clientRevision": 2,
  "clientOperationId": "00112233445566778899aabbccddeeff",
  "idempotencyKey": "00112233445566778899aabbccddeeff",
  "attachments": [
    {
      "id":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
      "baseServerRevision":1,
      "deleted":false,
      "payload":{
        "taskId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
        "fileName":"a.txt","sizeBytes":4,
        "sha256":"64 位小写 hex","addedAtUtc":"2026-01-01T00:00:00Z"
      }
    }
  ]
}
```

顶层 `attachments` 是附件**变更集**，空数组表示无附件变更；任务 payload 内的 `attachments` 是变更后的完整保留引用清单，二者用途不同。变更集每项必须含 `{id,baseServerRevision,payload,deleted}`；同一命令不得重复 id。新增附件 base=0，保留但未变更的附件不出现在变更集，删除附件 payload=null。任务删除时必须把所有当前引用附件放入删除变更集。服务端先校验全部附件 base，再分配同一原子修订，并确保任务清单与未删除元数据一致。`baseServerRevision=0` 只允许当前项不存在；若当前为 tombstone，必须提供其真实版本。

成功 `200`（首次 applied 或 replay 都 200）：

```json
{
  "protocol": 2,
  "outcome": "applied",
  "replayed": false,
  "receipt": {
    "operationId": "00112233445566778899aabbccddeeff",
    "requestSha256": "64 位小写 hex",
    "outcome": "applied",
    "serverRevision": 12,
    "cursor": "14",
    "ackCursor": "14",
    "change": {}
  },
  "cursor": "14",
  "ackCursor": "14",
  "changes": [],
  "change": {}
}
```

`change` 保持现有 `{cursor,serverRevision,kind,key,deleted,payload,deviceId,createdAt}` 并新增 `originOperationId`；`receipt.change` 与顶层 `change` 相同，代表该 aggregate 的任务主变更。成功响应另有 `changes:[task及附件全部变更]`，客户端必须在本地同一事务应用并推进到最后一条 cursor。附件增量项同样含真实 serverRevision。旧客户端只读 `change,replayed` 也能解析，不再增加第二个语义不同的 replay 字段。

**回执游标与防倒退规则**：

- `ackCursor` 是该 aggregate 已完整提交的**最后一条 change.cursor**，不是全局最新日志位置。`receipt.cursor/ackCursor` 与顶层相同；`change.cursor` 是主变更自己的 cursor，可能小于 ackCursor。成功 replay 必须返回同一份原始完整回执，包括全部 `changes` 和原始 `ackCursor`，不能只返回当前任务摘要。
- 首次成功和 replay 在回执持久化后，只能以 `ackCursor` 作为已确认命令游标；完整回执 `changes` 已按连续 cursor 覆盖该 aggregate，客户端以本地事务应用它们并前进到 ackCursor，不能先跳过中间其他命令。若本地此前游标为 `before < ackCursor`，客户端仍从 before 正常拉取；ackCursor 是该操作已确认的证据而不是跳过未读区间的许可。客户端不得使用其他设备当前的最大 seq 越过未读取增量。
- 本地 `projection_meta.cursor` 只允许按同 epoch 的**已完整接收日志区间**前进。若 cursor 是连续整数则数值取 max；一旦实现改变 cursor 形态，必须使用服务端返回的 opaque successor，而不是自行加一。回执/页面若 `cursor < localCursor` 或 item 版本较旧，确认该请求本身但不回写旧内容、不回退 cursor。
- 手机每次成功写响应必须携带 `epoch,ackCursor,changes`；缺少任一字段即协议错误，转 Unknown 并对账。`PushResponse.Apply` 与 `PullPage.Apply` 都进入同一 `Projection.ApplyAuthoritativeAsync`，用逐项 serverRevision 与单调 cursor 防旧响应覆盖。每个回执的 `changes` 是服务端已提交的原始 aggregate 列表，不是重放时重新查询的当前状态；服务端必须保存完整回执 JSON，不能以单项当前行伪造 replay。
- 裁剪 floor 已超过回执 ackCursor 时，回执仍能确认命令，但客户端若尚未覆盖该区间，必须走一致 v2 快照；不得把回执仍有效误解为增量仍可逐条读取。

`409 sync.conflict`：

```json
{
  "code":"sync.conflict", "message":"同步冲突。", "traceId":"...",
  "details": {
    "protocol":2,
    "operationId":"00112233445566778899aabbccddeeff",
    "requestSha256":"64 位小写 hex",
    "baseServerRevision":11,
    "current": {
      "kind":"task","key":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
      "serverRevision":12,"deleted":false,"payload":{},"attachments":[]
    }
  }
}
```

- 已有项目的 `baseServerRevision` 与服务端当前版本不符时返回 `409 sync.conflict` 和**当前权威项**。重试仍会比较当时的权威版本。拒绝的写入不会生成成功回执。
- 同一认证账号下，已有项目的基准版本匹配即可提交。`baseProof` 可以省略。服务端保留命令格式、幂等键和附件版本校验。
- `409 sync.idempotency_mismatch` details：`{operationId,storedRequestSha256,receivedRequestSha256}`，不返回成功 change。
- `400 sync.invalid` details：`{itemKey,field,reason}`；坏项只拒绝当前命令，其他 outbox 项可以继续。
- `410 sync.cursor_invalid` details：`{requiresSnapshot:true,epoch,floor}`；不得把它当作命令未提交。
- 查询命令：`GET /v1/sync/commands/{operationId}` → `{found:true,receipt}`；没有记录 `404 {code:"sync.command_not_found"}`。与反向代理/旧路由的裸 404 区分。
- 查询当前项：`GET /v1/sync/items/{kind}/{key}` → `{item,epoch}`；当前**从未存在**才 `404 sync.item_not_found`，tombstone 返回 200。
- 对账顺序：命令查询 → 有回执按回执处理；无回执再查当前项。若当前项 `originOperationId` 相同且 payload 摘要匹配，可补建“已观察”本地确认，但不得修改服务端原回执；否则保持 Unknown。禁止仅凭“当前内容看起来一样”推断本操作成功。
- 对账顺序：命令查询 → 有回执按回执处理；无回执再查当前项。若当前项 `originOperationId` 相同且 payload 摘要匹配，可补建“已观察”本地确认，但不得修改服务端原回执；否则保持 Unknown。只有本地发送日志明确证明请求从未离开设备时，404 才允许重新发送原键原摘要；已经发送或发送结果不可知的 404 只允许继续原键查询/人工核对，不能直接重新 POST，因为可能存在回执写入失败但业务已提交的旧故障。禁止仅凭“当前内容看起来一样”推断本操作成功。

**任务版本存档（N14 起停用，既有历史行保留可读）**：

- 根因位置：`server/src/Mosaic.Server/Sync/V2CommandExecutor.cs:82`（旧 `taskVersion = (current?.TaskVersion ?? 0) + 1` 每次写入递增版本号）、`server/src/Mosaic.Server/Sync/V2CommandExecutor.cs:105` 与 `server/src/Mosaic.Server/Sync/SyncService.cs:383`（旧 `TaskVersionHistory.RecordAsync` 每次写入插入并裁剪 `sync_task_versions`）。WebSocket 实时同步（N5）落地后没有客户端再消费版本历史，这组写入只带来写放大与存储占用；`server/src/Mosaic.Server/Sync/SyncEndpoints.cs:22` 同时宣告了 `taskVersions` 能力。
- 改动位置：`server/src/Mosaic.Server/Sync/V2CommandExecutor.cs`（`ExecuteAsync` 的 taskVersion 计算改为沿用既有值，删除 `RecordAsync` 调用）、`server/src/Mosaic.Server/Sync/SyncService.cs`（`MigrateItemAsync` 删除 `RecordAsync` 调用）、`server/src/Mosaic.Server/Sync/TaskVersionHistory.cs`（删除写入侧 `RecordAsync` 与 `Retention`，保留 `FindAsync`/`HasSameContent`）、`server/src/Mosaic.Server/Sync/SyncEndpoints.cs`（`features` 去掉 `taskVersions`）。
- 行为：能力协商的 `features` 不再含 `taskVersions`。成功回执、增量项与快照项的 `taskVersion` 字段保留但不递增：既有任务沿用停用时的版本号，新任务为 `null`；客户端按缺失/`null` 兼容为无版本，不伪造版本。服务端不再插入、不再裁剪 `sync_task_versions`，表结构与既有行不删除。
- `GET /v1/sync/items/task/{key}?version=N` 保留原语义：N14 之前存档的历史行仍可读，`item.taskVersion=N`；对停用后不再记录的新版本返回 `404 sync.task_version_not_found`。旧 Retention=4 裁剪也停止，因此 N14 前仍在表中的历史行不会再被新写入清掉。
- `version` 必须为正整数：`?version=abc`、空值、`0`、负数及对非 `task` kind 使用该参数返回 `400 sync.invalid_task_version`。不带 `version` 的当前项查询保持原语义：从未存在返回 `404 sync.item_not_found`，tombstone 返回 200。
- 客户端不改：桌面端 `taskVersion` 已是可空解析，缺能力时不再有版本历史入口；旧 Android 只做可选字段解析，忽略未知 `taskVersion`。v2 协议字段与错误码不变。
- 回滚方式：本节点不删除表、不删除既有行，回滚只需用 `git revert <N14 提交>` 恢复 `V2CommandExecutor` 的 `+1` 与 `RecordAsync` 调用、`SyncService` 的迁移存档调用、`TaskVersionHistory.RecordAsync`/`Retention` 以及 capabilities 的 `taskVersions`。回滚后新写入会从当前 `task_version`（既有项为停用时的值，新任务为 `null`→下一次写出 `1`）继续递增并重新插入历史；旧行仍在原表中，无需数据迁移。停用期间产生的 `task_version=null` 项在回滚后被当作无版本，首次新写入即补上版本号。

**任务版本相关代码移除（N21，2026-12-06）**：

- 根因位置：N14 只停用了写入侧，读取端点与客户端入口仍在——`server/src/Mosaic.Server/Sync/SyncEndpoints.cs` 的 `?version=N` 分支与 `sync.invalid_task_version`/`sync.task_version_not_found` 错误码、`server/src/Mosaic.Server/Sync/TaskVersionHistory.cs` 的 `FindAsync`、`src/Mosaic.Desktop/TaskVersionBridge.cs` 的 `ITaskVersionApi` 桥接、`src/Modules/Tasks/Mosaic.Tasks.Wpf/Internal/TasksViewModel.cs` 的编辑前版本核对（`SelectAsync`）与历史面板（`ReadHistoryAsync`/`HasVersionService`），以及 `TaskService.CheckLatestAsync` 的写前版本核对。WebSocket 实时同步落地后这些入口已无消费方，反而保留了一个会误以为仍可查询历史的协议。
- 改动位置：删除 `server/src/Mosaic.Server/Sync/TaskVersionHistory.cs`；`SyncEndpoints.cs` 移除 `?version=N` 分支（任何 `version` 查询统一 `404 sync.item_not_found`）并从回执/增量输出去掉 `taskVersion`；`V2Contracts.cs`/`V2State.cs`/`V2SnapshotService.cs`/`SyncService.cs`/`V2CommandExecutor.cs` 删除 `TaskVersion` 字段、查询与写入（`HasSameContent` 判等逻辑移入 `V2CommandExecutor`）；桌面删除 `ITaskVersionApi`、`TaskVersionBridge.cs`、`SyncModule.TaskVersions`、`GuardedSyncApi` 的两个版本方法、`TasksUiModule.Versions`、`TaskViewFactory` 传参、`TasksViewModel` 的历史命令/状态与版本核对刷新（编辑前改为既有普通同步拉取：`TasksUiDependencies.RefreshBeforeEdit`/`CanRefreshBeforeEdit` 由 `BuiltInModuleCatalog` 注入 `ISyncApi.SynchronizeAsync` 与登录态判断，`SelectAsync` 打开前执行，最多等待 2 秒）、`TaskEditorViewModel.Metadata` 的「版本 N」、`TaskEditorView.xaml` 的历史面板；`TaskService` 去掉 `Versions` 依赖与 `CheckLatestAsync`；`ILocalSyncStore.MarkPushedAsync` 去掉 `taskVersion` 参数，`SyncService`/`SyncAuthoritative`/`TaskSyncRecord` 不再携带 `taskVersion`；`SqliteTaskSyncRepository` 不再读写 `task_sync_state.task_version`（列保留）。
- 兼容与迁移：`sync_task_versions`、`sync_items.task_version`、`task_sync_state.task_version` 表/列及既有数据保留只读，不做破坏性迁移；旧客户端收到的回执、增量、快照不再含 `taskVersion`，按缺失兼容；旧客户端请求 `?version=N` 得到 404，需视为历史已不可用。编辑前不再做同步版本核对，改为在存在活动登录会话且在线时先执行一次普通同步拉取（`ISyncApi.SynchronizeAsync`，最多等待 2 秒）后读取本地副本；离线、超时或拉取失败时直接打开本地副本且不报错，冲突仍由既有 v2 拉取/实时通知流程在处理中暴露。
- 回滚方式：`git revert <N21 提交>` 恢复上述文件；表与列从未删除，历史行仍在，恢复代码后即可重新读取既有版本，无需数据迁移。回滚后新写入的 `task_version` 从既有值继续，`null` 行按无版本处理。

### 3.5 请求摘要与 canonical JSON

`requestSha256 = lowercaseHex(SHA256(UTF8(CanonicalCommandV2(request))))`。参与摘要的对象严格为（`baseProof` 与其值都参与摘要；任一来源证明变化就是不同请求）：

```json
{
  "protocol":2,
  "deviceId":"desktop-a",
  "kind":"task",
  "key":"...",
  "deleted":false,
  "baseServerRevision":11,
  "baseProof":{"snapshotId":"32 位小写 hex","itemServerRevision":11},
  "clientRevision":2,
  "payload":{},
  "attachments":[]
}
```

摘要排除 accessToken、URL、createdAt、operationId 自身、重试次数与 `replayed`。服务端从解析后的字段构造上述对象，客户端持久化同一对象和摘要。`baseProof` 为可选兼容字段，非空时仍须符合 `{snapshotId,itemServerRevision}` 或 `{sourceOperation}` 的格式，并参与原请求的摘要。已有客户端可继续发送原字段和原摘要。客户端通过增量日志或快照取得权威版本后，可按该版本生成新意图并提交。附件继续使用各自的 `baseAttachmentRevision`。

`baseServerRevision=0` 用于新键。为保留导入前已排队的修改，旧备份上传设备可对仍处于原导入版本且内容与对应归档匹配的项目提交无 `baseProof` 的 `baseServerRevision=0` 命令。这项兼容也适用于没有写入设备读记录的早期迁移账户。

Canonical JSON v2 同时用于请求摘要、快照内容、回执和 golden：

1. UTF-8、无 BOM、无 insignificant whitespace；object 成员按 UTF-16 code unit ordinal 排序（.NET `StringComparer.Ordinal`）；数组保序。
2. string 使用 JSON 标准 escaping，不 escape 非 ASCII；`/` 不转义；控制字符使用最短标准小写 `\u00xx`；字符串按 Unicode 原值比较，不做 NFC/NFD 或大小写归一。
3. number 使用 `System.Text.Json` 原始合法 JSON number token 写入；本协议业务数值只使用安全整数，客户端不得发送 `NaN/Infinity` 或自定义浮点格式。未来的浮点扩展必须先扩展 golden，不能依赖不同运行时的 shortest-roundtrip 猜测。
4. 同一 object 重复字段、缺必填字段、错类型、key/id 不一致均拒绝；未知 payload 扩展字段参与摘要且保留。

### 3.6 快照、分页与确认保留

`POST /v1/sync/snapshots` 请求 `{deviceId,baseSnapshotId?}`，不需要上传 items；服务端按当前权威状态生成 v2 快照。`GET /v1/sync/snapshots/latest` 返回最大 sequence 的 v2 manifest，`GET /v1/sync/snapshots/{snapshotId}` 返回同一 manifest 和 body。响应形状：

```json
{
  "protocol":2,
  "format":"mosaic-sync-snapshot-v2",
  "snapshotId":"32 位小写 hex",
  "sequence":42,
  "epoch":"32 位小写 hex",
  "floor":"0",
  "cursor":"12",
  "startCursor":"12",
  "selfContained":true,
  "createdAt":"2026-01-01T00:00:00Z",
  "contentSha256":"64 位小写 hex",
  "items":[{
    "kind":"task","key":"...","serverRevision":12,"revision":12,
    "deleted":false,"payload":{},"attachments":[]
  }],
  "pendingConflictCount":0
}
```

- `sequence` 服务端全局单调分配，不能用 createdAt 选 latest。`revision` 是为旧 DTO 保留的别名，必须等于该项 `serverRevision`，不是客户端本地 Revision。
- **快照是自包含状态，不是增量差异**：cursor 只需落在 `[floor,生成时最大seq]`，且快照完整包含该一致性视图的所有当前项/tombstone。客户端忽略本地旧 cursor，以该快照重建整个 owner 投影后设置 `cursor=startCursor=cursor`，下一次 `GET /v1/sync/changes?after=cursor` 只需快照之后的日志；**绝不要求客户端从 0 拉取到 snapshot.cursor**。若 floor>0，快照之前的日志永久不需要。
- 快照校验要求 `0<=floor<=cursor<=head`、`startCursor==cursor`、`selfContained=true`、epoch 匹配。若恢复后 after=cursor 因并发裁剪而落后新 floor，返回 410 并重新取 latest v2 快照，不得从 0 补洞。legacy cursor 不具备上述语义，不能传入此入口。
- 快照包含全部当前项，包括 tombstone；`deleted=true ⇒ payload=null,attachments=[]`。hash 输入为 `{"format":"mosaic-sync-snapshot-v2","epoch":...,"cursor":...,"items":[...]}`，item 按 kind/key ordinal 排序，**不包含 snapshotId/createdAt/sequence**。去重键必须包含完整 hash 输入（尤其 `epoch+cursor`），不能只比较 items：即使 items 字节完全相同，只要 cursor 或 epoch 不同就必须生成新 snapshotId/sequence 并返回新 cursor，禁止返回旧快照的旧 cursor。每行包含 kind,key,serverRevision,revision,deleted,payload,attachments。
- v1 旧快照 `revision` 的含义保持不变，不能改写历史文件。v2 客户端只有 `format` 正确、hash 正确、每项版本 >0、cursor/epoch 匹配时才可作为增量基线。
- 拉取页 `{protocol,epoch,changes,nextCursor,hasMore}` 内每项含真实版本；一页和 cursor 在客户端一个事务提交。重复/迟到项只有 `serverRevision` 大于该项已知值才可改权威基线；等于则幂等跳过，小于则忽略并保留墓碑。
- 客户端完成一页后才持久化 cursor。服务端 `sync_cursors` 的 MAX 只用于诊断，不代表内容已被客户端安全恢复。
- **裁剪只能删除 floor 之前的 change，不能删除或改写 `sync_commands`**。清理事务只检查日志 floor，不检查回执日期。回执存在时永远返回原始完整回执（含原 `ackCursor` 和完整 `changes`），不依赖日志补数据。客户端若发现本地 cursor 落后 floor，则忽略回执中无法连续应用的旧日志、以自包含 v2 快照恢复；回执查询本身仍可附 `receiptStatus:"confirmed_history_pruned"` 和 `requiresSnapshot:true`，但 HTTP 结果仍为 200 applied/replayed，绝不能重新提交新 operationId。回执物理不存在只表示从未接受该 operationId，不能证明已发送请求未提交；按 Unknown 规则处理。

**保留配置（实现必须显式配置并暴露下限）**：

- `MOSAIC_SYNC_HISTORY_DAYS=90`：日志保留目标，可再受每账户条数/字节上限约束；裁剪推进 floor，不删除当前项或 tombstone。
- **回执物理保留=账户生命周期**：`sync_commands` 不按日期/条数清理，没有 `expires_at` 或 `receipt_expired` 状态。`MOSAIC_SYNC_RECEIPT_MAX_PER_USER=100000` 是存储预算告警/新写入限流阈值；达到阈值可暂停新命令并显示容量错误，但绝不能删除旧回执、修改原回执或让原 operationId 重新执行。
- `MOSAIC_SYNC_TOMBSTONE_DAYS=365`：tombstone 最低在线保留期；到期只有在生成新一致快照并推进 epoch 后才可物理清理。旧 epoch 客户端必须全量重建，Unknown 回执仍永久可查。
- 裁剪后可确定存在两种响应：有原始完整回执 ⇒ 200 applied/replayed；确实从未有 operationId ⇒ 404 `sync.command_not_found`。后者只允许重试**原键原摘要**，不自动生成新键；若无法证明请求未发送则只查询、不主动 POST，保持 Unknown 供用户核对。
- 服务端超限先拒绝新非关键快照/新账户写入并报警，不得悄悄删命令回执、当前项、冲突或唯一墓碑。所有清理保留审计计数。

## 4. 状态机与冲突恢复

### 4.1 通用命令状态机

```text
LocalEdit
  └─本地事务提交任务/tombstone + outbox──────────────> Queued
Queued ─发送前无网络/无会话/无 v2 能力───────────────> Queued（待同步）
Queued ─写 request+摘要并标记发送────────────────────> InFlight
InFlight ─2xx applied/replayed + 摘要匹配─────────────> Confirmed
InFlight ─超时/断连/进程死亡/5xx/无法解析的 2xx────────> Unknown
Unknown ─原 operationId 重试/查询得到 applied─────────> Confirmed
Unknown ─404 sync.command_not_found──────────────────> Queued（原键原摘要）
Unknown ─对账无回执且已确认原请求未发送─────────────> Queued（原键原摘要）
Unknown ─对账无回执但请求可能已发送─────────────────> Unknown（持续原键查询/人工核对）
InFlight/Unknown ─409 conflict───────────────────────> Conflict（保留本地意图）
InFlight/Unknown ─409 idempotency_mismatch───────────> Blocked（本地 bug，禁止重试）
InFlight/Unknown ─400 invalid/413 quota──────────────> Rejected（可解释，不自动重写）
Confirmed ─展示仍满足最新意图─────────────────────────> Done
Confirmed ─有更新本地意图────────────────────────────> Queued（新键，新基准）
```

- 用户主动取消只停止本次等待，不把已发送请求变成“未提交”，状态转 Unknown。
- `429`、可识别 5xx 使用有界指数退避（建议 base=2s、上限=5min、±20% jitter，尊重 Retry-After），无限期持久重试但每个 Worker 运行有界；不是丢弃队列。
- 本地 DB busy/IO/schema/owner mismatch 不属于网络重试：暂停调度、保留库、显示错误；不得无限 quarantine 或重置任务。

### 4.2 冲突恢复接口语义

所有端共用 `SyncConflict`：

```text
SyncConflict {
  conflictId,kind,key,baseServerRevision,
  authoritative: SyncItem|null,      // null 只表示从未存在，tombstone 用 deleted=true
  localIntent: {payload,deleted,clientRevision,operationId?}|null,
  reason: concurrent_edit|edit_delete|legacy_ambiguous|attachment|unknown_expired,
  source, createdAtUtc
}
Resolve(conflictId, choice, expectedConflictVersion):
  KeepServer       -> 放弃本地意图，保留审计；用户明确确认才可执行
  KeepLocal        -> 基于刚读的 current.serverRevision 重新物化命令，生成新 operationId
  CopyLocal        -> 桌面生成新 taskId，作为 base=0 的新命令；原冲突保留审计
  KeepDeleted      -> 仅当用户选择删除且 current 已确认；写新 tombstone，绝不以 base=0 复活
```

- `KeepLocal` 不是强制 PUT：写前再次读取 current；若已变化再次冲突。手机只可对 complete/archive 意图重放到最新权威 payload，不能覆盖标题/备注。
- `edit_delete` 默认显示“任务已在其他设备删除”，本地内容可导出/复制；不能自动 KeepLocal。
- 相同操作已在服务端体现且有同 operationId 回执才 `already_applied`；仅字段相等不算回执。
- 迁移冲突通过 `GET /v1/sync/migrations/conflicts?status=pending` 和 `POST /v1/sync/migrations/conflicts/{id}/resolve` 处理；body 为 `{choice,expectedServerRevision,clientOperationId,idempotencyKey,payload?}`，同样受请求摘要和 CAS 保护。KeepLocal 等需要生成新变更的选择应在服务端同一个事务中完成条件更新、回执写入和冲突状态更新，不能“先把冲突标已解决，再另行上传”。

## 5. 附件版本与恢复边界

### 5.1 附件元数据与字节提交

附件不再用“本地列表以外全 DELETE”的镜像协议。每个附件是 `kind=attachment` 的同步项，key=attachmentId；metadata payload `{taskId,fileName,sizeBytes,sha256,addedAtUtc}`，有自己的 `serverRevision/deleted`。任务 payload 的附件集合是同版本引用清单。

**任务与引用附件是一个原子 aggregate 命令**：`POST /v1/sync/changes` 的 `attachments` 数组每项为 `{id,baseServerRevision,payload,deleted}`，顶层 `baseServerRevision` 只属于任务；服务端先逐项比较真实 base，再一次分配新的服务端事务修订。此次涉及的 task/attachment 当前行都得到该 serverRevision，并分别写 change 行和 cursor，任一项冲突则全部不变。任务 payload 的附件集合必须与未删除 attachment 元数据完全一致，不能删元数据却保留引用。

客户端 outbox 的一个 operationId 对应这个 aggregate，而不是分别发送可能半成功的任务/附件请求。服务端可为一个操作持久化多行内部审计，但对外只有一个命令回执、一个 operationId 和同一原子修订。桌面/手机读取本任务时保存每个附件的真实版本；首次从 v1 迁移的附件版本由服务端接管时分配。

**空变更集的确定语义**：`payload.attachments` 始终是任务在 base 上完整预读并保留的引用清单；顶层 `attachments` 只列新增/删除元数据变更，`[]` 表示保留所有原引用。服务端在同一事务读取 base 对应的附件集合：无变更时逐一核对客户端完整清单后保留，不向附件行分配新版本；有变更时要求清单等于“base 集合 + 新增 − 删除”，仅对变更附件和任务分配新原子修订。手机 complete/archive 因无附件变更而 attachments=[] 时仍必须回传完整 payload 清单，不会删除附件。若客户端不想预读附件，服务端不提供 Merge Patch 捷径，必须返回 `sync.attachment_metadata_required`，不得代替客户端猜测合并。

上传顺序：

1. 本地在任务事务中固定附件元数据、`attachment outbox` 和任务 dirty 状态。
2. `PUT /v1/attachments/{id}` 只上传字节并携带 `X-Mosaic-Sha256`，此操作**不能独立使远端任务引用生效**。相同 ID/内容重放安全；相同 ID 不同 taskId/hash 返回 409，不覆盖。
3. 字节验证成功后发送一个任务 aggregate 命令，其中包含新增/保留/删除附件的各自基准版本；服务端事务核对 hash/size/taskId，再同时提交任务和附件引用。已有引用或 tombstone 的版本必须作为 base，旧设备不能删除新设备文件。
4. 删除附件通过任务 aggregate 中该附件的 `deleted=true` 和任务的新引用集合一次提交；任务 tombstone 也在同一 aggregate 中删除其仍引用的附件。字节垃圾回收延迟于所有保留快照不再引用之后。
5. 服务端把临时文件写同卷、flush、校验实际长度和 SHA-256；DB 元数据与最终文件切换采用可恢复的两阶段记录：临时文件就绪 → 原子替换并保留旧 blob → 提交引用。崩溃恢复先完成或回滚暂存，不能留下“元数据已引用不存在 blob”为正常终态。
6. 任何 blob 下载必须验证实际字节数及 SHA-256；缺文件、hash 错、权限失败、磁盘满均使恢复整体不切换。临时/孤儿文件只能按明确 owning user + staging record 清理，不能用文件名猜测。

**边界**：手机本期不展示/上传附件，但必须保留任务里的附件元数据，完成/归档不能清空。附件元数据一致性是 sync-core，字节暂存/替换/保留清理由 platform-hardening 提供；两者必须共用同一 staging 状态，不得各自定义恢复顺序。

### 5.2 原子恢复

1. 冻结本机新编辑或把恢复期间的编辑放入新的本地意图代次；恢复不是删除 outbox 的捷径。
2. 下载 manifest、完整 v2 快照、冲突清单、附件清单和全部 blob 到独立 staging；校验 schema、cursor/epoch、每行版本、hash/size、key/id、附件归属。
3. 计算预览：将替换/保留/冲突的任务数、设置数、附件数、待同步 outbox 数。默认不覆盖 dirty/conflict 项；用户选择整库恢复时也要列出将保留或放弃的意图。
4. 桌面先复制 SQLite（含 WAL 一致性备份）和附件索引，随后在一个 `IDatabaseSession.TransactionAsync` 中写任务、设置、同步元数据及恢复日志。设置使用同一事务/可重放日志，不能先 Commit 再换任务。
5. 附件先在目标卷 staged 验证，再通过 rename/backup manifest 切换；数据库提交与文件清单切换必须能崩溃恢复。提交前任何失败原库、原文件、原 outbox 不变。
6. 成功后 cursor=快照 cursor、epoch=快照 epoch，逐项 serverRevision 来自快照，不是 0。再拉 cursor 后增量，最后按规则继续 outbox。
7. 旧 legacy 快照只能进入“人工导出/迁移恢复”路径，不具备 v2 cursor 续传资格；没有 v2 快照时先由服务端物化，不把 legacy cursor 当权威。

## 6. 首次升级与迁移确定顺序

### 6.1 发布/升级顺序

```text
0. 冻结旧客户端自动上传；备份服务端 DB、master.key、附件与桌面 SQLite（含 WAL）。
1. 部署能识别 legacy/v2 的新服务端，legacy 写入在入口关闭；追加 schema 迁移。
2. 单账户串行接管 legacy 数据，保存证据和 pending conflict；完成一致性核验。
3. 打开 v2 capabilities、命令、快照；保持 legacy 只读。服务端验收通过后才发布客户端。
4. 桌面先升级：迁移本地任务/未上传编辑 → 拉权威快照 → 逐项登记/冲突 → 推送 outbox。
5. 手机后升级：保留 Keystore/分组/配置 → 建 owner SQLite → 拉权威快照 → 再显示可写任务。
6. 桌面与手机都完成首轮对账后，开启正常自动同步；legacy 写入永不重新打开。
7. 回滚必须成对恢复旧程序和迁移前 DB/附件；不能让旧程序直接读已升级库继续整包写入。
```

**已有安装影响**：旧桌面会在新服务端看到明确“不支持旧版上传”，本地数据保留；旧手机可保留只读缓存，但不能把 404/能力缺失当写入失败或成功。新桌面首轮不上传整库，新手机首轮未验证 owner 前不显示旧 SharedPreferences 快照。无需卸载重装或清除账号配置；手机正式包使用旧正式签名同包名覆盖升级。

### 6.2 服务端 legacy 接管算法

每个账户一个写事务/迁移批次，先保存不可变来源证据：

1. 复制 `sync_items/sync_changes/backups/backup_items/attachments` 到迁移审计表或导出文件；把 `migration_state=legacy`，legacy 写入已切换为隔离归档。所有后续 `PUT /v1/backups` 仅写 `legacy_backup_archives`，绝不写权威当前项。
2. 若已有增量项：保留每一项、版本、origin operationId 和 tombstone，不重置 `sync_counters`，不删增量。以它们为**已接受候选**。
3. 逐 key 比较最新 legacy 快照：
   - 读取前必须按 v1 规范化算法重算备份内容摘要（`backup_items.payload_json` 按 kind/key 序折叠为 `{"items":[...]}` 后 SHA-256），与 `backups.content_sha256` 比对；不一致的备份跳过并记录可诊断日志，不产生任何候选。
   - `payload_json` 为空、不是合法 JSON 或无法参与规范化时，按“摘要不一致”同一路径处理：跳过该备份并记录含备份 ID、条目数与异常类型的 warning，不包含 payload 内容；导入事务继续，不得因此返回 400/500 或让 `import_state` 停留在 pending。
   - 快照有、增量无：生成 pending `legacy_snapshot` 候选；只有用户显式接管或全新账户可导入，不自动视为最新。
   - 快照与增量规范化 payload 相同：合并 provenance，不产生冲突。
   - 快照与增量不同：增量保持权威，快照差异生成 `legacy_ambiguous` pending conflict，绝不以 createdAt/local revision 覆盖。
   - 增量 tombstone：保留 tombstone，快照活体只能进入冲突，禁止复活。
4. 对确实从未有增量且能证明只有单一桌面来源的账户，可由管理员执行显式“采用该快照”迁移：为每项分配新 serverRevision、写当前项+变更+迁移回执；来源不是用户确认时仍进入 pending。
5. 附件 legacy 行补 serverRevision=0、source=legacy，先作为未版本化候选；与任务引用冲突时保留文件并生成冲突，不能删除字节。
   - 旧桌面空上传 `items=[]`：只保存隔离归档和 hash，不生成 adopted 项、不删除任何权威项、不推进版本。
   - 全新空账户且无任何备份/增量：直接建立空权威状态与 `items=[]` 的自包含 v2 快照，snapshotId/epoch 合法，版本不增加。
   - 无备份 sync-only：跳过 legacy 快照比较，保留所有 sync_items/changes 和 tombstone；为已有附件与任务建立真实版本，不制造“无备份=空账户”的清除操作。
6. 检查 `counter >= MAX(serverRevision)`、每个 change 对应当前版本链、cursor 未越过已物化内容、所有 task key/id/附件引用有效。迁移失败回滚该账户批次并保留 legacy 状态。
7. 全部检查完成后置 `migration_state=ready`，生成新 epoch 与第一份 v2 快照；`pendingConflictCount` 可非零，但不能隐藏。pending 项不自动成为权威，客户端必须处理。
8. 迁移回执保存规则、源 snapshotId/hash、增量 cursor、冲突 ID 和时间；重复运行幂等，不重复分配版本。

“可证明先后”只接受服务端已接收的 revision/operation 链或同一可信迁移事务中的来源关系；客户端 `updatedAtUtc`、文件时间、`backup.createdAt` 都不是证明。

### 6.3 旧桌面未上传编辑

1. 升级先复制原 SQLite；新 schema 对每条现有任务建立 localRevision、basePayload、operationId，并标 `legacy_untracked`，不能假设已全部上传。
2. 读 capabilities、该设备旧备份归档和权威快照，建立逐项远端版本；首启协调器必须先完成本地 dirty 与旧备份/增量的协调再开启定时同步。本地没有任何远端版本的条目也不能直接 base=0 整库上传，先比对来源证据。
3. 本地与权威相同：标 clean，保留原任务 ID/localRevision，删除多余 outbox。
4. 本地不同且能证明本地来自该权威版本（保存的 snapshotId/hash/base）：生成逐项 outbox，以真实远端版本 CAS；本地 dirty 不丢。
5. 无法证明、远端 tombstone、远端已包含手机增量：创建 `legacy_desktop` 冲突；保留本地副本与权威项，禁止覆盖。全新服务器且无任何权威项才允许以 base=0 逐项登记。
6. 首轮报告“已一致/待上传/冲突/删除”计数；用户处理完冲突后才允许自动同步无提示运行。
7. 原库迁移失败从新副本重试，原库不删；程序回滚时恢复对应 SQLite，而不是把新库降级给旧程序。
8. 首启不得按 `localRevision` 或 `updatedAtUtc` 猜 LWW：高本地修订/新时间戳都不能自动覆盖权威项。所有“已上传”判定必须有 snapshot/command 回执证据，其余差异一律 pending。

### 6.4 旧手机投影

- 以 Keystore 中会话对应 origin+userId 计算 ownerKey；保留会话、Widget 分组和配置。无已验证 owner 的 SharedPreferences 任务快照只隔离，不展示、不上传。
- 新库先 `migration_state=restoring`，拉 v2 快照、校验每项版本与 hash，再一次性替换投影；成功后启用展示和命令。
- 旧投影只有任务只读缓存，不能迁移为已确认 outbox；升级前没有持久请求体，不能伪造 Unknown 回执。若升级期间有旧版本在途写入，应先停止旧 Worker，再用服务端当前项对账。

## 7. 跨端示例与验收矩阵

### 7.1 同一示例完整闭环

示例 fixture：`docs/fixtures/sync-v2/complete-reconcile-v2.json` 是本文的**派生产物**；本文是唯一 wire 规范，fixture 与本文冲突时本文优先，fixture 必须先修正，任何实现不得按冲突夹具编码。任务 T 初始 title=`原始`，revision=1；设备 A/B 为桌面，M 为手机。

fixture 中 `derived.commands[*].request` 是完整 flat wire body（含 `clientOperationId`、`idempotencyKey`、device-bound `baseProof`、附件变更集和完整 payload.attachments）；`derived.commands[*].canonicalRequest` 才是第 3.5 节摘要输入，二者不能混为同一对象。

**golden 执行顺序与证据链**：先读 `ids/payloads/baseProofEvidence`，按 `commands` 数组顺序展开 `derived.commands[*].request`，重算 `requestSha256`；只有当前命令的 expected 已应用后才能执行下一条。`retryOf` 必须复用被引用命令的原始 request/digest，不产生新变更。每条非空 baseProof 都必须在 `baseProofEvidence` 找到**同 deviceId、同 kind/key、同 itemServerRevision、同基准 payload/deleted** 的已接收快照行，或同 deviceId、同 resultingServerRevision 的原始命令回执。这里比较的是**命令基准**，不是请求结果：例如删除命令的 `deleted=true`，其基准快照行仍应是 `deleted=false` 的 r2/r4 活体。`sourceOperation` 的 operationId 不得由其他 deviceId 产生；仅有摘要相等但证据缺失/跨设备，场景必须判失败。`negativeCases` 在上述主场景后逐项验证，不能改变主场景最终权威状态。

| 步骤 | 操作与版本 | 结果 |
|---|---|---|
| 1 | A 基于 r1 编辑为 `A 编辑`，opA；提交 | 权威 r2=`A 编辑`；A clean。 |
| 2 | M 取得自己的 `r2Snapshot`（T=r2）后完成，opM；提交后**响应丢失** | baseProof 是该设备 r2 快照行，不是 A 的 opA；服务端已 r3 completed，M 持久 opM=Unknown。 |
| 3 | M 离线再点归档 | 同任务最新意图 generation+1；opM 不改键，归档等待 opM 对账。 |
| 4 | B 取得自己的 `r2Snapshot`（T=r2）后编辑为 `B 编辑`，opB；提交 | baseProof 是该设备 r2 快照行，base r2≠当前 r3，409 conflict；B 保留 `B 编辑` 和 r3，不覆盖。 |
| 5 | B 已拉取 r3 但仍选择删除其基于 r2 编辑的本地副本，opD；base 仍为 r2 | 409 conflict，原因为 `concurrent_edit`（若 r3 本身已删除则为 `edit_delete`）；拉取新版本不能改变内容基准，不能以 r2 删除覆盖 r3。 |
| 6 | M 以 opM 原摘要重试 | 返回 r3 applied/replayed；M 确认完成，不清除更新的归档意图。 |
| 7 | M 基于 r3 物化归档 opA2；提交 | 权威 r4：title=`A 编辑`、completed=true、archived=true。 |
| 8 | B 选择复制本地副本 | 新 taskId T-copy、base=0、新 op；T 原任务不被覆盖。 |
| 9 | A 拉取至 cursor=7 后请求并取得含 T=r4 的 `r4Snapshot`，再明确删除 T，base=r4 | baseProof=`{snapshotId:r4Snapshot,itemServerRevision:4}`，服务端直接核对该快照的 r4 行；权威 r6 tombstone（同一 aggregate 同时删除附件），M 停止旧意图。 |
| 10 | 旧桌面整包上传 r2 | 返回 `backup.legacy_write_unsupported` 和隔离 `archiveId`，权威 r6 tombstone 不变；只有受控迁移可读取该归档。 |
| 11 | 重建桌面/手机 | v2 快照含 T r6 tombstone、T-copy r5 和附件 r6 tombstone；cursor=`10`、epoch/hash 一致，迟到 r2/r3/r4 不复活。 |

若第 9 步不发生，最终 T 为 r4 已归档且完成；若发生，最终只有 r6 tombstone 和用户明确创建的 T-copy。任何路径都不允许 `B 编辑` 静默胜出、opM 重复执行、旧备份回滚或删除后复活。

### 7.2 必测矩阵（实现交付最低集合）

| 类别 | 用例 | 必须断言 |
|---|---|---|
| 事实源 | 桌面 CRUD/完成/归档/删除→手机→双桌面重启 | 最终权威及客户端逐项版本一致，无旧任务复活。 |
| 快照 | 并发命令时建快照、同秒、时钟回拨、相同 items 不同 cursor | sequence 单调；内容/cursor/epoch/每项版本/hash 同事务；去重键含 cursor，相同 items 也不得返回旧 cursor。 |
| 幂等 | 同键同请求并发/重放；同键不同 payload/base/device | 前者同一回执且仅一变更；后者 `idempotency_mismatch`，不能 replay 成功。 |
| Unknown | 已提交后丢响应、杀进程、重启、5xx/429/取消 | 原键对账，状态不写成未提交，不重复执行。 |
| 连续意图 | 手机 complete→archive、双击、archive→complete、在途冲突 | 单 in-flight；旧键不变；最终意图明确；冲突不静默覆盖。 |
| 版本 | 重复页、迟到响应、删除后旧写、同 base 双桌面 | 旧版本不倒退/不复活；删除需最新基准；冲突可恢复。 |
| 迁移 | 快照+增量相同/不同、增量 tombstone、旧桌面空上传、全新空账户、无备份 sync-only、旧桌面 dirty | 空上传不改权威；全新账户零项快照合法；sync-only 跳过 legacy 接管保留增量；未知先后为 pending；旧 dirty 不丢。 |
| 游标 | 多页、坏 cursor、floor 过期、快照 cursor>floor、epoch 改变 | 页与 cursor 原子；快照从 startCursor=cursor 续拉，绝不从 0 补裁剪前历史；410 后走 v2 快照，outbox 保留。 |
| 回执 | 日志裁剪、回执保留期内/后查询、重放旧响应 | 裁剪不丢回执；超期仍 Unknown，不换键自动重做；重放返回原始 ackCursor/完整 changes，本地版本与 cursor 不倒退。 |
| schema | 缺 id/时间、key/id 不一致、错附件 taskId、未知扩展 | 坏命令拒绝且不堵其他任务；扩展字段保留并参与摘要。 |
| golden | server/desktop/mobile 消费同一 fixture | canonical bytes、requestSha256、snapshotSha256、最终 r6 状态一致；逐命令验证 deviceId、快照行/回执归属及版本，跨设备 opA 必须判非法。 |
| 恢复 | 每个取消点、缺附件、hash 错、磁盘满、权限失败 | 原任务/设置/附件/outbox 不变，无半套状态。 |
| 附件 | 手机 complete/archive 空变更集、元数据未完整预读、旧设备镜像、同 ID 不同 hash | 空变更集保留完整 payload 清单和现有附件；未预读返回 attachment_metadata_required；不删新文件；无缺失引用。 |
| 能力 | 旧服务端无 capabilities、旧客户端 PUT、legacy latest 与 v2 tombstone、代理裸 404 | legacy latest 永不返回 v2 tombstone；老手机写被拒后停 Worker，不能清空任务；新入口 404 不当空快照；本地队列保留。 |
| 认证 | 真正撤销/过期、403、TLS/JSON 错、账户切换 | 只有明确凭证失效清会话；owner 隔离，无跨账号队列。 |
| 手机 | API 26/31/新版及目标 OEM、进程回收/Worker 被杀 | 离线意图与 owner 不丢；不承诺后台准实时。 |
| 升级 | 旧 APK 覆盖、旧私钥验证、Keystore/Widget 保留 | 正式证书匹配历史指纹；未验证不得发布。 |

## 8. 错误分类与客户端动作

| 类别 | 条件/机器码 | 本地状态与动作 |
|---|---|---|
| 确定成功 | 2xx 且 receipt/change 的 operationId、requestSha256 匹配 | Confirmed，原子更新基准；replay 同样成功。 |
| 未发送 | DNS/连接前失败、无网络、无会话、能力缺失 | Queued；离线意图保留，不写 Unknown。 |
| 结果未知 | 已发送后的超时/断连/取消、5xx、2xx JSON 错 | Unknown，原键查询/重试；用户取消也不例外。 |
| 限流 | 429/auth.rate_limited/sync.rate_limited | 保留状态，尊重 Retry-After，有界退避。 |
| 冲突 | 409 sync.conflict | Conflict，保存 current 与本地意图，按明确的冲突策略恢复。 |
| 键误用 | 409 sync.idempotency_mismatch | Blocked，记录客户端缺陷，禁止自动换内容重试。 |
| 永久拒绝 | 400 sync.invalid、413 quota、422 schema | Rejected，保留错误和本地内容，其他项继续。 |
| 协议不兼容 | capabilities 404/非 v2、sync.protocol_required、backup.legacy_write_unsupported | 停止写，保留队列，提示升级；不清本地数据。 |
| 游标过期 | 410 sync.cursor_invalid | 保留 outbox，重建 v2 快照，不能当作写失败。 |
| 回执不可考 | 回执在账户生命周期内保留；v2 不提供 `sync.receipt_expired` | 持续原键查询，无法确认时人工核对，不自动新键。 |
| 命令不存在 | 404 sync.command_not_found | 仅 v2 已协商且机器码可信，且本地能证明原请求未发送时才原键原摘要重发；否则保持 Unknown 并查询。 |
| 路由不存在 | 无机器码的 404/405/HTML | capability_unsupported 或 Unknown，不当作 command_not_found。 |
| 凭证失效 | 401/403 且 code=auth.required/session_revoked/session_expired/invalid_refresh | 停止调度、保留队列、清会话；重新登录同 owner 后补交。 |
| 权限/其他 401/403 | 非上述明确码、代理页面 | 保持 Unknown/Blocked，不清会话，先诊断。 |
| 本地故障 | SQLite busy/corrupt/IO/owner mismatch、设置提交失败 | 停止同步并保留现场；不重复 quarantine，不重建空库冒充恢复。 |

## 9. 给三个实现会话的接口清单

### A. `sync-core`（服务端 + 桌面）

1. 实现本文件第 2.1/2.2 表、约束、事务与第 3 节全部 v2 DTO；保留 `/v1` 读取兼容，legacy PUT 只写隔离归档。
2. 提供 `SyncCommandRequest/Receipt`、`CanonicalJsonV2`、`RequestDigest`、`SyncItem`、`SyncConflict`、`SnapshotV2` 的共享形状及 golden 校验，不得各自发明字段。
3. 服务端提供 `PushAsync` CAS+回执、`GetCommandAsync`、`GetItemAsync`、`CreateSnapshotV2Async`、legacy 接管及迁移冲突 API；`ArchiveLegacyBackupAsync` 不得依赖旧 `SaveItemsAsync` 或触碰权威当前项。
4. 桌面提供 `ILocalSyncStore.CommitLocalAsync`（任务/tombstone/outbox 同一事务）、`ApplyAuthoritativeAsync`（逐项版本+单调 cursor）、`ISyncTransport` v2 方法、`SyncOrchestrator.PushThenPullAsync`、`FirstRunMigrationCoordinator.ReconcileAsync`、`ConflictResolver`、`RestoreCoordinator`。
5. Tasks 提供同步专用事务接口：读取/写入原始 TaskItemDto+附件元数据+本地版本+tombstone，不通过 UI Revision 猜测；`ITasksApi` 现有签名可保持。
6. 与 C 约定 `IAttachmentStagingStore`/`AttachmentCommitCoordinator`：任务命令只提交已 staged 并验证的 blob 引用。
7. **所有权**：A 负责 `server Sync/Backups/Data`、桌面 `Sync/Tasks/Tasks.Sqlite` 和同步迁移，不直接修改 `Settings.Core/Settings.Sqlite`、Attachment 或 Auth 的实现。A 只消费 C 冻结的 `ISettingsRestoreTransaction`、`IAttachmentStagingStore`、`IAuthSessionValidator` 接口；跨模块 DTO 放现有 Contracts，不在 C 文件上叠加实现。
8. 交付服务端迁移 fixture、桌面旧库 fixture、golden consumer 和本矩阵中 A 范围测试；不能只做 BackupService 的额外覆盖。

### B. `mobile-reliability`（Android + 手机协议适配）

1. 实现第 2.3 owner SQLite、command_queue、task_tombstones、renderVersion 与同任务连续意图规则；完成/归档永远先本地持久化。
2. 实现 `IMosaicSyncTransport`：`Capabilities/Push/GetCommand/GetItem/Pull/LatestV2Snapshot/DownloadV2Snapshot`；DTO 严格使用第 3 节字段，digest 与 golden 一致。不得再调用 legacy `/v1/backups/latest` 构建 v2 基线。
3. 实现 `TaskCommandService.EnqueueIntentAsync`、`SyncWorker.ReconcileUnknownAsync/PushThenPullAsync`、`Projection.ApplyAuthoritativeAsync`；Push/Pull 共用该应用入口，必须校验 epoch、真实逐项 serverRevision 和单调 ackCursor，旧响应不得覆盖新投影。禁止在点击路径生成后即丢的随机键。
4. 接入第 8 节错误分类；只有明确失效凭证清会话；切换 owner、退出和旧 PendingIntent 不串队列。
5. SharedPreferences 只保留非权威配置；手机保留任务未知字段与附件元数据，不能清空桌面内容。
6. **所有权**：B 负责 `mobile/src/Mosaic.Mobile.Core/Sync/Commands/Projection/Api`、Wire/Storage、移动端配对调用与调度。B 不改服务端 Auth；服务端配对端点由 C 实现，B 只按 `MobilePairingEndpoints` 的冻结 request/response、错误码与恢复语义调用。
7. 配对恢复、WorkManager、广播、投影和真机脚本沿用主计划范围；不改正式签名配置。

### C. `platform-hardening`（认证、附件、平台）

1. 提供附件 staged blob 接口：`PrepareAsync(id,taskId,size,sha256,stream)`、`CommitAsync(stagingId,expectedAttachmentRevision)`、`AbortAsync`、`VerifyAsync`、`OpenVerifiedAsync`；提交版本由 A 的命令事务决定。
2. 旧 `DELETE /v1/attachments/{id}` 在 v2 模式下不得无版本镜像删除；实现带 `baseServerRevision/clientOperationId` 的 tombstone 或明确 409 要求走同步命令。
3. 附件文件名/大小/hash 与所属任务验证、配额、同卷临时文件、旧 blob 保留、垃圾回收、崩溃恢复与清理指标符合第 5 节。
4. **所有权**：C 负责 `Settings.Core/Settings.Sqlite`、`Attachments`、服务端 `Auth/MobilePairing/BackupCrypto/Storage` 与平台加固；A/B 不修改这些文件。C 独占实现 `ISettingsRestoreTransaction.PrepareAsync/CommitAsync/RollbackAsync`、`IAttachmentStagingStore`、`IAuthSessionValidator`、`MobilePairingEndpoints`，并保证同一 owner 的恢复日志与崩溃恢复。
5. **接口评审冻结**：A+C 在实现前冻结 `ISettingsRestoreTransaction`、`IAttachmentStagingStore`、`IAuthSessionValidator` 的 DTO/事务边界；B+C 冻结配对 wire 后，B 不再另建服务端 Auth 端点。评审只确定接口，不引入第三方共享可变状态。
6. 与 A 联合验证缺 blob/hash 错/磁盘满/权限失败时 DB 与文件均无可观察半套状态。

## 10. 开放风险与发布闸门

1. **迁移无法自动证明历史先后**：旧桌面整包和手机增量没有时间链可安全比较；因此本契约选择 pending 冲突而非“自动合并”。首轮需要用户处理，不能宣称零操作迁移。
2. **旧手机在途写无法完整取证**：旧实现没有持久 operation 请求体；升级必须停旧 Worker 并读权威项，不能恢复一个从未持久化的精确请求。
3. **SQLite 与文件系统不是单一事务**：附件原子性依赖 staging+旧 blob 保留+启动恢复日志；必须实际故障注入，不能只靠 `File.Move` 注释宣称一致。
4. **回执长期存储成本**：回执在账户生命周期内保留，每账户预算需要容量监测；不能在超预算时破坏“同键不同请求不误判成功”。达到预算必须限流/告警并保留 Unknown 语义，产品需另行评估冷存储归档，但冷归档仍须可查，不能视为可重做。
5. **历史字段扩展**：任务未知字段由手机保留但服务端通用 schema 只冻结现有字段；新增关联实体必须先升级 schema/golden，不能塞入隐式本机状态。
6. **设置与任务跨表恢复**：需现有 Settings 事务与 Tasks `IDatabaseSession` 真正可组合；若当前实现不能同库同事务，应先改造再开放原子恢复，不得部分成功。
7. **发布与签名**：本阶段不验证私钥、不构建 APK/MSI、不部署。正式发布仍以旧证书验明、覆盖升级和跨端真实 Kestrel/SQLite 验收为闸门。

阶段 0 的校验只证明文档、fixture 可解析和契约静态一致，不证明任何功能源码已实现；本工作树没有修改 `docs/mobile-refactor-plan.md` 或任何客户端/服务端源码。

**集成交付约束**：本契约按 A/B/C 分包并行，但不拆分同一需求变更的验收单元。功能集成时必须由主集成提交统一携带 A/B/C 源码、受影响测试、用户可见行为、迁移逻辑与验收项、`docs/implementation-status.md` 根因/改动位置和发布说明；不能把分包提交当作各已完成的独立发布。集成前按第 9 节冻结接口并行，集成后统一运行跨端闭环，按 `AGENTS.md` 一次交付。

## 11. 桌面实施记录 · WIN-SYNC-RECOVERY

本节只记录桌面侧三条契约的落地位置（工作分支 `graph/WIN-SYNC-RECOVERY`），服务端 `server/src/Mosaic.Server/Sync/` 未改动。

### 根因位置

- `src/Modules/Sync/Mosaic.Sync.Core/Internal/SyncService.cs` 的 `SynchronizeAsync` 上传循环：命令发送失败一律按错误码直接失败或直接算冲突，没有“结果未知”这一类，网络/超时/5xx 之后既不查回执也不区分服务端是否已提交。触发条件：请求已到达服务端但响应在网络层丢失。
- `SyncService.DownloadAndReplaceAsync`：拿到快照后直接 `Records()` 并进入 `PrepareRestoreAsync/CommitRestoreAsync`，snapshotId、epoch、item kind/key/payload 都没有写库前校验。触发条件：服务端返回空 snapshotId、其他 epoch 的快照或不可解析的 item。
- `SyncService` 迁移分支：`ImportLegacyAsync` 返回 `conflicts>0` 后直接重发命令，服务端待收敛冲突在本地没有任何记录。
- `src/Modules/Storage/Mosaic.Tasks.Sqlite/Internal/SqliteTaskSyncRepository.cs` 的 `PrepareRestoreAsync`：`attachments_json` 固定写 `'[]'`，快照 item 的附件集合在恢复暂存阶段被丢弃。
- `src/Modules/Sync/Mosaic.Sync.Http/HttpSyncTransport.cs` 的 `SendAsync`：5xx 与非 JSON 错误体按普通错误解析；未取消的 `OperationCanceledException`（HttpClient 超时）直接抛出。两者都无法被上层识别为“结果未知”。

### 改动位置

- `SyncContracts.cs`：`SyncErrorCodes` 新增 `RequestTimeout`/`ServerUnavailable`/`CommandNotFound`/`InvalidResponse`；`SnapshotInvalid` 的码值由 `SYNC_SNAPSHOT_INVALID` 收敛为 `sync.snapshot_invalid`（与 `mobile-android/.../SyncEngine.kt:351` 一致）；新增 `SyncMigrationConflict`；`ISyncTransport` 新增带默认实现的 `GetMigrationConflictsAsync`。
- `HttpSyncTransport.cs`：新增 `GetMigrationConflictsAsync`（`GET /v1/sync/migrations/conflicts`，解析 `items`，`JsonElement` 值 clone 后返回）；`SendAsync` 对 5xx 返回 `SYNC_SERVER_ERROR`、对未取消的取消异常返回 `SYNC_TIMEOUT`；快照解析对 `snapshotId`/`epoch` 缺字段不再抛异常，改由上层校验拒绝。
- `SyncService.cs`：上传循环新增未知在途对账（`IsUnknownOutcome`/`QueryReceiptAsync`/`MarkCommittedAsync`/`StopConflictedKeyAsync`）；迁移分支新增 `RecordMigrationConflictsAsync`；`DownloadAndReplaceAsync` 在 `Records()` 之前新增 `ValidateSnapshotForRestore`（当前 epoch 取服务端 capabilities）；`Records()` 改用 `SyncErrorCodes.SnapshotInvalid`。
- `SqliteTaskSyncRepository.cs`：`PrepareRestoreAsync` 把 `record.Attachments` 序列化进 `attachments_json`；`CommitRestoreAsync` 逐键校验暂存附件 id 与提交清单一致（`SameAttachmentIds`）。
- 测试：`tests/Mosaic.Sync.Core.Tests/SyncV2ServiceTests.cs`（契约1 5 个用例含 2 条 Theory 行、R3 回归 2 例、契约2 4 例、契约3 1 例）与 `tests/Mosaic.Auth.Http.Tests/HttpSyncTransportTests.cs`（迁移冲突端点字段、5xx、超时各 1 例）。

### 已知缺口

- `ILocalSyncStore.MarkPushedAsync` 没有游标槽位，且回执 `ackCursor` 是服务端账户级全局游标，不能当作本地 pull 游标：R2 曾让 push 成功后将回执 `ackCursor` 写进 `sync_meta.cursor`，这会在两次同步之间跳过其他设备已写入、尚未拉取的增量；R3 已撤销该逻辑并恢复 `MarkPushedAsync` 原签名。回执 `ackCursor` 只作“请求已提交”的证据，本地游标只由 pull（`ApplyChangesAsync`）与快照恢复（`ReplaceSnapshotAsync`/`CommitRestoreAsync`）推进。回归用例：回执确认后本地游标不变；确认后的 pull 仍从 push 前游标拉到他设备在 push 之前写入的增量。
- 迁移冲突写入本地冲突表复用了既有 `ISyncOutboxQuarantine.QuarantinePendingAsync`（冲突行主键为 `migration-conflict:{conflictId}`，与 outbox 的 32 位十六进制 operationId 不同域，不会删除真实待发项）。为它单独开 store 能力需要修改只读的 `ITaskSyncStore.cs`。
- 恢复暂存附件只落 `sync_restore_stage.attachments_json` 并在提交时校验；blob 下载与 `task_attachments` 投影属于附件节点范围。
- 契约要求“回执 404 → 原键重发一次”，本文第 8 节矩阵对 404 的要求更保守（仅在能证明原请求未发送时才重发）。本节点按任务图契约实现为重发一次，并在回执仍不可确认时保持 Unknown。

### 迁移影响

- 不改变本地数据库结构（`sync_restore_stage.attachments_json` 列已存在），无旧数据迁移；旧安装升级后无需处理。
- `sync.snapshot_invalid` 码值变更影响桌面错误文案映射的键值（`AuthLocalization.cs` 按常量名映射，不受影响）与任何按字面码值判断的外部消费者。
