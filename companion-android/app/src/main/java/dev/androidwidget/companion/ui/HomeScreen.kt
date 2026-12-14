package dev.androidwidget.companion.ui

import android.content.Context
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import dev.androidwidget.companion.connection.ConnectionPhase

internal class HomeScreen(
    context: Context,
    onSettings: () -> Unit,
    onInbox: () -> Unit,
    onFiles: () -> Unit,
    private val onPair: () -> Unit,
    private val onRetry: () -> Unit,
    onNotifications: () -> Unit,
) : Surface(context) {
    private val backdrop = GradientDrawable(GradientDrawable.Orientation.TL_BR, intArrayOf(
        colors.tint(0x30225B, 0x383063), colors.tint(0x49367C, 0x292648), colors.tint(0x34336B, 0x252A4F),
    )).apply { cornerRadius = dp(24).toFloat() }

    private val illustration = DevicePair(context)
    private val badge = text("", 13, Color.WHITE, true).apply {
        gravity = Gravity.CENTER
        setPadding(dp(10), dp(6), dp(11), dp(6))
        compoundDrawablePadding = dp(7)
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val title = heading("", 24).apply {
        setTextColor(Color.WHITE)
        maxLines = 2
        ellipsize = TextUtils.TruncateAt.END
    }
    private val description = text("", 14, 0xffe0dcff.toInt())
    private var retry = false
    private val connect = action("Подключить") { if (retry) onRetry() else onPair() }.apply {
        background = ripple(0xffece6ff.toInt(), 14)
        setTextColor(0xff382177.toInt())
    }
    private val notifications = caption("")
    private val body = column()

    val root = page(body)

    init {
        with(body) {
            header("Device Widget", settings = onSettings)
            val hero = place(column(20), top = 16)
            hero.background = backdrop
            val heading = hero.place(row())
            val state = heading.place(column(), width = 0, weight = 1f)
            state.place(badge, width = WRAP_CONTENT)
            state.place(title, top = 20)
            heading.place(illustration, width = dp(104), height = dp(74), start = 6)
            hero.place(description, top = 8)
            hero.place(connect, top = 18)

            section("Обмен")
            val actions = place(card(0), top = 12)
            actions.place(navigation(Glyph.INBOX, "Входящие", caption("Текст и ссылки с компьютера"), click = onInbox))
            actions.divider()
            actions.place(navigation(Glyph.SEND, "Отправить файлы", caption("Выбрать на телефоне"), true, onFiles))
            place(caption("Для ссылок и текста выберите «Поделиться» → «На компьютер»."), top = 12, start = 6, end = 6)

            section("Уведомления")
            val permissions = place(card(0), top = 12)
            permissions.place(navigation(Glyph.BELL, "С телефона на ПК", notifications, click = onNotifications))
        }
    }

    fun render(phase: ConnectionPhase, computer: String?, saved: Boolean, state: String?, relay: Boolean) {
        notifications.text = if (relay) "Доступ разрешён" else "Доступ выключен"
        notifications.setTextColor(if (relay) colors.success else colors.secondary)
        val connected = computer != null
        illustration.connected = connected
        illustration.show(!compact && (computer?.let { it.length <= 18 } ?: saved))
        val pending = !connected && phase == ConnectionPhase.CONNECTING
        val failed = !connected && phase == ConnectionPhase.FAILED
        val label = when {
            connected -> "Подключено"
            pending -> "Подключение"
            saved -> "Нет связи"
            else -> "Не подключено"
        }
        val point = when {
            connected -> 0xff7af3c6.toInt()
            failed -> 0xffffacaf.toInt()
            else -> 0xffd2c4ff.toInt()
        }
        badge.text = label
        badge.background = shape(0x26FFFFFF, 16)
        badge.setCompoundDrawablesWithIntrinsicBounds(
            shape(point, 5).apply { setSize(dp(8), dp(8)) }, null, null, null,
        )
        title.text = when {
            connected -> computer
            pending -> "Проверяем связь"
            saved -> "Проверьте виджет"
            else -> "Связь с компьютером"
        }
        description.text = when {
            connected -> "Связь защищена"
            pending -> "Оставьте виджет открытым на компьютере."
            !state.isNullOrBlank() && failed -> state
            saved -> "Убедитесь, что он запущен на компьютере."
            else -> "В виджете на компьютере откройте «Действия» → «Компаньон» и нажмите «Сопрячь»."
        }
        if (connected) {
            description.compoundDrawablePadding = dp(6)
            description.setCompoundDrawablesWithIntrinsicBounds(
                Symbol(context, Glyph.LOCK, 0xffada6df.toInt(), 16), null, null, null,
            )
        } else description.setCompoundDrawables(null, null, null, null)
        retry = saved
        connect.show(!connected && !pending)
        connect.text = if (saved) "Восстановить связь" else "Подключить по ссылке"
    }
}
