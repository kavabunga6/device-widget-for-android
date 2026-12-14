package dev.androidwidget.companion

import android.app.Activity
import android.app.AlertDialog
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Build
import android.view.View
import android.view.WindowInsets
import android.view.WindowManager
import android.widget.ScrollView
import dev.androidwidget.companion.ui.Surface
import kotlin.math.max

abstract class CompanionActivity : Activity() {
    internal val ui by lazy { Surface(this) }

    @Suppress("DEPRECATION")
    internal fun showPage(root: ScrollView) {
        // AppTheme sets the bar icon colors. Accessing Window.insetsController here can
        // dereference a missing DecorView before setContentView installs the window content.
        window.setBackgroundDrawable(ColorDrawable(ui.colors.background))
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(false)
            root.setOnApplyWindowInsetsListener { view, insets ->
                val safe = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                val gestures = insets.getInsets(WindowInsets.Type.systemGestures())
                val keyboard = insets.getInsets(WindowInsets.Type.ime())
                view.setPadding(
                    max(safe.left, gestures.left), safe.top, max(safe.right, gestures.right),
                    max(safe.bottom, keyboard.bottom),
                )
                insets
            }
        } else {
            root.fitsSystemWindows = true
        }
        setContentView(root)
        root.requestApplyInsets()
    }

    internal fun modal(content: View, secure: Boolean = false): AlertDialog {
        val dialog = AlertDialog.Builder(this).setView(content).create()
        dialog.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setDimAmount(0.56f)
            if (secure) addFlags(WindowManager.LayoutParams.FLAG_SECURE)
            setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE)
        }
        dialog.show()
        val metrics = resources.displayMetrics
        dialog.window?.setLayout(minOf(metrics.widthPixels - ui.dp(32), ui.dp(480)), WindowManager.LayoutParams.WRAP_CONTENT)
        return dialog
    }
}
