package dev.androidwidget.companion.ui

import android.content.Context
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.os.Build
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import kotlin.math.roundToInt

internal fun Context.dp(value: Int): Int = (value * resources.displayMetrics.density).roundToInt()

internal class Palette(val dark: Boolean) {
    fun tint(light: Int, night: Int): Int = (if (dark) night else light) or Color.BLACK

    val background = tint(0xF5F6FA, 0x14151B)
    val surface = tint(0xFFFFFF, 0x202129)
    val quiet = tint(0xECEEF5, 0x2C2E39)
    val outline = tint(0xE2E4ED, 0x323441)
    val ink = tint(0x1B1D29, 0xF3F4FC)
    val secondary = tint(0x5C6278, 0xB2B6CC)
    val accent = tint(0x5937C6, 0xBBAAFF)
    val accentSoft = tint(0xECE7FF, 0x383052)
    val primary = tint(0x6744DF, 0xB7A5FF)
    val onPrimary = tint(0xFFFFFF, 0x23154D)
    val success = tint(0x106B55, 0x70E1BB)
    val successSoft = tint(0xD9F6ED, 0x173D36)
    val error = tint(0xAA2642, 0xFFA3AE)
    val ripple = if (dark) 0x22DAD3FF else 0x164837AC
}

internal enum class Tone { PRIMARY, SOFT, QUIET, FLAT }

// Shared primitives for the three activities. All dimensions except type sizes are in dp.
internal open class Surface(val context: Context) {
    val colors = Palette(context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK ==
        Configuration.UI_MODE_NIGHT_YES)
    private val viewportWidth = context.resources.configuration.screenWidthDp
    val compact = viewportWidth < 360 || context.resources.configuration.fontScale > 1.15f
    val gutter = if (viewportWidth < 360) 16 else 20

    fun dp(value: Int) = context.dp(value)

    fun shape(color: Int, radius: Int, border: Int? = null) = GradientDrawable().apply {
        setColor(color)
        cornerRadius = dp(radius).toFloat()
        if (border != null) setStroke(dp(1), border)
    }

    fun ripple(color: Int, radius: Int, splash: Int = colors.ripple) = RippleDrawable(
        ColorStateList.valueOf(splash), shape(color, radius), shape(Color.WHITE, radius),
    )

    fun <T : View> LinearLayout.place(
        view: T, top: Int = 0, width: Int = MATCH_PARENT, height: Int = WRAP_CONTENT,
        start: Int = 0, end: Int = 0, weight: Float = 0f,
    ): T {
        val params = LinearLayout.LayoutParams(width, height, weight).also {
            it.setMargins(dp(start), dp(top), dp(end), 0)
        }
        addView(view, params)
        return view
    }

