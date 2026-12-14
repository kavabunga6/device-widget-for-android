package dev.androidwidget.companion.ui

import android.content.Context
import android.text.SpannableString
import android.text.Spanned
import android.text.TextUtils
import android.text.method.LinkMovementMethod
import android.text.style.ClickableSpan
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import dev.androidwidget.companion.sharing.InboxItem
import dev.androidwidget.companion.sharing.WebLink
import dev.androidwidget.companion.sharing.WebLinks
import java.text.DateFormat
import java.util.Date

internal class InboxScreen(
    context: Context,
    onBack: () -> Unit,
    private val onOpen: (WebLink) -> Unit,
    private val onCopy: (InboxItem) -> Unit,
    private val onDelete: (InboxItem) -> Unit,
) : Surface(context) {
    private val body = column()
    val root = page(body)
    private val messages = column()

    init {
        body.header("Входящие", back = onBack)
        body.place(caption("До 10 сообщений с компьютера за последний час."), top = 10, start = 3, end = 3)
        body.place(messages, top = 8)
    }

    fun clear() = messages.removeAllViews()

    fun display(items: List<InboxItem>?) {
        clear()
        if (items.isNullOrEmpty()) {
            val empty = messages.place(card(24), top = 16)
            empty.gravity = Gravity.CENTER_HORIZONTAL
            empty.place(tile(if (items == null) Glyph.ALERT else Glyph.INBOX), width = dp(48), height = dp(48))
            empty.place(heading(if (items == null) "Нет доступа" else "Пока пусто", 19).apply {
                gravity = Gravity.CENTER
            }, top = 16)
            empty.place(caption(if (items == null) "Не удалось открыть входящие. Попробуйте позже."
                else "На компьютере откройте «Действия» → «Текст и ссылки» и отправьте сообщение.").apply {
                gravity = Gravity.CENTER
            }, top = 8)
            return
        }
        items.forEach(::message)
    }

    private fun message(item: InboxItem) {
        val panel = messages.place(card(), top = 12)
        val meta = panel.place(row())
        val source = meta.place(column(), width = 0, weight = 1f)
        val label = item.computer.substringBeforeLast(" · ")
        val time = DateFormat.getTimeInstance(DateFormat.SHORT).format(Date(item.received))
        source.place(text(label, 15, medium = true))
        source.place(text(time, 13, colors.secondary), top = 3)
        source.contentDescription = "${item.computer}, $time"
        source.tooltipText = item.computer
        meta.place(iconButton(Glyph.DELETE, "Удалить сообщение", colors.secondary) { onDelete(item) },
            width = dp(48), height = dp(48), end = -6)
        val links = WebLinks.find(item.text)
        val message = panel.place(text(item.text, 16).apply {
            maxLines = 6
            ellipsize = TextUtils.TruncateAt.END
            if (links.isNotEmpty()) {
                val marked = SpannableString(item.text)
                for (link in links) {
                    val span = object : ClickableSpan() {
                        override fun onClick(widget: View) = onOpen(link)
                    }
                    marked.setSpan(span, link.start, link.end, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
                }
                setLinkTextColor(colors.accent)
                movementMethod = LinkMovementMethod.getInstance()
                text = marked
            }
        }, top = 14)
        val single = links.singleOrNull()
        val actions = row()
        val copy = action("Скопировать", Tone.SOFT) { onCopy(item) }
        panel.expandable(message) { clipped ->
            // Never offer to open an address which is hidden below the fold.
            actions.show(single != null && !clipped)
            copy.show(single == null || clipped)
        }
        if (single != null) {
            val label = if (compact) "Открыть" else "Открыть ссылку"
            actions.place(action(label, Tone.SOFT) { onOpen(single) }.apply {
                contentDescription = "Открыть ссылку"
            }, width = 0, weight = 1f)
            actions.place(iconButton(Glyph.COPY, "Скопировать сообщение", colors.accent) { onCopy(item) }.apply {
                background = ripple(colors.quiet, 14)
            }, width = dp(50), height = MATCH_PARENT, start = 8)
            panel.place(actions, top = 16)
        }
        panel.place(copy, top = 16).show(single == null)
    }
}
