package com.harness.portable

import android.app.Activity
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.Surface
import androidx.compose.ui.Modifier

class ComposeUiPlugin : AndroidUiPlugin {
    override fun attach(activity: Activity, savedState: Bundle?) {
        require(activity is ComponentActivity) { "Compose requires a ComponentActivity host" }
        activity.setContent {
            AppTheme {
                Surface(modifier = Modifier.fillMaxSize()) { AppRoot() }
            }
        }
    }

    override fun detach() {
        // ComponentActivity owns the composition and disposes it on destruction.
    }
}
