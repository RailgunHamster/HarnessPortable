package com.harness.portable

import android.content.Context

internal object PlatformUi {
    init { System.loadLibrary("harness_kernel") }

    private external fun resolve(profile: ByteArray): String

    fun create(context: Context): AndroidUiPlugin {
        val profile = context.assets.open("ui-plugins.json").use { it.readBytes() }
        return create(profile, context.classLoader)
    }

    fun create(profile: ByteArray, loader: ClassLoader): AndroidUiPlugin {
        val type = loader.loadClass(resolve(profile)).asSubclass(AndroidUiPlugin::class.java)
        return type.getConstructor().newInstance()
    }
}
