package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.config.ServerConfiguration

/**
 * 进程内复用一个 HttpClient，按服务器地址构造 API 门面。
 * app 模块只依赖本类与 [MosaicApi]，不直接接触 Ktor 类型。
 */
class MosaicApiFactory {
    private val client = HttpClientFactory.create()

    fun create(config: ServerConfiguration): MosaicApi = MosaicApi(client, config)
}
