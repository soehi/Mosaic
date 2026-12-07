package app.mosaic.tasks.core.auth

import app.mosaic.tasks.core.config.ServerAddress
import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.network.MosaicApi
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.core.wire.AccountDto
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SessionDto
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException

data class SessionAccount(val serverUrl: String, val userId: String)

data class SessionIdentity(
    val serverUrl: String,
    val origin: String,
    val userId: String,
    val email: String,
    val deviceLabel: String,
) {
    val account: SessionAccount get() = SessionAccount(serverUrl, userId)
}

/**
 * 本机（离线）账户的固定标识。它不是服务端账号，不参与令牌、认证接口或任何同步请求；
 * Room 库与已下载附件目录仍按 `serverUrl + userId` 摘要隔离，因此与服务端账号互不覆盖。
 */
val LocalSessionAccount = SessionAccount(serverUrl = "local://mosaic", userId = "local")

val SessionAccount.isLocal: Boolean
    get() = this == LocalSessionAccount

/** 本机身份没有邮箱，设备标签固定为“本机”。 */
val LocalSessionIdentity = SessionIdentity(
    serverUrl = LocalSessionAccount.serverUrl,
    origin = LocalSessionAccount.serverUrl,
    userId = LocalSessionAccount.userId,
    email = "",
    deviceLabel = "本机",
)

sealed interface SessionState {
    /** 启动后尚未完成令牌读取 + `/auth/me` 校验。 */
    data object Initializing : SessionState

    data object SignedOut : SessionState

    /** [degraded] 为 true 表示本次启动还没能通过 `/auth/me`（离线或服务端暂不可用），
     *  令牌仍在本地，界面应展示缓存数据并标明未校验。 */
    data class Active(val identity: SessionIdentity, val degraded: Boolean) : SessionState

    data class Expired(val code: String?) : SessionState

    /** 未登录、无服务端连接的本机任务空间：只读写独立 Room 库，不产生 outbox 与同步请求。 */
    data class Local(val identity: SessionIdentity) : SessionState
}

class SessionExpiredException(val code: String?) : Exception(code ?: "auth.session_expired")

class SessionRequiredException : Exception("auth.required")

/**
 * 会话状态机：
 * - 令牌只存在 [TokenStore]（Android 上是 Keystore 加密）；
 * - 访问令牌临近过期先刷新，401 时强制刷新后仅重试一次；
 * - 刷新失败按 `auth.*` 错误码判定会话失效，网络错误不清理本地会话；
 * - 重启恢复时先信任本地令牌并置 `degraded=true`，`/auth/me` 成功后再转为正常。
 */
