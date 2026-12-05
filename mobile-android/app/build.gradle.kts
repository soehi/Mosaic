import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
}

// 配对 App Link 的主机名。发布时用 -Pmosaic.pairingHost=实际域名 覆盖；
// AndroidManifest 的 autoVerify 与服务器 /.well-known/assetlinks.json 必须一致。
val pairingHost: String = (project.findProperty("mosaic.pairingHost") as String?)
    ?.trim()
    ?.takeIf { it.isNotEmpty() }
    ?: "mosaic.example.com"

// 服务器地址建议值：默认留空，登录页只把它作为占位提示，绝不自动连接。
val suggestedServer: String = (project.findProperty("mosaic.suggestedServer") as String?)
    ?.trim()
    ?.takeIf { it.isNotEmpty() }
    ?: ""

android {
    namespace = "app.mosaic.tasks"
    compileSdk = 37
    compileSdkMinor = 1

    defaultConfig {
        applicationId = "app.mosaic.tasks"
        minSdk = 26
        targetSdk = 36
        versionCode = 1
        versionName = "0.1.0"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"

        manifestPlaceholders["pairingHost"] = pairingHost
        buildConfigField("String", "PAIRING_HOST", "\"$pairingHost\"")
        buildConfigField("String", "SUGGESTED_SERVER", "\"$suggestedServer\"")
    }

    buildFeatures {
        compose = true
        buildConfig = true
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
