package dev.androidwidget.companion.ui

import android.content.Context
import android.content.res.ColorStateList
import android.text.TextUtils
import android.text.format.Formatter
import android.view.Gravity
import android.view.View
import android.widget.ProgressBar
import dev.androidwidget.companion.sharing.OutgoingShare
import dev.androidwidget.companion.sharing.SharePayload
import dev.androidwidget.companion.sharing.SharePeer
import dev.androidwidget.companion.sharing.WebLinks

internal class ShareScreen(
    context: Context,
    onSend: () -> Unit,
    onClose: () -> Unit,
) : Surface(context) {
    private val body = column()
    val root = page(body)
    private val computer = heading("", 18)
    private val code = text("", 13, colors.secondary)
    private val content = card(0)
    private val summary = heading("", 18)
    private val status = caption("").apply {
        gravity = Gravity.CENTER
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val progress = ProgressBar(context, null, android.R.attr.progressBarStyleHorizontal).apply {
        max = 1000
        progressTintList = ColorStateList.valueOf(colors.accent)
        indeterminateTintList = progressTintList
        progressBackgroundTintList = ColorStateList.valueOf(colors.quiet)
    }
    private val send = action("Отправить", click = onSend)
    private val cancel = action("Отмена", Tone.QUIET, onClose)
    private val done = action("Готово", click = onClose)

    init {
        with(body) {
            header("На компьютер", back = onClose)
            val panel = place(card(), top = 18)
            val peer = panel.place(row())
            peer.place(tile(Glyph.COMPUTER), width = dp(48), height = dp(48))
            val info = peer.place(column(), start = 14, width = 0, weight = 1f)
            info.place(computer)
            info.place(code, top = 5)
            place(summary, top = 24, start = 3)
            place(content, top = 12)
            place(progress, top = 16, height = dp(8))
            place(status, top = 18, start = 4, end = 4)
            place(send, top = 18)
            place(done, top = 18)
            place(cancel, top = 10)
        }
    }

    fun preview(payload: SharePayload?) {
        content.removeAllViews()
        summary.show(payload != null)
        content.show(payload != null)
        if (payload == null) return
        if (payload.text != null) {
            val value = payload.text
            summary.text = if (WebLinks.isAddress(value)) "Ссылка" else "Текст"
            val message = content.place(text(value, 16).apply {
                maxLines = 7
                ellipsize = TextUtils.TruncateAt.END
                textDirection = View.TEXT_DIRECTION_FIRST_STRONG_LTR
                setPadding(dp(16), dp(16), dp(16), dp(16))
            })
            content.expandable(message)
        } else {
            val total = payload.totalSize?.let { "  ·  " + Formatter.formatFileSize(context, it) }.orEmpty()
            val label = "Файлы (${payload.files.size})$total"
            summary.text = label
            for ((index, file) in payload.files.withIndex()) {
                if (index > 0) content.divider(66)
                val entry = content.place(row())
                entry.setPadding(dp(14), dp(13), dp(14), dp(13))
                entry.place(tile(Glyph.FILE, colors.success, colors.successSoft), width = dp(40), height = dp(40))
                val details = entry.place(column(), start = 12, width = 0, weight = 1f)
                details.place(text(file.name, 15, medium = true).apply {
                    textDirection = View.TEXT_DIRECTION_FIRST_STRONG_LTR
                })
                details.place(text(file.size?.let { Formatter.formatFileSize(context, it) }
                    ?: "Размер неизвестен", 13, colors.secondary), top = 4)
            }
        }
        root.scrollTo(0, 0)
    }

    fun render(
        peer: SharePeer?, state: OutgoingShare.State?, payload: SharePayload?, failure: String?,
        waiting: Boolean, busy: Boolean,
    ) {
        computer.text = peer?.computer ?: "Нет подключения"
        code.text = peer?.let { if (compact) it.fingerprint else "Отпечаток · ${it.fingerprint}" }
            ?: "Запустите виджет на компьютере"
        val finished = failure != null || state?.done == true
        val available = peer?.supportsSharing != false
        send.show(!finished && state == null && available)
        send.available(payload != null && !waiting && !busy)
        send.text = if (peer == null) "Восстановить связь" else "Отправить"
        done.show(finished || !available)
        cancel.show(!finished && available)
        progress.show(state?.done == false || waiting || (payload == null && failure == null))
        val total = payload?.totalSize
        val transferred = state?.bytes ?: 0L
        progress.isIndeterminate = total == null || total == 0L || transferred == 0L
        if (total != null && total > 0) progress.progress = ((transferred * 1000) / total).toInt().coerceIn(0, 1000)
        status.text = when {
            failure != null -> failure
            payload == null -> "Проверяю данные…"
            state != null && transferred > 0 && !state.done -> state.message + " · " +
                Formatter.formatFileSize(context, transferred)
            state != null -> state.message
            busy -> "Дождитесь завершения предыдущей передачи."
            waiting -> "Подключаюсь…"
            peer == null -> "Восстановите связь, чтобы передать данные."
            !available -> "Обновите виджет на компьютере до версии 0.1.16 или новее."
            else -> "После отправки подтвердите приём на компьютере."
        }
        status.setTextColor(when {
            state?.success == true -> colors.success
            finished || !available -> colors.error
            else -> colors.secondary
        })
    }
}
