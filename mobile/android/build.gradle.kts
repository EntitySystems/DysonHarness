// Top-level build file: plugin versions only (see gradle/libs.versions.toml).
// AGP 9 has built-in Kotlin, so org.jetbrains.kotlin.android is intentionally NOT declared.
plugins {
    alias(libs.plugins.android.application) apply false
    alias(libs.plugins.kotlin.compose) apply false
    alias(libs.plugins.kotlin.serialization) apply false
}
