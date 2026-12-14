package dev.androidwidget.companion.ui

import android.content.Context
import android.text.InputFilter
import android.text.InputType
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import dev.androidwidget.companion.protocol.PairingConfig

internal class Dialogs(context: Context) : Surface(context) {
    private fun sheet(title: String, close: () -> Unit, build: LinearLayout.() -> Unit): ScrollView {
        val content = column(if (compact) 16 else 20)
        val bar = content.place(row())
        bar.place(heading(title, 21), width = 0, weight = 1f)
        bar.place(iconButton(Glyph.CLOSE, "Закрыть", action = close), width = dp(48), height = dp(48), end = -8)
        content.build()
        return ScrollView(context).apply {
            isVerticalScrollBarEnabled = false
            background = shape(colors.surface, 24)
            clipToOutline = true
            addView(content, MATCH_PARENT, WRAP_CONTENT)
        }
    }

    fun options(
        version: String, paired: Boolean, fingerprint: String?, canPost: Boolean,
        onClose: () -> Unit, onPair: () -> Unit, onPost: () -> Unit, onLicenses: () -> Unit,
    ) = sheet("Настройки", onClose) {
        val connection = if (paired) "Новое сопряжение" else "Подключить компьютер"
        val pairNote = fingerprint?.let { "Отпечаток · $it" } ?: "По ссылке из виджета"
        place(navigation(Glyph.LINK, connection, caption(pairNote), click = onPair), top = 6)
        divider()
        val alerts = if (canPost) "Включены для приложения" else "Выключены для приложения"
        place(navigation(Glyph.BELL, "Оповещения", caption(alerts), true, onPost))
        divider()
        place(navigation(Glyph.INFO, "Лицензии", caption("Версия $version"), click = onLicenses))
    }

    fun pairing(close: () -> Unit, submit: (String) -> Unit) = sheet("Сопряжение", close) {
        place(caption("На компьютере откройте «Компаньон» → «Новый код». Скопируйте ссылку целиком и вставьте её сюда."), top = 8)
        val field = place(EditText(context).apply {
            hint = "awidget://pair?…"
            contentDescription = "Ссылка сопряжения"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI or
                InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
            importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
            filters = arrayOf(InputFilter.LengthFilter(2049))
            isSaveEnabled = false
            textSize = 15f
            gravity = Gravity.CENTER_VERTICAL
            setTextColor(colors.ink)
            setHintTextColor(colors.secondary)
            backgroundTintList = null
            background = shape(colors.background, 15, colors.outline)
            setPadding(dp(15), dp(14), dp(15), dp(14))
            setSingleLine()
            minHeight = dp(54)
            setOnFocusChangeListener { _, focused ->
                background = shape(colors.background, 15, if (focused) colors.accent else colors.outline)
            }
        }, top = 18)
        val error = place(text("", 14, colors.error), top = 8).apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            show(false)
        }
        fun send() {
            val value = field.text.toString().trim()
            runCatching { PairingConfig.parse(value) }.onSuccess {
                field.text.clear()
                submit(value)
            }.onFailure {
                error.text = if (value.isBlank()) "Вставьте ссылку из виджета." else it.message
                error.show(true)
            }
        }
        field.setOnEditorActionListener { _, id, _ ->
            if (id == EditorInfo.IME_ACTION_DONE) { send(); true } else false
        }
        place(action("Подключить") { send() }, top = 16)
    }

    fun confirm(config: PairingConfig, close: () -> Unit, accept: () -> Unit) =
        sheet("Подключить компьютер?", close) {
            place(caption("Сравните этот код с кодом в виджете."), top = 8)
            place(heading(config.pairingCode.orEmpty().chunked(3).joinToString(" "), 32).apply {
                setTextColor(colors.accent)
                background = shape(colors.accentSoft, 16)
                letterSpacing = 0.1f
                gravity = Gravity.CENTER
                setPadding(dp(8), dp(14), dp(8), dp(14))
            }, top = 16)
            place(text("${config.host}:${config.port}", 15, medium = true).apply {
                gravity = Gravity.CENTER
            }, top = 12)
            place(caption("Компьютер сможет отправлять текст и получать уведомления, если вы разрешите к ним доступ. Если не начинали сопряжение, нажмите «Отмена»."), top = 16)
            place(action("Код совпадает", click = accept), top = 18)
            place(action("Отмена", Tone.QUIET, close), top = 8)
        }

    fun licenses(entries: List<String>, close: () -> Unit, open: (Int) -> Unit) = sheet("Лицензии", close) {
        entries.forEachIndexed { index, label ->
            if (index > 0) divider(0)
            val item = place(row())
            item.background = ripple(colors.surface, 12)
            item.minimumHeight = dp(52)
            item.setPadding(dp(6), dp(12), dp(6), dp(12))
            item.place(text(label, 15, medium = true), width = 0, weight = 1f, end = 8)
            item.place(icon(Glyph.NEXT, colors.secondary, 18), width = dp(20), height = dp(24))
            item.isFocusable = true
            item.setOnClickListener { open(index) }
        }
    }

    fun document(title: String, content: String, close: () -> Unit) = sheet(title, close) {
        place(text(content, 14), top = 8)
        place(action("Готово", click = close), top = 18)
    }
}