    fun column(padding: Int = 0) = LinearLayout(context).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(dp(padding), dp(padding), dp(padding), dp(padding))
    }

    fun row() = LinearLayout(context).apply {
        orientation = LinearLayout.HORIZONTAL
        isBaselineAligned = false
        gravity = Gravity.CENTER_VERTICAL
    }

    fun card(padding: Int = 16) = column(padding).apply {
        background = shape(colors.surface, 22, colors.outline)
    }

    fun text(value: CharSequence, size: Int, color: Int = colors.ink, medium: Boolean = false) =
        TextView(context).apply {
            text = value
            textSize = size.toFloat()
            setTextColor(color)
            typeface = Typeface.create(if (medium) "sans-serif-medium" else "sans-serif", Typeface.NORMAL)
            includeFontPadding = false
            setLineSpacing(dp(2).toFloat(), 1f)
            isSaveEnabled = false
            importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        }

    fun heading(value: String, size: Int) = text(value, size, medium = true).apply {
        letterSpacing = -0.024f
        if (Build.VERSION.SDK_INT >= 28) isAccessibilityHeading = true
    }

    fun caption(value: String) = text(value, 14, colors.secondary)

    fun icon(glyph: Glyph, color: Int, size: Int = 22) = ImageView(context).apply {
        setImageDrawable(Symbol(context, glyph, color, size))
        scaleType = ImageView.ScaleType.CENTER
        importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
    }

    fun iconButton(glyph: Glyph, description: String, color: Int = colors.ink, action: () -> Unit) =
        icon(glyph, color).apply {
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_YES
            contentDescription = description
            tooltipText = description
            isFocusable = true
            filterTouchesWhenObscured = true
            background = ripple(Color.TRANSPARENT, 24)
            setOnClickListener { action() }
        }

    fun action(label: String, tone: Tone = Tone.PRIMARY, click: () -> Unit) = Button(context).apply {
        text = label
        isAllCaps = false
        filterTouchesWhenObscured = true
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
        typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
        letterSpacing = 0f
        gravity = Gravity.CENTER
        includeFontPadding = false
        stateListAnimator = null
        minWidth = 0
        minimumWidth = 0
        minHeight = dp(48)
        minimumHeight = dp(48)
        val (fill, foreground) = when (tone) {
            Tone.PRIMARY -> colors.primary to colors.onPrimary
            Tone.SOFT -> colors.accentSoft to colors.accent
            Tone.QUIET -> colors.quiet to colors.ink
            Tone.FLAT -> Color.TRANSPARENT to colors.accent
        }
        backgroundTintList = null
        background = ripple(fill, 15, if (tone == Tone.PRIMARY) 0x35FFFFFF else colors.ripple)
        setTextColor(foreground)
        setPadding(dp(14), dp(12), dp(14), dp(12))
        setOnClickListener { click() }
    }

    fun View.available(enabled: Boolean) {
        isEnabled = enabled
        alpha = if (enabled) 1f else 0.54f
    }

    fun View.show(visible: Boolean) {
        visibility = if (visible) View.VISIBLE else View.GONE
    }

    fun tile(glyph: Glyph, ink: Int = colors.accent, fill: Int = colors.accentSoft): ImageView =
        icon(glyph, ink).apply { background = shape(fill, 13) }

    fun navigation(
        glyph: Glyph, label: String, note: TextView, mint: Boolean = false, click: () -> Unit,
    ) = row().apply {
        background = ripple(Color.TRANSPARENT, 20)
        filterTouchesWhenObscured = true
        isFocusable = true
        setOnClickListener { click() }
        val pad = if (compact) 12 else 15
        setPadding(dp(pad), dp(15), dp(pad), dp(15))
        val symbol = if (mint) tile(glyph, colors.success, colors.successSoft) else tile(glyph)
        val size = dp(if (compact) 38 else 44)
        place(symbol, width = size, height = size)
        val labels = place(column(), start = if (compact) 10 else 13, end = 6, width = 0, weight = 1f)
        labels.place(text(label, 16, medium = true))
        labels.place(note, top = 4)
        place(icon(Glyph.NEXT, colors.secondary, 18), width = dp(20), height = dp(24))
    }

    fun LinearLayout.divider(inset: Int = if (compact) 60 else 72) {
        place(View(context).apply { setBackgroundColor(colors.outline) }, height = dp(1), start = inset, end = 16)
    }

    fun LinearLayout.expandable(body: TextView, onClipped: (Boolean) -> Unit = {}) {
        val more = place(action("Показать полностью", Tone.FLAT) {
            body.maxLines = Int.MAX_VALUE
            body.ellipsize = null
        }).apply { show(false) }
        body.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            val layout = body.layout ?: return@addOnLayoutChangeListener
            // LinkMovementMethod uses a DynamicLayout, which may clip lines without an ellipsis.
            val last = minOf(layout.lineCount, body.maxLines) - 1
            val clipped = last >= 0 && (layout.lineCount > body.maxLines ||
                layout.getEllipsisCount(last) > 0 || layout.getLineEnd(last) < body.text.length)
            more.show(clipped)
            onClipped(clipped)
        }
    }

    fun LinearLayout.section(title: String) {
        place(heading(title, 19), top = 24, start = 3)
    }

    fun LinearLayout.header(title: String, back: (() -> Unit)? = null, settings: (() -> Unit)? = null) {
        val bar = place(row())
        if (back == null) {
            bar.place(icon(Glyph.BRAND, colors.accent, 34), width = dp(34), height = dp(48))
        } else {
            bar.place(iconButton(Glyph.BACK, "Назад", action = back), width = dp(48), height = dp(48), start = -10)
        }
        bar.place(heading(title, if (back == null) 21 else 22).apply {
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
        }, start = if (back == null) 8 else 4, width = 0, weight = 1f)
        if (settings != null) {
            bar.place(iconButton(Glyph.SETTINGS, "Настройки", action = settings),
                width = dp(48), height = dp(48), end = -6)
        }
    }

    fun page(body: LinearLayout): ScrollView {
        body.setPadding(dp(gutter), dp(12), dp(gutter), dp(28))
        val frame = object : FrameLayout(context) {
            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                val available = MeasureSpec.getSize(widthMeasureSpec) - paddingLeft - paddingRight
                body.layoutParams.width = if (available > dp(600)) dp(600) else MATCH_PARENT
                super.onMeasure(widthMeasureSpec, heightMeasureSpec)
            }
        }
        frame.addView(body, FrameLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT, Gravity.CENTER_HORIZONTAL))

        return ScrollView(context).apply {
            isFillViewport = true
            isVerticalScrollBarEnabled = false
            clipToPadding = true
            setBackgroundColor(colors.background)
            addView(frame, MATCH_PARENT, WRAP_CONTENT)
        }
    }
}
