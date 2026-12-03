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
 * 3. 先发送本地 outbox（写命令），再按 `nextCursor` 循环 `GET /v1/sync/pull`，
 *    每页与游标在同一个 Room 事务内落盘；
 * 4. 服务端返回游标/epoch 失效（409）时重建快照一次后重试，重建会把 outbox 重排到新基线。
 */
class SyncEngine(
    private val gateway: SyncGateway,
    private val store: SyncStore,
    private val serverUrl: String,
    private val deviceId: String,
    private val clock: () -> Long = System::currentTimeMillis,
    private val outbox: OutboxPusher? = null,
    private val recoverAttachments: suspend () -> Unit = {},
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

        // 旧服务端把能力探测的 epoch 固定为 "ready"，真实 epoch 只在快照/分页里给出。
        // 这类值不能参与比较，否则每次同步都会判成 epoch 不一致。
        val declaredEpoch = capabilities.epoch.takeIf(::isRealEpoch)

        var applied = 0
        var skipped = 0
        var pages = 0
        var usedSnapshot = false
        var rebases = 0

        var state = store.load(serverUrl)
        val storedEpoch = state?.epoch?.takeIf(::isRealEpoch)
        val needsBootstrap = state == null || !state.bootstrapped || storedEpoch == null ||
            (declaredEpoch != null && storedEpoch != declaredEpoch)
        if (needsBootstrap) {
            val result = try {
                bootstrap(capabilities, declaredEpoch)
            } catch (e: Exception) {
                return failure(e)
            }
            usedSnapshot = true
            applied += result.applied
            skipped += result.skipped
            state = store.load(serverUrl)
        }

        var effectiveEpoch: String = state?.epoch?.takeIf(::isRealEpoch) ?: declaredEpoch
            ?: return recordError("sync.epoch_missing", "服务端没有返回可用的同步 epoch。")

        var cursor = state?.cursor ?: "0"
        var pushed = 0

        // 本地写入先出队。NeedsRebase 说明基线已过期：重建快照后重排 outbox 再继续。
        if (outbox != null) {
            while (true) {
                try {
                    recoverAttachments()
                } catch (e: Exception) {
                    return failure(e)
                }
                when (val result = outbox.push()) {
                    is PushOutcome.Done -> {
                        pushed += result.pushed
                        break
                    }

                    PushOutcome.Blocked -> break

                    PushOutcome.NeedsRebase -> {
                        if (rebases >= MAX_REBASES) {
                            return recordError("sync.rebase_exhausted", "本地改动基线在重建后仍然失效。")
                        }
                        rebases++
                        val result2 = try {
                            bootstrap(capabilities, declaredEpoch)
                        } catch (e: Exception) {
                            return failure(e)
                        }
                        usedSnapshot = true
                        applied += result2.applied
                        skipped += result2.skipped
                        val rebased = store.load(serverUrl)
                        effectiveEpoch = rebased?.epoch?.takeIf(::isRealEpoch) ?: effectiveEpoch
                        cursor = rebased?.cursor ?: "0"
                    }

                    PushOutcome.AuthRequired -> return SyncOutcome.AuthRequired

                    is PushOutcome.Offline -> break

                    is PushOutcome.Failed -> return recordError(result.code, result.message)
                }
            }
        }

        while (true) {
            if (pages >= MAX_PAGES) {
                store.markSynced(serverUrl, clock())
                return SyncOutcome.Success(
                    applied,
                    skipped,
                    pages,
                    usedSnapshot,
                    truncated = true,
                    pushed = pushed,
                )
            }

            val page = try {
                gateway.pull(deviceId, cursor, effectiveEpoch, PAGE_SIZE)
            } catch (e: Exception) {
                if (e is ApiException && e.isCursorInvalid && rebases < MAX_REBASES) {
                    rebases++
                    val result = try {
                        bootstrap(capabilities, declaredEpoch)
                    } catch (inner: Exception) {
                        return failure(inner)
                    }
                    usedSnapshot = true
                    applied += result.applied
                    skipped += result.skipped
                    val rebased = store.load(serverUrl)
                    effectiveEpoch = rebased?.epoch?.takeIf(::isRealEpoch) ?: effectiveEpoch
                    cursor = rebased?.cursor ?: "0"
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
            val pageEpoch = page.epoch.takeIf(::isRealEpoch)
            if (pageEpoch != null && pageEpoch != effectiveEpoch) {
                if (rebases >= MAX_REBASES) {
                    return recordError("sync.epoch_mismatch", "服务端 epoch 在同步过程中发生变化。")
                }
                rebases++
                val result = try {
                    bootstrap(capabilities, declaredEpoch)
                } catch (e: Exception) {
                    return failure(e)
                }
                usedSnapshot = true
                applied += result.applied
                skipped += result.skipped
                val rebased = store.load(serverUrl)
                effectiveEpoch = rebased?.epoch?.takeIf(::isRealEpoch) ?: effectiveEpoch
                cursor = rebased?.cursor ?: "0"
                continue
            }

            val result = try {
                store.applyPage(
                    serverUrl = serverUrl,
                    epoch = effectiveEpoch,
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
        return SyncOutcome.Success(applied, skipped, pages, usedSnapshot, pushed = pushed)
    }

    private suspend fun bootstrap(capabilities: SyncCapabilitiesDto, declaredEpoch: String?): ApplyResult {
        val snapshot = gateway.createSnapshot(deviceId)
        if (snapshot.protocol < REQUIRED_PROTOCOL) {
            throw SyncProtocolException("sync.protocol_unsupported", "快照协议 ${snapshot.protocol} 不受支持。")
        }
        val snapshotEpoch = snapshot.epoch.takeIf(::isRealEpoch)
            ?: throw SyncProtocolException("sync.epoch_missing", "快照缺少有效的同步 epoch。")
        if (declaredEpoch != null && snapshotEpoch != declaredEpoch) {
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

    /** 真实 epoch 是 32 位十六进制；旧服务端的能力探测会返回 "ready" 等占位值。 */
    private fun isRealEpoch(value: String): Boolean = EPOCH_PATTERN.matches(value)

    companion object {
        const val REQUIRED_PROTOCOL = 2
        const val PAGE_SIZE = 100
        const val MAX_PAGES = 200
        const val MAX_REBASES = 1
        private val EPOCH_PATTERN = Regex("^[0-9a-fA-F]{32}$")
    }
}
