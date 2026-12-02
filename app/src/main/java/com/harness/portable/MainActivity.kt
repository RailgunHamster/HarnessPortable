package com.harness.portable

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.enableEdgeToEdge
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.harness.portable.automation.AndroidAutomation

class MainActivity : ComponentActivity(), AndroidUiPresentation {
    private var uiPlugin: AndroidUiPlugin? = null
    private var immersive = false
    private var darkAppearance = false

    override fun setUiPresentation(fullscreen: Boolean, dark: Boolean) {
        immersive = fullscreen
        darkAppearance = dark
        applyImmersive()
    }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AndroidAutomation.attach(this)
        enableEdgeToEdge()
        applyImmersive()
        uiPlugin = PlatformUi.create(this).also { it.attach(this, savedInstanceState) }
    }

    override fun onStart() {
        super.onStart()
        AppVisibility.setVisible(true)
        // Process death / OEM kills drop the in-memory SSH session but leave
        // PREF_ACTIVE set. Bring the tunnel back as soon as the user returns.
        SshTunnelService.resumeIfNeeded(this)
    }

    override fun onStop() {
        AppVisibility.setVisible(false)
        super.onStop()
    }

    override fun onDestroy() {
        uiPlugin?.detach()
        uiPlugin = null
        AndroidAutomation.detach(this)
        super.onDestroy()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) applyImmersive()
    }

    private fun applyImmersive() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        WindowInsetsControllerCompat(window, window.decorView).let { c ->
            if (immersive) c.hide(WindowInsetsCompat.Type.systemBars()) else c.show(WindowInsetsCompat.Type.systemBars())
            c.isAppearanceLightStatusBars = !darkAppearance
            c.isAppearanceLightNavigationBars = !darkAppearance
            c.systemBarsBehavior =
                WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
    }
}
