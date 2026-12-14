package dev.androidwidget.companion.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.ColorFilter
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.drawable.Drawable

internal enum class Glyph {
    BRAND, SETTINGS, BACK, NEXT, SEND, COMPUTER, INBOX, LINK, BELL, INFO, FILE, COPY, DELETE,
    CLOSE, LOCK, ALERT,
}

internal class Symbol(
    context: Context,
    private val icon: Glyph,
    ink: Int,
    size: Int = 24,
) : Drawable() {
    private val side = context.dp(size)
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = ink
        style = Paint.Style.STROKE
        strokeWidth = 1.8f
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
    }
    private val outline = Path()
    private val detail = Path()

    init {
        with(outline) {
            when (icon) {
                Glyph.BRAND -> {
                    addRoundRect(5.5f, 1.8f, 18.5f, 22.2f, 3f, 3f, Path.Direction.CW)
                    moveTo(11f, 19.5f); lineTo(13f, 19.5f)
                    detail.apply {
                        moveTo(11f, 9.5f); lineTo(12.5f, 8f); cubicTo(15f, 5.5f, 18f, 9f, 15.5f, 11.2f)
                        lineTo(14.2f, 12.5f); quadTo(12.6f, 14f, 11.4f, 12.5f)
                        moveTo(13f, 13f); lineTo(11.5f, 14.5f); cubicTo(9f, 17f, 6f, 13.5f, 8.5f, 11.3f)
                        lineTo(9.8f, 10f); quadTo(11.4f, 8.5f, 12.6f, 10f)
                    }
                }
                Glyph.SETTINGS -> {
                    poly(3, 7, 8, 7); poly(14, 7, 21, 7); poly(3, 17, 12, 17); poly(18, 17, 21, 17)
                    addCircle(11f, 7f, 3f, Path.Direction.CW)
                    addCircle(15f, 17f, 3f, Path.Direction.CW)
                }
                Glyph.BACK -> { poly(20, 12, 4, 12); poly(11, 5, 4, 12, 11, 19) }
                Glyph.NEXT -> poly(9, 5, 16, 12, 9, 19)
                Glyph.SEND -> { poly(21, 3, 14, 21, 10, 14, 3, 10, 21, 3); poly(10, 14, 21, 3) }
                Glyph.COMPUTER -> {
                    addRoundRect(2f, 3f, 22f, 17f, 2.5f, 2.5f, Path.Direction.CW)
                    poly(12, 17, 12, 21); poly(7, 21, 17, 21)
                }
                Glyph.INBOX -> {
                    poly(3, 13, 6, 5, 18, 5, 21, 13, 21, 19, 3, 19, 3, 13, 8, 13, 10, 16, 14, 16, 16, 13, 21, 13)
                }
                Glyph.LINK -> {
                    moveTo(10f, 13f); cubicTo(11.5f, 15f, 14.5f, 15f, 16.4f, 13f); lineTo(20f, 9.4f)
                    cubicTo(24.6f, 4.7f, 18.3f, -1.6f, 13.6f, 3f); lineTo(11.5f, 5.1f)
                    moveTo(14f, 11f); cubicTo(12.5f, 9f, 9.5f, 9f, 7.6f, 11f); lineTo(4f, 14.6f)
                    cubicTo(-0.6f, 19.3f, 5.7f, 25.6f, 10.4f, 21f); lineTo(12.5f, 18.9f)
                }
                Glyph.BELL -> {
                    moveTo(3f, 17f); quadTo(6f, 14f, 6f, 9f); cubicTo(6f, 0.6f, 18f, 0.6f, 18f, 9f)
                    quadTo(18f, 14f, 21f, 17f); close()
                    moveTo(10f, 20f); quadTo(12f, 23f, 14f, 20f)
                }
                Glyph.INFO, Glyph.ALERT -> {
                    addCircle(12f, 12f, 9f, Path.Direction.CW)
                    if (icon == Glyph.INFO) { poly(12, 11, 12, 16); poly(12, 7, 12, 7) }
                    else { poly(12, 7, 12, 12); poly(12, 16, 12, 16) }
                }
                Glyph.FILE -> {
                    poly(5, 2, 14, 2, 19, 7, 19, 22, 5, 22, 5, 2); poly(13, 2, 13, 8, 19, 8)
                    poly(9, 13, 15, 13); poly(9, 17, 13, 17)
                }
                Glyph.COPY -> {
                    addRoundRect(8f, 8f, 21f, 21f, 2f, 2f, Path.Direction.CW)
                    poly(4, 15, 3, 15, 3, 3, 15, 3, 15, 4)
                }
                Glyph.DELETE -> {
                    poly(3, 6, 21, 6); poly(9, 6, 9, 3, 15, 3, 15, 6)
                    poly(5, 6, 6, 21, 18, 21, 19, 6); poly(10, 10, 10, 17); poly(14, 10, 14, 17)
                }
                Glyph.CLOSE -> { poly(6, 6, 18, 18); poly(18, 6, 6, 18) }
                Glyph.LOCK -> {
                    addRoundRect(4f, 10f, 20f, 21f, 2f, 2f, Path.Direction.CW)
                    moveTo(7f, 10f); lineTo(7f, 8f); cubicTo(7f, 1f, 17f, 1f, 17f, 8f); lineTo(17f, 10f)
                    poly(12, 14, 12, 17)
                }
            }
        }
    }

    private fun Path.poly(vararg points: Int) {
        moveTo(points[0].toFloat(), points[1].toFloat())
        for (i in 2 until points.size step 2) lineTo(points[i].toFloat(), points[i + 1].toFloat())
    }

    override fun draw(canvas: Canvas) {
        val checkpoint = canvas.save()
        canvas.translate(bounds.left.toFloat(), bounds.top.toFloat())
        canvas.scale(bounds.width() / 24f, bounds.height() / 24f)
        canvas.drawPath(outline, paint)
        if (!detail.isEmpty) {
            val current = paint.color
            paint.color = 0xff30b88c.toInt()
            canvas.drawPath(detail, paint)
            paint.color = current
        }
        canvas.restoreToCount(checkpoint)
    }

    override fun getIntrinsicWidth() = side
    override fun getIntrinsicHeight() = side
    override fun setAlpha(alpha: Int) { paint.alpha = alpha }
    override fun setColorFilter(filter: ColorFilter?) { paint.colorFilter = filter }
    @Deprecated("Required for older Android versions")
    override fun getOpacity() = PixelFormat.TRANSLUCENT
}
