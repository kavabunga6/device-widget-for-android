package dev.androidwidget.companion.sharing

import android.app.KeyguardManager
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.view.WindowManager
import dev.androidwidget.companion.CompanionActivity
import dev.androidwidget.companion.connection.CompanionConnectionService
import dev.androidwidget.companion.security.SecurePairingStore
import dev.androidwidget.companion.ui.ShareScreen

class ShareActivity : CompanionActivity() {
    private lateinit var screen: ShareScreen
    private val callbacks get() = screen.root
    private var payload: SharePayload? = null
    private var transfer: OutgoingShare? = null
    private var metadata: CancellationSignal? = null
    private var shownPeer: SharePeer? = null
    private var failure: String? = null
    private var waiting = false
    private val render: () -> Unit = { renderState() }
    private val connectionTimeout = Runnable {
        waiting = false
        renderState()
    }
    private val metadataTimeout = Runnable {
        stopReading()
        failure = "Источник файлов не ответил. Выберите файлы заново."
        renderState()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        screen = ShareScreen(this, ::confirm) {
            transfer?.cancel()
            finish()
        }
        showPage(screen.root)
        screen.preview(null)
        @Suppress("DEPRECATION")
        val existing = lastNonConfigurationInstance as? OutgoingShare
        if (existing != null) {
            transfer = existing
            showPayload(existing.payload)
        } else {
            readPayload()
        }
    }

    // A browser can re-use the activity. Retain a transfer on rotation only, never on a new share.
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        stopReading()
        callbacks.removeCallbacks(connectionTimeout)
        transfer?.changed = null
        transfer?.cancelPending()
        transfer = null
        shownPeer = null
        failure = null
        waiting = false
        payload = null
        screen.preview(null)
        if (Build.VERSION.SDK_INT >= 35) setIntent(intent, currentCaller) else setIntent(intent)
        renderState()
        readPayload()
    }

    override fun onStart() {
        super.onStart()
        transfer?.changed = render
        ShareConnection.observe(render)
    }

    override fun onStop() {
        ShareConnection.stop(render)
        transfer?.changed = null
        super.onStop()
    }

    @Suppress("OVERRIDE_DEPRECATION")
    override fun onRetainNonConfigurationInstance(): Any? = transfer

    override fun onDestroy() {
        stopReading()
        callbacks.removeCallbacks(connectionTimeout)
        if (!isChangingConfigurations) transfer?.cancel()
        super.onDestroy()
    }

    private fun readPayload() {
        // Snapshot both the payload and its caller before querying any content provider.
        val incoming = Intent(intent)
        val signal = CancellationSignal()
        val grants = SharePayload.callerGrants(this)
        metadata = signal
        callbacks.postDelayed(metadataTimeout, 20_000L)
        Thread({
            val result = runCatching { SharePayload.read(this, incoming, grants, signal) }
            runOnUiThread {
                if (metadata !== signal) return@runOnUiThread
                metadata = null
                callbacks.removeCallbacks(metadataTimeout)
                result.onSuccess(::showPayload).onFailure {
                    failure = (it as? InvalidShare)?.explanation ?: "Нет доступа. Выберите данные в исходном приложении."
                }
                renderState()
            }
        }, "WidgetShareMetadata").start()
    }

    private fun stopReading() {
        callbacks.removeCallbacks(metadataTimeout)
        metadata?.let { signal -> Thread({ signal.cancel() }, "WidgetMetadataCancel").start() }
        metadata = null
    }

    private fun showPayload(value: SharePayload) {
        payload = value
        screen.preview(value)
    }

    private fun confirm() {
        if (!hasWindowFocus() || getSystemService(KeyguardManager::class.java).isKeyguardLocked) return
        val content = payload ?: return
        val peer = ShareConnection.peer
        if (peer == null) {
            if (runCatching { SecurePairingStore(this).loadAuthenticated() }.getOrNull() == null) {
                failure = "Сначала выполните сопряжение в Device Widget."
            } else {
                waiting = true
                callbacks.postDelayed(connectionTimeout, 18_000L)
                runCatching { CompanionConnectionService.startSaved(this) }.onFailure {
                    waiting = false
                    failure = "Откройте компаньон и восстановите подключение."
                }
            }
            renderState()
            return
        }
        if (peer !== shownPeer || transfer != null || ShareConnection.busy || !peer.supportsSharing) {
            renderState()
            return
        }
        val sending = OutgoingShare(peer, content, applicationContext.contentResolver)
        transfer = sending
        sending.changed = render
        sending.start()
        renderState()
    }

    private fun renderState() {
        val sending = transfer
        val peer = sending?.peer ?: ShareConnection.peer
        shownPeer = peer
        if (peer != null) {
            waiting = false
            callbacks.removeCallbacks(connectionTimeout)
        }
        screen.render(peer, sending?.state, payload, failure, waiting, ShareConnection.busy)
    }
}
