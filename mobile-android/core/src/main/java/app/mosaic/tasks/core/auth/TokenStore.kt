package app.mosaic.tasks.core.auth

import kotlinx.serialization.Serializable

/** 持久化会话。`serverUrl` 是规范化后的 baseUrl（含路径前缀，末尾带 `/`）。 */
@Serializable
data class StoredSession(
    val serverUrl: String,
    val accessToken: String,
    val refreshToken: String,
    val accessExpiresAtEpochMs: Long,
    val refreshExpiresAtEpochMs: Long,
    val userId: String,
    val email: String,
)

class TokenStoreException(message: String, cause: Throwable? = null) : Exception(message, cause)

interface TokenStore {
    fun load(serverUrl: String): StoredSession?
    fun save(session: StoredSession)
    fun clear()
}

/** 单元测试与预览用。 */
class InMemoryTokenStore : TokenStore {
    @Volatile
    private var session: StoredSession? = null

    override fun load(serverUrl: String): StoredSession? =
        session?.takeIf { it.serverUrl == serverUrl }

    override fun save(session: StoredSession) {
        this.session = session
    }

    override fun clear() {
        session = null
    }
}
