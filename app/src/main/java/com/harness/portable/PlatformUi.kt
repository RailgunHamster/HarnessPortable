package com.harness.portable

import android.content.Context

internal object PlatformUi {
    init { System.loadLibrary("harness_kernel") }

    private external fun resolve(profile: ByteArray): String
    external fun catalog(profile: ByteArray): String

    private fun manifest(context: Context) = context.assets.open("ui-plugins.json").use { it.readBytes() }

    fun codePlugins(context: Context) = org.json.JSONArray(catalog(manifest(context)))

    fun create(context: Context): AndroidUiPlugin {
        return create(manifest(context), context.classLoader)
    }

    fun create(profile: ByteArray, loader: ClassLoader): AndroidUiPlugin {
        val type = loader.loadClass(resolve(profile)).asSubclass(AndroidUiPlugin::class.java)
        return type.getConstructor().newInstance()
    }
}
