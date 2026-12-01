plugins {
    // AGP 9 起内置 Kotlin 支持，不再单独应用 org.jetbrains.kotlin.android。
    alias(libs.plugins.android.application) apply false
    alias(libs.plugins.android.library) apply false
    alias(libs.plugins.kotlin.compose) apply false
    alias(libs.plugins.kotlin.serialization) apply false
    alias(libs.plugins.ksp) apply false
}
