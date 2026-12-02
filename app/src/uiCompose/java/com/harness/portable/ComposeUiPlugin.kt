package com.harness.portable

import android.app.Activity
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.Surface
import androidx.compose.runtime.Composable
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.InterceptPlatformTextInput
import kotlinx.coroutines.awaitCancellation

class ComposeUiPlugin : AndroidUiPlugin {
    @OptIn(ExperimentalComposeUiApi::class)
    override fun attach(activity: Activity, savedState: Bundle?) {
        require(activity is ComponentActivity) { "Compose requires a ComponentActivity host" }
        val semanticInput = activity.packageName == "com.harness.portable.syncqa" &&
            activity.intent.getBooleanExtra("com.harness.portable.qa.SEMANTIC_INPUT", false)
        activity.setContent {
            if (semanticInput) {
                InterceptPlatformTextInput(interceptor = { _, _ -> awaitCancellation() }) { Workspace() }
            } else {
                Workspace()
            }
        }
    }

    @Composable
    private fun Workspace() {
        AppTheme {
            Surface(modifier = Modifier.fillMaxSize()) { AppRoot() }
        }
    }

    override fun detach() {
        // ComponentActivity owns the composition and disposes it on destruction.
    }
}
