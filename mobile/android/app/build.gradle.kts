import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    // AGP 9 has built-in Kotlin: do NOT apply org.jetbrains.kotlin.android (it fails the build).
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
}

val versionProps = Properties().apply {
    rootProject.file("version.properties").inputStream().use { load(it) }
}

android {
    namespace = "com.entitysystems.dyson.remote"
    // Compose 1.13 (BOM 2026.11.01) requires compiling against API 37.1 or later (minor SDK version).
    compileSdk {
        version = release(37) { minorApiLevel = 1 }
    }

    defaultConfig {
        applicationId = "com.entitysystems.dyson.remote"
        minSdk = 29
        // Do not raise targetSdk before slice A10: 37 turns on Local Network Protection, which blocks
        // NSD and every LAN TCP connection unless ACCESS_LOCAL_NETWORK is declared and granted.
        targetSdk = 36
        versionCode = System.getenv("GITHUB_RUN_NUMBER")?.toIntOrNull() ?: 1
        versionName = versionProps.getProperty("versionName")
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"

        // Contract major version this build speaks (docs/remote/README.md, C14) and the default desktop port (C16).
        buildConfigField("int", "API_MAJOR", "1")
        buildConfigField("int", "DEFAULT_PORT", "47100")
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            // Signed with the debug key until real release signing lands (plan follow-up S1).
            signingConfig = signingConfigs.getByName("debug")
        }
    }

    // Shared contract fixtures and strings are JVM test resources: tests load them from the classpath,
    // e.g. javaClass.classLoader.getResourceAsStream("v1/strings.json") or ".../v1/<fixture>.json".
    // Both folders use a v1/ subfolder, so they merge into one classpath "v1/" directory.
    sourceSets.getByName("test").resources.directories.addAll(listOf("../../contract-fixtures", "../../strings"))

    testOptions {
        unitTests.isIncludeAndroidResources = true // Robolectric
    }

    lint {
        abortOnError = true
        // "A newer version is available" checks must not turn CI red on every upstream release.
        disable += setOf("GradleDependency", "AndroidGradlePluginVersion", "NewerVersionAvailable", "OldTargetApi")
    }
}

dependencies {
    implementation(platform(libs.androidx.compose.bom))
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.compose.ui)
    implementation(libs.androidx.compose.ui.tooling.preview)
    implementation(libs.androidx.compose.material3)
    implementation(libs.androidx.compose.material.icons.core)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(libs.androidx.lifecycle.viewmodel.navigation3)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.process)
    implementation(libs.androidx.navigation3.runtime)
    implementation(libs.androidx.navigation3.ui)
    implementation(libs.androidx.datastore)
    implementation(libs.kotlinx.serialization.json)
    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.kotlinx.coroutines.rx3)
    implementation(libs.okhttp)
    implementation(libs.okhttp.logging)
    implementation(libs.signalr)
    implementation(libs.gson)
    implementation(libs.markdown.m3)

    debugImplementation(libs.androidx.compose.ui.tooling)
    debugImplementation(libs.androidx.compose.ui.test.manifest)

    testImplementation(libs.junit)
    testImplementation(libs.robolectric)
    testImplementation(libs.androidx.test.ext.junit)
    testImplementation(platform(libs.androidx.compose.bom))
    testImplementation(libs.androidx.compose.ui.test.junit4)
    testImplementation(libs.kotlinx.coroutines.test)
    testImplementation(libs.turbine)
    testImplementation(libs.okhttp.tls)
    testImplementation(libs.okhttp.mockwebserver3)

    androidTestImplementation(platform(libs.androidx.compose.bom))
    androidTestImplementation(libs.androidx.compose.ui.test.junit4)
    androidTestImplementation(libs.androidx.test.ext.junit)
}
