import java.util.Properties
import java.io.FileInputStream

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

val keystoreProperties = Properties().apply {
    val f = rootProject.file("keystore.properties")
    if (f.exists()) load(FileInputStream(f))
}
val signingFields = listOf("storeFile", "storePassword", "keyAlias", "keyPassword")
val hasReleaseSigning = signingFields.all { !keystoreProperties.getProperty(it).isNullOrBlank() }
    && rootProject.file(keystoreProperties.getProperty("storeFile")).isFile

gradle.taskGraph.whenReady {
    if (!hasReleaseSigning && allTasks.any { it.project == project && it.name in listOf("packageRelease", "signReleaseBundle") }) {
        throw GradleException("Release 签名配置缺失：请提供 keystore.properties（storeFile、storePassword、keyAlias、keyPassword）和有效的 keystore 文件。Debug 构建无需这些文件。")
    }
}

val kernelNdkVersion = "28.2.13676358"
android {
    ndkVersion = kernelNdkVersion
    namespace = "com.harness.portable"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.harness.portable"
        minSdk = 24
        targetSdk = 36
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        versionCode = 44
        versionName = rootProject.file("VERSION").takeIf { it.exists() }?.readText()?.trim() ?: "2.5.0"
    }

    signingConfigs {
        if (hasReleaseSigning) create("release") {
            storeFile = rootProject.file(keystoreProperties["storeFile"] as String)
            storePassword = keystoreProperties["storePassword"] as String
            keyAlias = keystoreProperties["keyAlias"] as String
            keyPassword = keystoreProperties["keyPassword"] as String
        }
    }

    buildTypes {
        release {
            signingConfig = if (hasReleaseSigning) signingConfigs.getByName("release") else null
            isMinifyEnabled = false
            isShrinkResources = false
            isDebuggable = false
        }
    }

    buildFeatures {
        compose = true
    }
    packaging.resources.excludes += "META-INF/versions/**/OSGI-INF/MANIFEST.MF"
    sourceSets.getByName("main").java.srcDir("src/uiCompose/java")
    sourceSets.getByName("main").assets.srcDir(rootProject.file("shared"))
    sourceSets.getByName("test").resources.srcDir(rootProject.file("spec/fixtures"))
    sourceSets.getByName("androidTest").assets.srcDir(rootProject.file("spec/fixtures"))

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_11
        targetCompatibility = JavaVersion.VERSION_11
    }

    kotlinOptions {
        jvmTarget = "11"
    }
}

// Package one kernel per supported ABI. build/ holds only the finished JNI
// libraries; Cargo intermediates never enter the APK.
val kernelAbis = mapOf(
    "arm64-v8a" to ("aarch64-linux-android" to "aarch64-linux-android"),
    "armeabi-v7a" to ("armv7-linux-androideabi" to "armv7a-linux-androideabi"),
    "x86" to ("i686-linux-android" to "i686-linux-android"),
    "x86_64" to ("x86_64-linux-android" to "x86_64-linux-android")
)
val kernelJni = layout.buildDirectory.dir("generated/kernel/jniLibs")
val ndkDirectory = androidComponents.sdkComponents.sdkDirectory.map { it.dir("ndk/$kernelNdkVersion") }
val kernelDir = rootProject.file("kernel")
val kernelTasks = kernelAbis.map { (abi, triples) ->
    val (target, clangTarget) = triples
    tasks.register<Exec>("buildKernel" + abi.replace("-", "").replace("_", "")) {
        inputs.files(fileTree(kernelDir) { include("Cargo.*", "src/**") })
        inputs.property("ndkVersion", kernelNdkVersion)
        val library = kernelJni.map { it.file("$abi/libharness_kernel.so") }
        outputs.file(library)
        val buildDir = layout.buildDirectory.dir("rust")
        workingDir(kernelDir)
        commandLine("cargo", "build", "--locked", "--lib", "--release", "--target", target, "--target-dir", buildDir.get().asFile)
        doFirst {
            val windows = System.getProperty("os.name").startsWith("Windows")
            val host = if (windows) "windows-x86_64" else if (System.getProperty("os.name").startsWith("Mac")) "darwin-x86_64" else "linux-x86_64"
            val compiler = ndkDirectory.get().asFile.resolve("toolchains/llvm/prebuilt/$host/bin/" + clangTarget + "24-clang" + if (windows) ".cmd" else "")
            environment("CARGO_TARGET_" + target.uppercase().replace('-', '_') + "_LINKER", compiler.absolutePath)
        }
        doLast {
            val dest = library.get().asFile
            dest.parentFile.mkdirs()
            buildDir.get().asFile.resolve("$target/release/libharness_kernel.so").copyTo(dest, overwrite = true)
        }
    }
}
android.sourceSets.getByName("main").jniLibs.srcDir(kernelJni)
tasks.named("preBuild").configure { dependsOn(kernelTasks) }

dependencies {
    implementation(project(":android-ui-api"))
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
    testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation(platform("androidx.compose:compose-bom:2024.12.01"))
    androidTestImplementation("androidx.compose.ui:ui-test-junit4")
    androidTestImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.activity:activity-compose:1.9.3")
    implementation(platform("androidx.compose:compose-bom:2024.12.01"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")
    implementation("androidx.compose.ui:ui-tooling-preview")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")
    // Actively maintained JSch fork: modern OpenSSH kex + signature algorithms
    implementation("com.github.mwiede:jsch:0.2.21")
}


val prepareLicenseAssets by tasks.registering(Copy::class) {
    from(rootProject.file("LICENSE"), rootProject.file("NOTICE"))
    into(layout.buildDirectory.dir("generated/licenseAssets/licenses"))
}
android.sourceSets.getByName("main").assets.srcDir(layout.buildDirectory.dir("generated/licenseAssets"))
tasks.named("preBuild").configure { dependsOn(prepareLicenseAssets) }
