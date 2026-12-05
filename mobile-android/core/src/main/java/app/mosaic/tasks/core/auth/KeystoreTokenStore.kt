package app.mosaic.tasks.core.auth

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import android.util.Log
import app.mosaic.tasks.core.wire.WireJson
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * 令牌存储：AES-256/GCM 密钥由 Android Keystore 保管，密文与 IV 写入私有
 * SharedPreferences。密钥不可导出；Keystore 被清除或失效时按“无法恢复会话”处理，
 * 绝不回退到明文存储。
 */
class KeystoreTokenStore(context: Context) : TokenStore {
    private val prefs = context.applicationContext
        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    override fun load(serverUrl: String): StoredSession? = synchronized(lock) {
        val blob = prefs.getString(KEY_SESSION, null) ?: return null
        val json = try {
            decrypt(blob)
        } catch (e: Exception) {
            throw TokenStoreException("无法解密会话令牌。", e)
        }
        val stored = runCatching { WireJson.json.decodeFromString<StoredSession>(json) }
            .getOrElse { throw TokenStoreException("会话令牌格式无效。", it) }
        stored.takeIf { it.serverUrl == serverUrl }
    }

    override fun save(session: StoredSession) = synchronized(lock) {
        val json = WireJson.json.encodeToString(StoredSession.serializer(), session)
        val blob = try {
            encrypt(json)
        } catch (e: Exception) {
            throw TokenStoreException("无法加密会话令牌。", e)
        }
        prefs.edit().putString(KEY_SESSION, blob).apply()
    }

    override fun clear() = synchronized(lock) {
        prefs.edit().remove(KEY_SESSION).apply()
    }

    // -----------------------------------------------------------------------

    private fun encrypt(plain: String): String {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, secretKey())
        val ciphertext = cipher.doFinal(plain.toByteArray(Charsets.UTF_8))
        return Base64.encodeToString(cipher.iv, Base64.NO_WRAP) + "." +
            Base64.encodeToString(ciphertext, Base64.NO_WRAP)
    }

    private fun decrypt(blob: String): String {
        val separator = blob.indexOf('.')
        require(separator > 0) { "缺少 IV 分隔符" }
        val iv = Base64.decode(blob.substring(0, separator), Base64.NO_WRAP)
        val ciphertext = Base64.decode(blob.substring(separator + 1), Base64.NO_WRAP)
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.DECRYPT_MODE, secretKey(), GCMParameterSpec(128, iv))
        return String(cipher.doFinal(ciphertext), Charsets.UTF_8)
    }

    private fun secretKey(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }

        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    companion object {
        private const val PREFS_NAME = "mosaic.session.v1"
        private const val KEY_SESSION = "session"
        private const val KEY_ALIAS = "mosaic.session.v1"
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private val lock = Any()
    }
}
