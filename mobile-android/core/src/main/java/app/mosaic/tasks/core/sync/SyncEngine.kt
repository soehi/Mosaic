package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.auth.SessionRequiredException
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncChangeDto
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
    private val onConflict: (suspend (kind: String, key: String) -> Unit)? = null,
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

                    PushOutcome.Blocked -> {
                        // 409 回执已落盘（markConflict），用户还没有选择处理方式。
                        // 此时刷新冲突项的当前版本，避免冲突横幅继续显示回执里的旧快照。
                        // 对账失败不阻塞本轮同步，冲突本身仍留给 UI 处理。
                        val key = outbox.lastConflictKey
                        if (!key.isNullOrBlank() && onConflict != null) {
                            try {
                                onConflict.invoke(TASK_KIND, key)
                            } catch (e: CancellationException) {
                                throw e
                            } catch (_: Exception) {
                                // 对账是尽力而为：网络或落盘失败时保留冲突回执。
                            }
                        }
                        break
                    }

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

    /**
     * 单项对账：读取服务端当前项，核对 revision、deleted 与 epoch 后只校正该项投影。
     *
     * 触发场景由调用方决定，不是每轮同步的固定步骤：
     * - 409 冲突回执到达后、用户选择“以服务端为准/保留本地”之前，刷新冲突项的真实当前版本；
     * - 恢复流程进入前校正单项投影。
     *
     * 不覆盖本地待发意图：落盘走 [SyncStore.applyReconciledItem]，同任务存在
     * pending/sending/conflict outbox 时跳过并计入 `skipped`，本地冲突留给 UI 处理；
     * `deleted=true` 走墓碑分支，不复活本地任务；对账项 revision 低于本地投影时跳过。
     * 落盘时在事务内复读 epoch，与取数前不一致（TOCTOU）则不写投影并返回
     * [ItemReconcileOutcome.EpochMismatch]。尚未 bootstrap 或本地基线被移除时同样不落盘。
     */
    suspend fun reconcile(kind: String, key: String): ItemReconcileOutcome {
        if (kind.isBlank() || key.isBlank()) {
            return ItemReconcileOutcome.Unavailable("sync.item_key_missing", "缺少对账项标识。")
        }

        val capabilities = try {
            gateway.capabilities()
        } catch (e: Exception) {
            return reconcileFailure(e)
        }
        if (capabilities.protocol < REQUIRED_PROTOCOL) {
            return ItemReconcileOutcome.Unavailable(
                "sync.protocol_unsupported",
                "服务端同步协议 ${capabilities.protocol}，客户端需要 $REQUIRED_PROTOCOL。",
            )
        }

        val declaredEpoch = capabilities.epoch.takeIf(::isRealEpoch)
        val state = store.load(serverUrl)
        val storedEpoch = state?.epoch?.takeIf(::isRealEpoch)
        if (state == null || !state.bootstrapped || storedEpoch == null) {
            return ItemReconcileOutcome.Unavailable(
                "sync.not_bootstrapped",
                "本地还没有可校正的同步基线。",
            )
        }
        if (declaredEpoch != null && declaredEpoch != storedEpoch) {
            return ItemReconcileOutcome.EpochMismatch(declaredEpoch, storedEpoch)
        }

        val item = try {
            gateway.currentItem(kind, key)
        } catch (e: ApiException) {
            if (e.status == 404 && e.code == "sync.item_not_found") {
                return ItemReconcileOutcome.NotFound(kind, key)
            }
            return reconcileFailure(e)
        } catch (e: Exception) {
            return reconcileFailure(e)
        }

        val itemEpoch = item.epoch.takeIf(::isRealEpoch)
        if (itemEpoch != null && itemEpoch != storedEpoch) {
            return ItemReconcileOutcome.EpochMismatch(storedEpoch, itemEpoch)
        }
        if (item.serverRevision <= 0) {
            return ItemReconcileOutcome.Unavailable("sync.item_invalid", "服务端当前项缺少有效 revision。")
        }

        // 服务端当前项转成一条“增量变更”：删除项不带 payload（墓碑），
        // 非删除项以服务端 revision 为权威值写入投影。
        val change = SyncChangeDto(
            cursor = state.cursor ?: "0",
            serverRevision = item.serverRevision,
            kind = item.kind.ifBlank { kind },
            key = item.key.ifBlank { key },
            deleted = item.deleted,
            payload = if (item.deleted) null else item.payload,
            epoch = storedEpoch,
        )
        val result = try {
            store.applyReconciledItem(
                serverUrl = serverUrl,
                epoch = storedEpoch,
                change = change,
                migrationState = capabilities.migrationState,
                migrationStateDetail = capabilities.migrationStateDetail,
            )
        } catch (e: Exception) {
            return reconcileFailure(e)
        }
        return when (result) {
            is ReconcileApplyResult.EpochMismatch -> {
                val actualEpoch = result.actualEpoch
                if (actualEpoch == null) {
                    ItemReconcileOutcome.Unavailable(
                        "sync.not_bootstrapped",
                        "对账期间本地基线已被移除，交给下一轮同步重建。",
                    )
                } else {
                    ItemReconcileOutcome.EpochMismatch(result.expectedEpoch, actualEpoch)
                }
            }

            is ReconcileApplyResult.Applied -> ItemReconcileOutcome.Reconciled(
                kind = change.kind,
                key = change.key,
                serverRevision = item.serverRevision,
                deleted = item.deleted,
                epoch = storedEpoch,
                applied = result.applied,
                skipped = result.skipped,
            )
        }
    }

    private fun reconcileFailure(e: Throwable): ItemReconcileOutcome = when (e) {
        is CancellationException -> throw e
        is SessionRequiredException, is SessionExpiredException ->
            ItemReconcileOutcome.Unavailable("auth.required", e.message)
        is ApiException ->
            ItemReconcileOutcome.Unavailable(if (e.isAuthFailure) "auth.required" else e.code, e.serverMessage)
        is SyncProtocolException -> ItemReconcileOutcome.Unavailable(e.code, e.message)
        is IOException -> ItemReconcileOutcome.Unavailable("sync.offline", e.message)
        else -> ItemReconcileOutcome.Unavailable("sync.client_error", e.message)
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
        const val TASK_KIND = "task"
        private val EPOCH_PATTERN = Regex("^[0-9a-fA-F]{32}$")
    }
}
