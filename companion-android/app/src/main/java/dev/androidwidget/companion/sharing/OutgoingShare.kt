package dev.androidwidget.companion.sharing

import android.content.ContentResolver
import android.content.res.AssetFileDescriptor
import android.os.CancellationSignal
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import org.json.JSONObject
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

// Single active offer per authenticated connection. The Android activity and socket can be rotated
// or disconnected independently. File reads start only after both users explicitly consent.
internal class OutgoingShare(
    val peer: SharePeer,
    val payload: SharePayload,
    private val resolver: ContentResolver,
) {
    val id = UUID.randomUUID().toString().replace("-", "")
    private val main = Handler(Looper.getMainLooper())
    private val timeout = Runnable { cancel("Нет ответа от компьютера. Проверьте соединение.") }
    private val signal = CancellationSignal()
    private val source = AtomicReference<AssetFileDescriptor?>()
    private val permits = Semaphore(8)
    private val sent = AtomicInteger()
    private var acknowledged = 0
    private var worker: Thread? = null
    var streamStarted = false
        private set
    @Volatile
    private var finished = false
    var state = State("Подтвердите приём на компьютере")
        private set
    var changed: (() -> Unit)? = null

    data class State(val message: String, val bytes: Long = 0, val done: Boolean = false, val success: Boolean = false)

    fun start() {
        if (!ShareConnection.begin(this)) {
            finish(State("Проверьте подключение и дождитесь завершения предыдущей передачи.", done = true))
            return
        }
        if (!peer.send(payload.offer(id))) {
            disconnected()
            return
        }
        main.postDelayed(timeout, 130_000L)
    }

    fun onMessage(message: JSONObject) {
        if (finished) return
        when (message.optString("type")) {
            "shareAccept" -> if (!streamStarted && payload.files.isNotEmpty()) {
                streamStarted = true
                update(State("Передача…"))
                ShareConnection.started(this)
                resetTimeout()
                worker = Thread(::stream, "WidgetShare").apply { start() }
            }
            "shareAck" -> {
                val processed = message.optInt("processed", -1)
                if (processed > acknowledged && processed <= sent.get()) {
                    permits.release(processed - acknowledged)
                    acknowledged = processed
                    resetTimeout()
                }
            }
            "shareResult" -> {
                val success = message.optBoolean("success", false)
                val result = if (success) "Получено на компьютере"
                    else (message.opt("error") as? String)?.take(160)?.takeIf(String::isNotBlank)
                        ?: "Компьютер не принял передачу"
                finish(State(result, state.bytes, done = true, success = success))
            }
        }
    }

    // A new share may supersede an unanswered offer. A confirmed transfer keeps its own stream.
    fun cancelPending() {
        if (!streamStarted) cancel()
    }

    fun cancel(message: String = "Отправка отменена") {
        if (finished) return
        peer.send(JSONObject().put("type", "shareCancel").put("id", id).toString())
        finish(State(message, done = true))
    }

    fun disconnected() = finish(State("Связь прервалась. Проверьте подключение и повторите отправку.", done = true))

    private fun resetTimeout() {
        main.removeCallbacks(timeout)
        main.postDelayed(timeout, 50_000L)
    }

    private fun update(next: State) {
        state = next
        changed?.invoke()
    }

    private fun finish(result: State) {
        if (finished) return
        finished = true
        main.removeCallbacks(timeout)
        worker?.takeIf { it.isAlive }?.let {
            it.interrupt()
            // Cancellation may call an external content provider. Never do that on the UI thread.
            Thread({
                runCatching { signal.cancel() }
                runCatching { source.getAndSet(null)?.close() }
            }, "WidgetShareCancel").start()
        }
        ShareConnection.end(this)
        update(result)
    }

    private fun stream() {
        // JSONObject may escape every '/' in Base64. Even a run of 0xff must fit the
        // host's 64 KiB frame limit after encoding and adding the JSON envelope.
        val buffer = ByteArray(23 * 1024)
        val encoder = Base64.getEncoder()
        var total = 0L
        var lastUpdate = 0L
        try {
            payload.files.forEachIndexed { index, file ->
                if (finished) return
                var offset = 0L
                val digest = MessageDigest.getInstance("SHA-256")
                val descriptor = resolver.openAssetFileDescriptor(file.uri, "r", signal)
                    ?: throw InvalidShare("Файл больше недоступен.")
                descriptor.use { asset ->
                    source.set(asset)
                    if (finished) return
                    asset.createInputStream().use { input ->
                        while (!finished) {
                            val count = input.read(buffer)
                            if (count < 0) break
                            if (count == 0) throw InvalidShare("Не удалось прочитать файл.")
                            if (count > SharePayload.MAX_BYTES - total)
                                throw InvalidShare("Общий размер файлов превышает 2 ГиБ.")
                            digest.update(buffer, 0, count)
                            val data = encoder.encodeToString(if (count == buffer.size) buffer else buffer.copyOf(count))
                            sendChunk(index, offset, data, null)
                            offset += count
                            total += count
                            val now = SystemClock.elapsedRealtime()
                            if (now - lastUpdate >= 150) {
                                report(index, total)
                                lastUpdate = now
                            }
                        }
                    }
                }
                source.compareAndSet(descriptor, null)
                if (finished) return
                if (file.size != null && file.size != offset) throw InvalidShare("Размер файла изменился. Выберите его заново.")
                val hash = digest.digest().joinToString("") { "%02x".format(it.toInt() and 0xff) }
                sendChunk(index, offset, "", hash)
                report(index, total)
            }
        } catch (error: Exception) {
            if (!finished) main.post {
                cancel((error as? InvalidShare)?.explanation ?: "Не удалось передать файл. Проверьте доступ и соединение.")
            }
        } finally {
            source.set(null)
        }
    }

    private fun report(index: Int, bytes: Long) {
        main.post {
            if (!finished) update(State("Файл " + (index + 1) + " из " + payload.files.size, bytes))
        }
    }

    private fun sendChunk(index: Int, offset: Long, data: String, hash: String?) {
        check(permits.tryAcquire(45, TimeUnit.SECONDS))
        if (finished) throw InterruptedException()
        val chunk = JSONObject()
            .put("type", "shareChunk")
            .put("id", id)
            .put("index", index)
            .put("offset", offset)
            .put("data", data)
            .put("sha256", hash)
        sent.incrementAndGet()
        check(peer.send(chunk.toString()))
    }
}
