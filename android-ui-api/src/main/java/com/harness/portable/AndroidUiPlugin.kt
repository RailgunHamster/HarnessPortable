package com.harness.portable

import android.app.Activity
import android.os.Bundle

/** Created once per Activity. Release any retained Activity and views on detach. */
interface AndroidUiPlugin {
    fun attach(activity: Activity, savedState: Bundle?)
    fun detach()
}

/** The Activity implements this optional service for system bar presentation. */
interface AndroidUiPresentation {
    fun setUiPresentation(fullscreen: Boolean, dark: Boolean)
}
