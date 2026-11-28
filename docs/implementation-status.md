# 阶段 1 A 包实施状态（服务端 + 桌面统一同步）

状态：按阶段 0 冻结正文 §3.1–3.6 的 flat wire 实现，已提交并完成定向验证。golden 由 sync-contract 按正文修正，不以旧 fixture 形状改变协议。没有发布或推送。

## 根因位置（基线 3b7617d）
- `server/src/Mosaic.Server/Backups/BackupService.cs:57-270` `UploadAsync`：桌面整包独立写 `backup_items`，revision 来自桌面，不更新 `sync_items`、不检查手机逐项版本。
- `server/src/Mosaic.Server/Sync/SyncService.cs:126-293` `ApplyAsync`：桌面 revision 可直接覆盖 `sync_items`，无请求摘要、无设备来源证明、无永久回执、无冲突形状。
- `src/Modules/Storage/Mosaic.Tasks.Sqlite/Internal/SqliteTaskRepository.cs` 与桌面恢复路径：任务编辑、tombstone、outbox 和恢复不在同一 `IDatabaseSession.TransactionAsync`。

## 改动位置
- 服务端迁移 5：`server/src/Mosaic.Server/Data/Schema.cs` `Migration5`、`DatabaseMigrator.cs` `ApplyAsync`；新增 epoch/cursor/floor、永久回执、快照/read proof、legacy 归档、迁移冲突表及附件版本列。
- flat wire：`server/src/Mosaic.Server/Sync/V2Contracts.cs`、`V2Validation.cs`、`V2Json.cs`；`POST /v1/sync/changes` 接受 `protocol/deviceId/kind/key/payload/deleted/baseServerRevision/clientRevision/clientOperationId/idempotencyKey/baseProof/attachments`，未知/重复字段拒绝，旧写返回 409 `sync.protocol_required`。
- 命令执行：`server/src/Mosaic.Server/Sync/V2CommandExecutor.cs` `ExecuteAsync/ReceiptAsync/ValidateProofAsync/AttachmentsAsync`；同事务 CAS、幂等、附件发布和完整 `changes` 回执。
- 快照：`server/src/Mosaic.Server/Sync/V2SnapshotService.cs` `CreateAsync/LatestAsync/GetAsync`；`server/src/Mosaic.Server/Sync/SyncService.cs` `PullV2Async/PullAsync/CurrentItemAsync/MigrationConflictsAsync/ImportAsync`。
- 端点：`server/src/Mosaic.Server/Sync/SyncEndpoints.cs`；`server/src/Mosaic.Server/Backups/BackupService.cs`、`BackupEndpoints.cs`。
- 桌面契约：`src/Modules/Sync/Mosaic.Sync.Contracts/SyncContracts.cs`、`SyncCanonicalJson.cs`；`src/Modules/Tasks/Mosaic.Tasks.Contracts/TaskSyncContracts.cs`；`src/Modules/Tasks/Mosaic.Tasks.Persistence.Contracts/ITaskSyncStore.cs`。
- 桌面持久化：`src/Modules/Storage/Mosaic.Tasks.Sqlite/Migrations/006_UnifiedSyncV2.sql`；`SqliteTaskRepository.cs`（编辑与 outbox/tombstone 同事务、完整附件清单、秒级 UTC）；`SqliteTaskSyncRepository.cs`（cursor/epoch 与远端变更同事务、恢复暂存/提交、迟到响应防倒退）；`TasksSqliteModule.cs`。
- 桌面同步：`src/Modules/Sync/Mosaic.Sync.Core/Internal/SyncService.cs`、`GuardedSyncApi.cs`、`SyncModule.cs`；`src/Modules/Sync/Mosaic.Sync.Http/HttpSyncTransport.cs`、`HttpSyncModule.cs`；`src/Mosaic.Desktop/BuiltInModuleCatalog.cs`。
- 测试与基线：`server/tests/Mosaic.Server.Tests/SyncV2Tests.cs`、`MobilePairingTests.cs`、`BackupTests.cs`、`SyncTests.cs`、`LoggingAndMigrationTests.cs`；`tests/Mosaic.Storage.Sqlite.Tests/SyncV2PersistenceTests.cs`；`tests/Mosaic.Sync.Core.Tests/SyncV2ServiceTests.cs`；`build/project-boundaries.json`、`build/public-api.txt`。

