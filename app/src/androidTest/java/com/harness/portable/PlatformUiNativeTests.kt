package com.harness.portable

import android.app.Activity
import android.os.Bundle
import android.view.View
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.json.JSONObject
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

class ViewFixturePlugin : AndroidUiPlugin {
    var view: View? = null
    override fun attach(activity: Activity, savedState: Bundle?) {
        view = View(activity).also { activity.setContentView(it) }
    }
    override fun detach() { view = null }
}

@RunWith(AndroidJUnit4::class)
class PlatformUiNativeTests {
    @Test fun profileCanChooseAPlatformViewProvider() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        check(context.packageName.endsWith(".syncqa"))
        val profile = context.assets.open("ui-plugins.json").bufferedReader().use { JSONObject(it.readText()) }
        profile.getJSONArray("plugins").put(JSONObject().apply {
            put("id", "qa.view")
            put("platform", "android")
            put("service", "ui")
            put("abi", 1)
            put("entry", ViewFixturePlugin::class.java.name)
        })
        profile.getJSONObject("profiles").getJSONObject("android").put("ui", "qa.view")
        val plugin = PlatformUi.create(profile.toString().toByteArray(), instrumentation.context.classLoader) as ViewFixturePlugin
        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                plugin.attach(activity, null)
                assertSame(activity.window.decorView, plugin.view?.rootView)
                plugin.detach()
                assertTrue(plugin.view == null)
            }
        }
    }
}
