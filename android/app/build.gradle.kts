import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
    id("org.jetbrains.kotlin.plugin.serialization")
}

// The app's package id lives here only (rename = change this line). Kotlin sources keep their own package.
val appId = "com.saiteja.webcamlink"

// Product version, shared with the Windows release (docs/ANDROID-RELEASE.md). versionCode = MAJOR*10000 + MINOR*100 + PATCH.
// ponytail: each part must stay below 100; widen the multipliers before that happens.
val appVersion = "0.2.1"
val appVersionCode = appVersion.split(".").map(String::toInt).let { (major, minor, patch) -> major * 10000 + minor * 100 + patch }

// Release signing: environment variables first, else android/keystore.properties (gitignored). Never debug-signed.
val keystoreProps = Properties().apply {
    rootProject.file("keystore.properties").takeIf { it.exists() }?.inputStream()?.use { load(it) }
}
fun signingValue(name: String): String? = providers.environmentVariable(name).orNull ?: keystoreProps.getProperty(name)
val signingNames = listOf("WEBCAMLINK_KEYSTORE", "WEBCAMLINK_KEYSTORE_PASSWORD", "WEBCAMLINK_KEY_ALIAS", "WEBCAMLINK_KEY_PASSWORD")
val missingSigning = signingNames.filter { signingValue(it).isNullOrBlank() }

android {
    namespace = "com.saiteja.webcamlink"
    compileSdk = 36

    defaultConfig {
        applicationId = appId
        minSdk = 29
        targetSdk = 36
        versionCode = appVersionCode
        versionName = appVersion
    }

    signingConfigs {
        create("release") {
            if (missingSigning.isEmpty()) {
                storeFile = file(signingValue("WEBCAMLINK_KEYSTORE")!!)
                storePassword = signingValue("WEBCAMLINK_KEYSTORE_PASSWORD")
                keyAlias = signingValue("WEBCAMLINK_KEY_ALIAS")
                keyPassword = signingValue("WEBCAMLINK_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.getByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    testOptions {
        unitTests.all {
            // Shared crypto/framing vectors, also checked by the iOS and Windows suites.
            it.systemProperty("vectors", rootProject.file("../protocol/test-vectors.json").absolutePath)
        }
        // Lets plain JVM tests call into Android classes (CamServiceTest) without Robolectric.
        unitTests.isReturnDefaultValues = true
    }
}

androidComponents {
    onVariants(selector().withBuildType("release")) { variant ->
        // ponytail: internal AGP class (no public API for the file name); breaks only on an AGP that drops it.
        variant.outputs.forEach { (it as com.android.build.api.variant.impl.VariantOutputImpl).outputFileName.set("WebcamLink-$appVersion.apk") }
    }
}

// Without the release key, fail early (AGP's own check runs here too, with a vaguer message) instead of producing an
// unsigned or debug-signed APK. test and lint for release still work without it.
tasks.matching { it.name == "validateSigningRelease" }.configureEach {
    val missing = missingSigning
    doFirst {
        if (missing.isNotEmpty()) throw GradleException(
            "Release signing is not configured. Missing: ${missing.joinToString()}. Set them as environment variables " +
                "or in android/keystore.properties (see docs/ANDROID-RELEASE.md). Release builds are never debug-signed."
        )
    }
}

dependencies {
    implementation(platform("androidx.compose:compose-bom:2026.06.01"))
    implementation("androidx.core:core-ktx:1.17.0")
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core:1.7.8")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.9.0")

    testImplementation("junit:junit:4.13.2")
}