## Mobile 对齐 DTO/JSON

`POST /v1/sync/changes`：

```json
{
  "protocol": 2,
  "deviceId": "mobile-m",
  "kind": "task",
  "key": "task.aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "payload": {
    "id": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
    "title": "任务",
    "notes": "",
    "isCompleted": false,
    "createdAtUtc": "2026-01-01T00:00:00Z",
    "updatedAtUtc": "2026-01-01T01:00:00Z",
    "revision": 2,
    "completedAtUtc": null,
    "archivedAtUtc": null,
    "restoredAtUtc": null,
    "attachments": []
  },
  "deleted": false,
  "baseServerRevision": 1,
  "clientRevision": 2,
  "clientOperationId": "0000000000004000800000000000000a",
  "idempotencyKey": "0000000000004000800000000000000a",
  "baseProof": { "sourceOperation": "00000000000040008000000000000009" },
  "attachments": []
}
```

成功响应：`{protocol:2,outcome:"applied",replayed:false,receipt:{operationId,requestSha256,outcome,serverRevision,cursor,ackCursor,change,changes},cursor,ackCursor,changes,change,epoch}`。冲突：HTTP 409 `sync.conflict`，details 含 `operationId/requestSha256/baseServerRevision/current`；未证明来源：409 `sync.unverified_base`；附件冲突：409 `sync.attachment_conflict`。

`POST /v1/sync/snapshots` 返回 flat `{protocol,format,snapshotId,sequence,epoch,floor,cursor,startCursor,selfContained,createdAt,contentSha256,items,pendingConflictCount}`；`GET /v1/sync/snapshots/latest`、`/snapshots/{id}` 同形。`GET /v1/sync/commands/{operationId}` 返回 `{found,receipt}`。`GET /v1/sync/pull` 返回 `{protocol,epoch,changes,nextCursor,hasMore,floor}`，cursor/floor 均为十进制字符串。单项从未存在返回 404 `sync.item_not_found`，tombstone 返回 200。

## 迁移与已有安装影响
- 服务端 migration 5 追加式；旧备份可读，旧整包写返回 409 并归档到 `legacy_backup_archives`，不写权威表。
- 桌面 migration 006 追加式；新增同步状态/outbox/冲突/恢复暂存，`task_attachments` 增加 `server_revision`。首启登录前编辑已持久化在 outbox。

## 已自动验证
- `server/tests/Mosaic.Server.Tests`：86/86 通过（含 SyncV2、Sync、Backup、迁移、MobilePairing）。
- `tests/Mosaic.Sync.Core.Tests`：5/5 通过。
- `tests/Mosaic.Storage.Sqlite.Tests`：31/31 通过。
- `tests/Mosaic.Tasks.Core.Tests`：39/39 通过。
- `tests/Mosaic.Architecture.Tests`：4/4 通过。
- `src/Mosaic.Desktop/Mosaic.Desktop.csproj` Debug 构建通过。
- 所有验证均串行单项目执行（`MSBUILDDISABLENODEREUSE=1`），未跑解决方案、手机真机、Kestrel 跨端、MSI/APK 或部署。

## 未实现 / 接口缺口
- 正文附件命令只带附件 `id`，没有 `stagingId`；C 的 `CommitForSyncAsync` 需要 stagingId，无法从 wire 推导。A 当前按“已上传附件元数据 + 同一事务发布 serverRevision”实现，不新增 wire 字段；C 的字节 staging 继续负责上传阶段。
- `ISettingsRestoreTransaction` 尚未合并进本分支；桌面恢复已做任务/附件元数据暂存校验，设置跨表同事务需 C 产物落地后在 `CommitRestoreAsync` 的 `IDatabaseSession.TransactionAsync` 中接入。
- `baseProof` 对从远端拉取后本地再编辑的任务，仍需要持久化“对应快照 ID/逐项版本”的证明；当前本地记录保留 `base_proof_json` 字段，但拉取路径尚未自动生成快照证明，需在平台/同步联调时补齐。
- 桌面本地附件 SHA 由附件上传链提供；没有 SHA 的本地附件不能生成合法 v2 payload，当前不会伪造 hash。

## 回滚
回滚到 `d7af0f3` 或阶段 0 `8b829b1`；已有用户数据库需按备份恢复迁移前状态。
