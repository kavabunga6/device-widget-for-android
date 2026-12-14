package dev.androidwidget.companion.sharing

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import dev.androidwidget.companion.R
import dev.androidwidget.companion.security.KeystoreCipher
import org.json.JSONObject
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal data class InboxItem(val id: String, val computer: String, val text: String, val received: Long)

// Text is private to the app. A successful acknowledgement means the encrypted value reached local
// storage. Neither the notification, the intent nor the Android saved-instance-state contains text.
internal object Inbox {
    private const val CHANNEL = "companion_inbox"
    private const val NOTIFICATION = 4102
    private const val LIMIT = 10
    const val LIFETIME_MS = 60 * 60 * 1000L
    private val cipher = KeystoreCipher("device_widget_inbox")
    private val main = Handler(Looper.getMainLooper())
    private val executor = ThreadPoolExecutor(1, 1, 30, TimeUnit.SECONDS, ArrayBlockingQueue(12)).apply {
        allowCoreThreadTimeOut(true)
    }
    private val listeners = mutableSetOf<() -> Unit>()

    fun observe(listener: () -> Unit) {
        listeners.add(listener)
        listener()
    }

    fun stop(listener: () -> Unit) {
        listeners.remove(listener)
    }

    fun receive(context: Context, item: InboxItem, reply: (Boolean) -> Unit) {
        val app = context.applicationContext
        submit({ reply(false) }) {
            val preferences = app.getSharedPreferences("private_inbox", Context.MODE_PRIVATE)
            prune(context = app)
            if (preferences.all.size >= LIMIT || preferences.contains(item.id)) {
                main.post { reply(false) }
                return@submit
            }
            val payload = JSONObject()
                .put("computer", item.computer)
                .put("text", item.text)
                .put("received", item.received)
            val stored = preferences.edit().putString(item.id, cipher.encrypt(payload.toString())).commit()
            main.post {
                reply(stored)
                if (stored) {
                    if (listeners.isEmpty()) runCatching { notifyUser(app) }
                    else listeners.toList().forEach { it() }
                }
            }
        }
    }

    fun load(context: Context, remove: String? = null, completed: (List<InboxItem>?) -> Unit) {
        val app = context.applicationContext
        submit({ completed(null) }) {
            val result = prune(app, remove)
            main.post {
                if (result.isEmpty()) app.getSystemService(NotificationManager::class.java).cancel(NOTIFICATION)
                completed(result)
            }
        }
    }

    private fun submit(failed: () -> Unit, block: () -> Unit) {
        try {
            executor.execute { runCatching(block).onFailure { main.post(failed) } }
        } catch (_: RejectedExecutionException) {
            main.post(failed)
        }
    }

    // Only the most recent hour can be displayed. Expired records are removed on every read/write.
    private fun prune(context: Context, remove: String? = null): List<InboxItem> {
        val preferences = context.getSharedPreferences("private_inbox", Context.MODE_PRIVATE)
        val now = System.currentTimeMillis()
        val expired = mutableListOf<String>()
        val items = preferences.all.mapNotNull { (id, value) ->
            if (id == remove) {
                expired += id
                return@mapNotNull null
            }
            val payload = JSONObject(cipher.decrypt(value as String))
            val time = payload.getLong("received")
            if (now - time !in 0 until LIFETIME_MS) {
                expired += id
                return@mapNotNull null
            }
            InboxItem(id, payload.getString("computer"), payload.getString("text"), time)
        }
        if (expired.isNotEmpty()) {
            val editor = preferences.edit()
            expired.forEach { editor.remove(it) }
            check(editor.commit())
        }
        return items.sortedByDescending { it.received }
    }

    private fun notifyUser(context: Context) {
        if (Build.VERSION.SDK_INT >= 33 && context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
            PackageManager.PERMISSION_GRANTED
        ) return
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL, context.getString(R.string.inbox_channel), NotificationManager.IMPORTANCE_DEFAULT),
        )
        val intent = PendingIntent.getActivity(
            context, NOTIFICATION, Intent(context, InboxActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        manager.notify(
            NOTIFICATION,
            Notification.Builder(context, CHANNEL)
                .setSmallIcon(android.R.drawable.stat_notify_chat)
                .setContentTitle(context.getString(R.string.inbox_channel))
                .setContentText("Откройте компаньон, чтобы посмотреть сообщение")
                .setVisibility(Notification.VISIBILITY_SECRET)
                .setAutoCancel(true)
                .setTimeoutAfter(LIFETIME_MS)
                .setContentIntent(intent)
                .build(),
        )
    }
}
