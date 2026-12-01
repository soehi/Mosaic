package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.auth.SessionRequiredException
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import kotlinx.coroutines.CancellationException
import java.io.IOException

/**
 * v2 只读同步：
 * 1. `GET /v1/sync/capabilities` 探测协议、epoch 与迁移状态；
 * 2. 无基线、`bootstrapped=false` 或 epoch 变化时，`POST /v1/sync/snapshots` 取自包含快照并整体替换；
 * 3. 按 `nextCursor` 循环 `GET /v1/sync/pull`，每页与游标在同一个 Room 事务内落盘；
 * 4. 服务端返回游标/epoch 失效（409）时重建快照一次后重试。
 *
 * 不发送任何写命令；M2/M3 的离线队列不在这里。
 */
class SyncEngine(
    private val gateway: SyncGateway,
    private val store: SyncStore,
    private val serverUrl: String,
    private val deviceId: String,
    private val clock: () -> Long = System::currentTimeMillis,
) {
    suspend fun sync(): SyncOutcome {
        val capabilities = try {
            gateway.capabilities()
        } catch (e: Exception) {
            return failure(e)
        }

        if (capabilities.protocol < REQUIRED_PROTOCOL) {
            return recordError(
                code = "sync.protocol_unsupported",
                message = "服务端同步协议 ${capabilities.protocol}，客户端需要 $REQUIRED_PROTOCOL。",
            )
        }
        if (capabilities.epoch.isBlank()) {
            return recordError("sync.epoch_missing", "服务端没有返回同步 epoch。")
        }

        var applied = 0
        var skipped = 0
        var pages = 0
        var usedSnapshot = false
        var rebases = 0

        var state = store.load(serverUrl)
        if (state == null || !state.bootstrapped || state.epoch != capabilities.epoch) {
            val result = try {
                bootstrap(capabilities)
            } catch (e: Exception) {
                return failure(e)
            }
            usedSnapshot = true
            applied += result.applied
            skipped += result.skipped
            state = store.load(serverUrl)
        }

        var cursor = state?.cursor ?: "0"

        while (true) {
            if (pages >= MAX_PAGES) {
                store.markSynced(serverUrl, clock())
                return SyncOutcome.Success(applied, skipped, pages, usedSnapshot, truncated = true)
            }

            val page = try {
                gateway.pull(deviceId, cursor, capabilities.epoch, PAGE_SIZE)
            } catch (e: Exception) {
                if (e is ApiException && e.isCursorInvalid && rebases < MAX_REBASES) {
                    rebases++
                    val result = try {
                        bootstrap(capabilities)
                    } catch (inner: Exception) {
                        return failure(inner)
                    }
                    usedSnapshot = true
                    applied += result.applied
                    skipped += result.skipped
                    cursor = store.load(serverUrl)?.cursor ?: "0"
                    continue
                }
                return failure(e)
            }

            if (page.protocol < REQUIRED_PROTOCOL) {
                return recordError(
                    "sync.protocol_unsupported",
                    "拉取分页协议 ${page.protocol} 不受支持。",
                )
            }
            if (page.epoch.isNotBlank() && page.epoch != capabilities.epoch) {
                if (rebases >= MAX_REBASES) {
                    return recordError("sync.epoch_mismatch", "服务端 epoch 在同步过程中发生变化。")
                }
                rebases++
                val result = try {
                    bootstrap(capabilities)
                } catch (e: Exception) {
                    return failure(e)
                }
                usedSnapshot = true
                applied += result.applied
                skipped += result.skipped
                cursor = store.load(serverUrl)?.cursor ?: "0"
                continue
            }

            val result = try {
                store.applyPage(
                    serverUrl = serverUrl,
                    epoch = capabilities.epoch,
                    nextCursor = page.nextCursor,
                    changes = page.changes,
                    migrationState = capabilities.migrationState,
                    migrationStateDetail = capabilities.migrationStateDetail,
                )
            } catch (e: Exception) {
                return failure(e)
            }
            applied += result.applied
            skipped += result.skipped
            cursor = CursorTools.max(cursor, page.nextCursor) ?: cursor
            pages++
            if (!page.hasMore) break
        }

        store.markSynced(serverUrl, clock())
        return SyncOutcome.Success(applied, skipped, pages, usedSnapshot)
    }

    private suspend fun bootstrap(capabilities: SyncCapabilitiesDto): ApplyResult {
        val snapshot = gateway.createSnapshot(deviceId)
        if (snapshot.protocol < REQUIRED_PROTOCOL) {
            throw SyncProtocolException("sync.protocol_unsupported", "快照协议 ${snapshot.protocol} 不受支持。")
        }
        if (snapshot.epoch.isNotBlank() && snapshot.epoch != capabilities.epoch) {
            throw SyncProtocolException("sync.epoch_mismatch", "快照 epoch 与能力探测不一致。")
        }
        if (snapshot.snapshotId.isBlank()) {
            throw SyncProtocolException("sync.snapshot_invalid", "快照缺少 snapshotId。")
        }
        return store.replaceFromSnapshot(
            serverUrl = serverUrl,
            snapshot = snapshot,
            migrationState = capabilities.migrationState,
            migrationStateDetail = capabilities.migrationStateDetail,
        )
    }

    private suspend fun failure(e: Throwable): SyncOutcome = when (e) {
        is CancellationException -> throw e
        is SessionRequiredException, is SessionExpiredException -> SyncOutcome.AuthRequired
        is ApiException -> {
            if (e.isAuthFailure) SyncOutcome.AuthRequired
            else recordError(e.code, e.serverMessage)
        }

        is SyncProtocolException -> recordError(e.code, e.message)
        is IOException -> SyncOutcome.Offline(e.message)
        else -> recordError("sync.client_error", e.message)
    }

    private suspend fun recordError(code: String, message: String?): SyncOutcome {
        runCatching { store.recordError(serverUrl, code) }
        return SyncOutcome.Failed(code, message)
    }

    companion object {
        const val REQUIRED_PROTOCOL = 2
        const val PAGE_SIZE = 100
        const val MAX_PAGES = 200
        const val MAX_REBASES = 1
    }
}
