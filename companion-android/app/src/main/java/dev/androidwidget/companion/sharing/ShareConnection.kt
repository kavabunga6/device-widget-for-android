package dev.androidwidget.companion.sharing

import android.content.Context
import org.json.JSONObject

// Updated on the service's main thread. A transfer captures one connection, never a global
// "send to whichever computer happens to be connected" callback.
internal class SharePeer(
    val computer: String,
    val fingerprint: String,
    val supportsSharing: Boolean,
    val send: (String) -> Boolean,
) {
    val label: String get() = "$computer · $fingerprint"
}

internal object ShareConnection {
    var peer: SharePeer? = null
        private set
    private var active: OutgoingShare? = null
    val busy: Boolean get() = active?.streamStarted == true
    private val listeners = mutableSetOf<() -> Unit>()
    private val validId = Regex("[0-9a-f]{32}")

    fun attach(computer: String, fingerprint: String, supported: Boolean, send: (String) -> Boolean) {
        detach()
        val name = computer.take(64).filter { it.isLetterOrDigit() || it in " ._-" }.trim().ifBlank { "Компьютер" }
        val code = fingerprint.take(12).uppercase().chunked(4).joinToString(" ")
        peer = SharePeer(name, code, supported, send)
        notifyObservers()
    }

    fun detach() {
        peer = null
        active?.disconnected()
        active = null
        notifyObservers()
    }

    fun observe(listener: () -> Unit) {
        listeners.add(listener)
        listener()
    }

    fun stop(listener: () -> Unit) {
        listeners.remove(listener)
    }

    fun begin(share: OutgoingShare): Boolean {
        if (busy || peer !== share.peer || !share.peer.supportsSharing) return false
        // Another chooser can start a separate activity while the old offer is still on the PC.
        // Supersede that pending request only when the user confirms the new one.
        active?.cancelPending()
        active = share
        notifyObservers()
        return true
    }

    fun started(share: OutgoingShare) {
        if (active === share) notifyObservers()
    }

    fun end(share: OutgoingShare) {
        if (active !== share) return
        active = null
        notifyObservers()
    }

    fun receive(context: Context, message: JSONObject) {
        val source = peer?.takeIf { it.supportsSharing } ?: return
        val id = message.optString("id").takeIf(validId::matches) ?: return
        if (message.optString("type") == "shareText") {
            val text = message.opt("text") as? String
            fun reply(accepted: Boolean) {
                if (peer === source) source.send(
                    JSONObject().put("type", "shareTextResult").put("id", id).put("success", accepted).toString(),
                )
            }
            if (text.isNullOrBlank() || text.length > SharePayload.MAX_TEXT) {
                reply(false)
                return
            }
            Inbox.receive(context, InboxItem(id, source.label, text, System.currentTimeMillis()), ::reply)
        } else {
            active?.takeIf { it.id == id && it.peer === source }?.onMessage(message)
        }
    }

    private fun notifyObservers() = listeners.toList().forEach { it() }
}
