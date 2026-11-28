# 阶段 1 A 包实施状态（服务端 + 桌面统一同步）

状态：按 `docs/sync-recovery-plan.md` 正文 wire 实现并验证；golden fixture 与正文的 wire 形状存在未裁决冲突，见下。没有发布或推送。

## 根因位置（基线 3b7617d）
- `server/src/Mosaic.Server/Backups/BackupService.cs:57-270` `UploadAsync`：桌面整包独立写 `backup_items`，revision 来自桌面，不更新 `sync_items`、不检查手机逐项版本。
- `server/src/Mosaic.Server/Sync/SyncService.cs:126-293` `ApplyAsync`：桌面 revision 可直接覆盖 `sync_items`，无请求摘要、无来源证明、无永久回执、无冲突持久化。
- `src/Modules/Storage/Mosaic.Tasks.Sqlite/Internal/SqliteTaskRepository.cs` 与桌面恢复路径：任务编辑、tombstone、outbox 和恢复不在同一 `IDatabaseSession.TransactionAsync`，离线队列与恢复可丢失或倒退。

## 改动位置
- 服务端新增迁移 5：`server/src/Mosaic.Server/Data/Schema.cs` `Migration5`、`DatabaseMigrator.cs` 注册；新增 epoch/cursor/floor、永久回执、快照、read proof、legacy 归档、迁移冲突表。旧安装增量迁移，不重建数据库。
- `server/src/Mosaic.Server/Sync/V2Validation.cs`、`V2Json.cs`：严格 schema、canonical digest、设备标识与任务 key 校验。
- `server/src/Mosaic.Server/Sync/V2CommandExecutor.cs`：CAS、来源证明、逐项 version、冲突回执、附件原子引用、永久回执，全部在 `Database.WriteAsync` 单事务。
- `server/src/Mosaic.Server/Sync/V2SnapshotService.cs`、`V2State.cs`：自包含快照、content hash、cursor/sequence/read proof 同事务。
- `server/src/Mosaic.Server/Backups/BackupService.cs`、`BackupEndpoints.cs`：只保留 v2 快照读取；legacy PUT 隔离归档并返回 409。
- `server/src/Mosaic.Server/Sync/SyncEndpoints.cs`、`SyncService.cs`：capabilities、commands、receipts、pull、单项查询、快照、冲突接口；旧读取兼容。
- `server/src/Mosaic.Server/Data/Database.cs`、`SqliteExtensions.cs`：只读/初始化事务分离与 nullable scalar 读取。
- `src/Modules/Tasks/Mosaic.Tasks.Contracts/TaskSyncContracts.cs`、`src/Modules/Tasks/Mosaic.Tasks.Persistence.Contracts/ITaskSyncStore.cs`：最小跨模块接口，避免 Sync.Core 反向依赖 Sqlite。
- `src/Modules/Storage/Mosaic.Tasks.Sqlite/Migrations/006_UnifiedSyncV2.sql`：任务同步状态、版本化 tombstone、outbox、冲突与恢复暂存表。
- `src/Modules/Storage/Mosaic.Tasks.Sqlite/Internal/SqliteTaskRepository.cs`、`SqliteTaskSyncRepository.cs`：任务修改与 outbox 同事务；cursor/epoch 与远端变更同事务；重复页/迟到响应防倒退；恢复暂存校验后提交。
- `src/Modules/Sync/Mosaic.Sync.Contracts/*`、`Mosaic.Sync.Core/Internal/SyncService.cs`、`Mosaic.Sync.Http/HttpSyncTransport.cs`：v2 transport、push-then-pull、离线持久化、状态与冲突计数，保留 `ISyncApi` 可用性。
- `src/Mosaic.Desktop/BuiltInModuleCatalog.cs`：注入同步存储；不改 Settings.Core/Sqlite、Auth、MobilePairing、mobile、发布脚本。
- `build/project-boundaries.json`、`build/public-api.txt`：按实际依赖与导出类型更新。
- 测试新增/更新：`server/tests/Mosaic.Server.Tests/SyncV2Tests.cs`、`tests/Mosaic.Storage.Sqlite.Tests/SyncV2PersistenceTests.cs`、`tests/Mosaic.Sync.Core.Tests/SyncV2ServiceTests.cs`，以及旧 v1 写预期用例按新契约调整。

## 迁移与已有安装影响
- 服务端 migration 5 为追加式：`sync_items` 增加 client_revision/device_id/origin_operation_id/schema_version，`sync_changes` 增加 epoch/来源/schema_version，新建 v2 表；旧备份可读，旧整包写返回 409 并归档。
- 桌面 migration 006 为追加式：旧任务/附件表保留，新建 sync_meta/task_sync_state/sync_outbox/sync_conflicts/sync_restore_*；首次登录前本地编辑写入 outbox，登录后补交。

## 已自动验证
- `dotnet test server/tests/Mosaic.Server.Tests/Mosaic.Server.Tests.csproj --filter "BackupTests|SyncTests|SyncV2Tests|LoggingAndMigrationTests"`：13/13 通过。
- `dotnet test tests/Mosaic.Sync.Core.Tests/Mosaic.Sync.Core.Tests.csproj`：5/5 通过。
- `dotnet test tests/Mosaic.Storage.Sqlite.Tests/Mosaic.Storage.Sqlite.Tests.csproj`：31/31 通过。
- `dotnet test tests/Mosaic.Tasks.Core.Tests/Mosaic.Tasks.Core.Tests.csproj`：39/39 通过。
- `dotnet test tests/Mosaic.Architecture.Tests/Mosaic.Architecture.Tests.csproj`：4/4 通过。
- `dotnet build src/Mosaic.Desktop/Mosaic.Desktop.csproj --no-restore`：通过。

## 未实现 / 未验证 / 阻塞
- golden fixture 的 request 为单层 `{protocol,deviceId,...}`，无 operationId/schemaVersion；baseProof 为 `{snapshotId,itemServerRevision}`；附件变更为 `{id,baseServerRevision,deleted,payload}`；并含跨设备来源引用。正文要求不同形状。本包按正文实现，未把 golden 当权威，也未私自合成第三协议；需主会话裁决后统一。
- 设置原子恢复和附件 bytes 崩溃恢复依赖 platform C 提供可参与同一 `IDatabaseSession.TransactionAsync` 的设置事务与附件 staging；本包未修改 Settings.Core/Sqlite。
- `MobilePairingTests` 仍断言 legacy backup PUT 返回 201；按冻结契约返回 409，属于手机/配对验收范围，本包未改。
- 未运行真机、Kestrel 跨端端到端、MSI/APK 发布与部署。

## 回滚
回滚到 `8b829b1`（阶段 0 基线）即可完全移除本包；迁移表随代码回滚不再使用，已产生的用户数据库需由运维按备份恢复。
