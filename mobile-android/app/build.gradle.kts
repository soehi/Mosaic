import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
}

// 配对 App Link 的主机名。优先级：-Pmosaic.pairingHost > MOSAIC_PAIRING_HOST > 正式域名。
// AndroidManifest 的 autoVerify 与服务器 /.well-known/assetlinks.json 必须一致；
// 正式域名为 mosaic.bansonic.top，发布包不得回落到示例域名。
val pairingHost: String = (project.findProperty("mosaic.pairingHost") as String?)
    ?.trim()
    ?.takeIf { it.isNotEmpty() }
    ?: System.getenv("MOSAIC_PAIRING_HOST")?.trim()?.takeIf { it.isNotEmpty() }
    ?: "mosaic.bansonic.top"

// 服务器地址建议值：默认留空，登录页只把它作为占位提示，绝不自动连接。
val suggestedServer: String = (project.findProperty("mosaic.suggestedServer") as String?)
    ?.trim()
    ?.takeIf { it.isNotEmpty() }
    ?: ""

// 正式版签名一律从环境变量读取，Keystore 与口令不进入仓库。
// PKCS12 库的私钥口令与库口令相同，因此 MOSAIC_KEY_PASS 通常与 MOSAIC_KEYSTORE_PASS 同值。
// 任一变量缺失时不配置签名，并在 release 打包任务前明确失败，避免产出未签名 APK 被误当作正式包。
val releaseSigningEnvNames = listOf(
    "MOSAIC_KEYSTORE",
    "MOSAIC_KEY_ALIAS",
    "MOSAIC_KEYSTORE_PASS",
    "MOSAIC_KEY_PASS",
)
val releaseSigningEnv: Map<String, String?> =
    releaseSigningEnvNames.associateWith { System.getenv(it)?.takeIf { value -> value.isNotBlank() } }
val missingReleaseSigningEnv: List<String> =
    releaseSigningEnv.filterValues { it == null }.keys.toList()

android {
    namespace = "app.mosaic.tasks"
    compileSdk = 37
    compileSdkMinor = 1

    defaultConfig {
        applicationId = "app.mosaic.tasks"
        minSdk = 26
        targetSdk = 36
        versionCode = 32
        versionName = "0.5.4"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"

        manifestPlaceholders["pairingHost"] = pairingHost
        buildConfigField("String", "PAIRING_HOST", "\"$pairingHost\"")
        buildConfigField("String", "SUGGESTED_SERVER", "\"$suggestedServer\"")
        // 内置正式服务器：「默认服务器」选项直接使用它，登录/配对界面不显示该域名。
        buildConfigField("String", "DEFAULT_SERVER_URL", "\"https://$pairingHost/\"")
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    signingConfigs {
        // 只有四个环境变量齐全时才创建正式签名；缺失由下方打包任务校验明确报错。
        if (missingReleaseSigningEnv.isEmpty()) {
            create("release") {
                storeFile = file(releaseSigningEnv.getValue("MOSAIC_KEYSTORE")!!)
                storePassword = releaseSigningEnv.getValue("MOSAIC_KEYSTORE_PASS")
                keyAlias = releaseSigningEnv.getValue("MOSAIC_KEY_ALIAS")
                keyPassword = releaseSigningEnv.getValue("MOSAIC_KEY_PASS")
                // 与 0.3.17 一致提供 v2/v3 签名；minSdk 26 不需要 v1。
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }

    buildTypes {
        // 正式 .NET Android 客户端（0.3.17）同样使用 app.mosaic.tasks 且签名不同。
        // Debug 必须带后缀，否则安装会要求卸载正式版，连带删除桌面小组件与本地数据。
        // Release 仍保持 app.mosaic.tasks，作为 M5 同证书升级的包名。
        debug {
            applicationIdSuffix = ".debug"
            versionNameSuffix = "-debug"
        }
        release {
            isMinifyEnabled = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.findByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    packaging {
        resources.excludes += setOf("/META-INF/{AL2.0,LGPL2.1}", "META-INF/INDEX.LIST")
    }

    testOptions {
        unitTests.isReturnDefaultValues = true
    }
}

// 构建 release 变体却缺少签名环境变量时直接失败，而不是产出 app-release-unsigned.apk。
tasks.configureEach {
    if (name == "packageRelease" && missingReleaseSigningEnv.isNotEmpty()) {
        doFirst {
            throw GradleException(
                "Release 构建缺少签名环境变量: ${missingReleaseSigningEnv.joinToString(", ")}。" +
                    "请先设置 MOSAIC_KEYSTORE / MOSAIC_KEY_ALIAS / MOSAIC_KEYSTORE_PASS / MOSAIC_KEY_PASS，" +
                    "再执行 :app:assembleRelease。",
            )
        }
    }
}

dependencies {
    implementation(project(":core"))
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.viewmodel.compose)

    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.ui.graphics)
    implementation(libs.compose.ui.tooling.preview)
    implementation(libs.compose.foundation)
    implementation(libs.compose.animation)
    implementation(libs.compose.material3)
    implementation(libs.compose.material.icons.extended)

    // 周期同步：WorkManager 唯一周期任务，与前台同步共用 SyncRunner。
    implementation(libs.androidx.work.runtime)

    implementation(libs.androidx.camera.camera2)
    implementation(libs.androidx.camera.lifecycle)
    implementation(libs.androidx.camera.view)
    implementation(libs.zxing.core)

    debugImplementation(libs.compose.ui.tooling)
    debugImplementation(libs.compose.ui.test.manifest)

    androidTestImplementation(platform(libs.compose.bom))
    androidTestImplementation(libs.compose.ui.test.junit4)
    androidTestImplementation(libs.androidx.test.ext.junit)
    androidTestImplementation(libs.androidx.test.runner)
    androidTestImplementation(libs.zxing.core)
    // 冲突/快照回归测试直接构造 v2 payload 与 409 details。
    androidTestImplementation(libs.kotlinx.serialization.json)
    // 实时同步传输的黑盒验收直接用 OkHttp 的 WebSocket（版本与 core 经 ktor 引入的一致）。
    androidTestImplementation(libs.okhttp)
    // 离线缓存只有 okio 3.16.2；声明它把 okhttp 传递要求的 3.16.1 提升到已缓存版本。
    androidTestImplementation(libs.okio)

    testImplementation(libs.junit)
    testImplementation(libs.kotlinx.coroutines.test)
}
