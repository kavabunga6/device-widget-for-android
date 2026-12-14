package dev.androidwidget.companion.sharing

import android.app.KeyguardManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.PersistableBundle
import android.os.PowerManager
import android.view.WindowManager
import android.widget.Toast
import dev.androidwidget.companion.CompanionActivity
import dev.androidwidget.companion.ui.InboxScreen

class InboxActivity : CompanionActivity() {
    private lateinit var screen: InboxScreen
    private var generation = 0
    private var visible = false
    private val refresh: () -> Unit = { load() }
    private val expire = Runnable { load() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        screen = InboxScreen(this, ::finish, ::openLink, ::copy) { load(it.id) }
        showPage(screen.root)
    }

    override fun onResume() {
        super.onResume()
        visible = true
        Inbox.observe(refresh)
    }

    override fun onPause() {
        visible = false
        Inbox.stop(refresh)
        clear()
        super.onPause()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!visible) return
        if (hasFocus) load() else clear()
    }

    private fun unlocked() = visible && hasWindowFocus() &&
        !getSystemService(KeyguardManager::class.java).isKeyguardLocked &&
        getSystemService(PowerManager::class.java).isInteractive

    private fun clear() {
        generation++
        screen.root.removeCallbacks(expire)
        screen.clear()
    }

    private fun load(remove: String? = null) {
        if (!unlocked()) return
        val current = ++generation
        Inbox.load(this, remove) update@{ items ->
            if (generation != current || !unlocked()) return@update
            clear()
            screen.display(items)
            if (items.isNullOrEmpty()) return@update
            val delay = items.last().received + Inbox.LIFETIME_MS - System.currentTimeMillis()
            screen.root.postDelayed(expire, delay.coerceIn(100, Inbox.LIFETIME_MS))
        }
    }

    private fun copy(item: InboxItem) {
        if (!unlocked()) return
        val clip = ClipData.newPlainText("Device Widget", item.text)
        clip.description.extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) }
        runCatching { getSystemService(ClipboardManager::class.java).setPrimaryClip(clip) }
            .onSuccess { notice("Скопировано") }
            .onFailure { notice("Буфер обмена недоступен") }
    }

    private fun openLink(link: WebLink) {
        if (!unlocked()) return
        val open = Intent(Intent.ACTION_VIEW, Uri.parse(link.url)).addCategory(Intent.CATEGORY_BROWSABLE)
        runCatching { startActivity(open) }.onFailure { notice("Не удалось открыть ссылку") }
    }

    private fun notice(value: String) = Toast.makeText(this, value, Toast.LENGTH_SHORT).show()
}