class SessionManager(
    private val tokenStore: TokenStore,
    private val deviceIdentity: DeviceIdentity,
    private val apiFactory: (ServerConfiguration) -> MosaicApi,
    private val clock: () -> Long = System::currentTimeMillis,
    /** 服务端会话接管成功后回调；用于清除持久化的本机模式标记（登录/注册/配对共用 adopt）。 */
    private val onServerSessionAdopted: () -> Unit = {},
) {
    private data class ActiveSession(
        val config: ServerConfiguration,
        val api: MosaicApi,
        val tokens: StoredSession,
        val generation: Any = Any(),
    ) {
        val account: SessionAccount get() = SessionAccount(config.baseUrl, tokens.userId)
    }

    private val authMutex = Mutex()

    @Volatile
    private var active: ActiveSession? = null

    private val _state = MutableStateFlow<SessionState>(SessionState.Initializing)
    val state: StateFlow<SessionState> = _state.asStateFlow()

    val identity: SessionIdentity?
        get() = active?.let { identityOf(it.config, it.tokens) }
            ?: (_state.value as? SessionState.Local)?.identity

    val serverConfiguration: ServerConfiguration?
        get() = active?.config

    /**
     * 从持久化令牌恢复。传入的地址来自设置页保存的“上次服务器”；
     * 为空表示用户从未连接过，不做任何网络请求。
     */
    suspend fun restore(lastServerUrl: String?) {
        val config = ServerAddress.normalize(lastServerUrl)
        if (config == null) {
            _state.value = SessionState.SignedOut
            return
        }

        val stored = try {
            tokenStore.load(config.baseUrl)
        } catch (e: TokenStoreException) {
            _state.value = SessionState.Expired("store.unavailable")
            return
        }
        if (stored == null) {
            _state.value = SessionState.SignedOut
            return
        }

        if (stored.userId.isBlank()) {
            clearTokens()
            _state.value = SessionState.Expired("auth.invalid_session")
            return
        }
        val session = ActiveSession(config, apiFactory(config), stored)
        authMutex.withLock {
            if (active != null) return
            active = session
            _state.value = SessionState.Active(identityOf(config, stored), degraded = true)
        }

        try {
            val current = refreshIfNeeded(session)
            val me = current.api.me(current.tokens.accessToken)
            authMutex.withLock {
                val latest = active?.takeIf { it.generation === session.generation } ?: return
                if (me.userId.isNotBlank() && me.userId != latest.tokens.userId) {
                    expireSession("auth.invalid_session")
                    return
                }
                val updated = latest.tokens.copy(email = me.email.ifBlank { latest.tokens.email })
                tokenStore.save(updated)
                active = latest.copy(tokens = updated)
                _state.value = SessionState.Active(identityOf(config, updated), degraded = false)
            }
        } catch (e: SessionRequiredException) {
            // 校验过程中会话已经结束。
        } catch (e: SessionExpiredException) {
            // refreshIfNeeded 已结束当前会话。
        } catch (e: ApiException) {
            if (e.isAuthFailure) expireIfCurrent(session, e.code)
        } catch (e: IOException) {
            // 离线恢复：保留 degraded 状态，任务列表继续读 Room。
        } catch (e: TokenStoreException) {
            expireIfCurrent(session, "store.unavailable")
        }
    }

    /** 登录、注册或配对成功后接管会话。保存失败会抛出 [TokenStoreException]，不静默降级。 */
    suspend fun adopt(config: ServerConfiguration, session: SessionDto) = authMutex.withLock {
        val stored = storedFrom(config, session, clock())
        tokenStore.save(stored)
        active = ActiveSession(config, apiFactory(config), stored)
        _state.value = SessionState.Active(identityOf(config, stored), degraded = false)
        onServerSessionAdopted()
    }

    /**
     * 进入本机模式：不读令牌、不访问网络，也不启动同步。仅从登录页（未登录/会话过期）进入；
     * 已保存的服务端令牌保持原样，退出离线模式后仍走既有恢复流程。
     */
    suspend fun enterLocalMode() = authMutex.withLock {
        active = null
        _state.value = SessionState.Local(LocalSessionIdentity)
    }

    /**
     * 退出本机模式回到登录页。本机 Room 库与已下载附件目录保留在磁盘上，
     * 再次进入本机模式仍能看到原任务；不清理令牌，也不发起任何请求。
     */
    suspend fun exitLocalMode() = authMutex.withLock {
        if (_state.value is SessionState.Local) {
            _state.value = SessionState.SignedOut
        }
    }

    suspend fun signOut(account: SessionAccount) {
        val session = active?.takeIf { it.account == account } ?: return
        try {
            session.api.logout(session.tokens.accessToken, session.tokens.refreshToken)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            // 服务端不可达时也允许退出本地会话。
        }
        authMutex.withLock {
            if (active?.generation !== session.generation) return
            clearTokens()
            _state.value = SessionState.SignedOut
        }
    }

    suspend fun me(account: SessionAccount): AccountDto = withApi(account) { api, token -> api.me(token) }

    /** 一次请求及其 401 重试只能使用开始时的会话。 */
    suspend fun <T> withApi(account: SessionAccount, block: suspend (MosaicApi, String) -> T): T {
        val start = active?.takeIf { it.account == account } ?: throw SessionRequiredException()
        val session = refreshIfNeeded(start)
        val result = try {
            block(session.api, session.tokens.accessToken)
        } catch (e: ApiException) {
            if (!e.isUnauthorized) throw e
            val retried = refreshIfNeeded(start, retryToken = session.tokens.accessToken)
            block(retried.api, retried.tokens.accessToken)
        }
        authMutex.withLock {
            val latest = active?.takeIf { it.generation === start.generation } ?: throw SessionRequiredException()
            if ((_state.value as? SessionState.Active)?.degraded == true) {
                _state.value = SessionState.Active(identityOf(latest.config, latest.tokens), degraded = false)
            }
        }
        return result
    }

    private suspend fun refreshIfNeeded(start: ActiveSession, retryToken: String? = null): ActiveSession =
        authMutex.withLock {
            val session = active?.takeIf { it.generation === start.generation } ?: throw SessionRequiredException()
            val now = clock()
            val fresh = session.tokens.accessExpiresAtEpochMs - now > FRESH_MARGIN_MS
            if (if (retryToken == null) fresh else session.tokens.accessToken != retryToken) {
                return@withLock session
            }
            if (session.tokens.refreshExpiresAtEpochMs in 1..now) {
                expireSession("auth.refresh_expired")
                throw SessionExpiredException("auth.refresh_expired")
            }

            val stored = try {
                val refreshed = session.api.refresh(session.tokens.refreshToken)
                storedFrom(session.config, refreshed, now, fallback = session.tokens).also {
                    if (it.userId != session.tokens.userId) throw SessionExpiredException("auth.invalid_session")
                }
            } catch (e: ApiException) {
                if (e.isAuthFailure) {
                    expireSession(e.code)
                    throw SessionExpiredException(e.code)
                }
                throw e
            } catch (e: SessionExpiredException) {
                expireSession(e.code)
                throw e
            }

            tokenStore.save(stored)
            session.copy(tokens = stored).also { active = it }
        }

    private suspend fun expireIfCurrent(session: ActiveSession, code: String?) = authMutex.withLock {
        if (active?.generation === session.generation) expireSession(code)
    }

    private fun expireSession(code: String?) {
        clearTokens()
        _state.value = SessionState.Expired(code)
    }

    private fun clearTokens() {
        active = null
        runCatching { tokenStore.clear() }
    }

    private fun storedFrom(
        config: ServerConfiguration,
        dto: SessionDto,
        now: Long,
        fallback: StoredSession? = null,
    ): StoredSession {
        val userId = dto.user?.id.orEmpty().ifBlank { dto.account?.userId.orEmpty() }
            .ifBlank { fallback?.userId.orEmpty() }
        if (userId.isBlank() || dto.accessToken.isBlank() || dto.refreshToken.isBlank()) {
            throw SessionExpiredException("auth.invalid_session")
        }
        val accessExpires = IsoTime.parseMillis(dto.accessTokenExpiresAt)
            ?: (now + (dto.expiresIn.coerceAtLeast(60) * 1_000))
        val refreshExpires = IsoTime.parseMillis(dto.refreshTokenExpiresAt)
            ?: (now + DEFAULT_REFRESH_WINDOW_MS)
        return StoredSession(
            serverUrl = config.baseUrl,
            accessToken = dto.accessToken,
            refreshToken = dto.refreshToken,
            accessExpiresAtEpochMs = accessExpires,
            refreshExpiresAtEpochMs = refreshExpires,
            userId = userId,
            email = dto.user?.email.orEmpty().ifBlank { dto.account?.email.orEmpty() }
                .ifBlank { fallback?.email.orEmpty() },
        )
    }

    private fun identityOf(config: ServerConfiguration, session: StoredSession): SessionIdentity =
        SessionIdentity(
            serverUrl = config.baseUrl,
            origin = config.origin,
            userId = session.userId,
            email = session.email,
            deviceLabel = deviceIdentity.deviceLabel,
        )

    companion object {
        private const val FRESH_MARGIN_MS = 60_000L
        private const val DEFAULT_REFRESH_WINDOW_MS = 30L * 24 * 60 * 60 * 1_000
    }
}
