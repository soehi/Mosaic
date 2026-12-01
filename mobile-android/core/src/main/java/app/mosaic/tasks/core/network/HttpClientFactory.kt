package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.wire.WireJson
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import io.ktor.client.plugins.HttpTimeout
import io.ktor.client.plugins.contentnegotiation.ContentNegotiation
import io.ktor.client.plugins.defaultRequest
import io.ktor.http.ContentType
import io.ktor.http.contentType
import io.ktor.serialization.kotlinx.json.json

object HttpClientFactory {
    /**
     * 单一 HttpClient：OkHttp 引擎、JSON 协商、超时与不跟随重定向。
     * 不安装 `HttpRequestRetry`，重试由同步引擎按语义显式执行（快照/续拉是幂等的）。
     */
    fun create(): HttpClient = HttpClient(OkHttp) {
        engine {
            config {
                followRedirects(false)
                retryOnConnectionFailure(true)
                // 默认只信任系统 CA；不做任何证书覆盖。
            }
        }
        followRedirects = false
        expectSuccess = false

        install(ContentNegotiation) {
            json(WireJson.json)
        }

        install(HttpTimeout) {
            requestTimeoutMillis = 30_000
            connectTimeoutMillis = 15_000
            socketTimeoutMillis = 30_000
        }

        defaultRequest {
            contentType(ContentType.Application.Json)
        }
    }
}
