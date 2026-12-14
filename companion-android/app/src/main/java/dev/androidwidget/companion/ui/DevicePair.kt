package dev.androidwidget.companion.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.view.View

// The header graphic is decorative. Its own column collapses before the status label wraps.
internal class DevicePair(context: Context) : View(context) {
    var connected = false
        set(value) {
            if (value != field) {
                field = value
                invalidate()
            }
        }

    private val stroke = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        strokeWidth = 2.2f
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
    }
    private val check = Path().apply {
        moveTo(35f, 27f)
        lineTo(40f, 32f)
        lineTo(50f, 22f)
    }

    init { importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO }

    private fun fill(color: Int): Paint {
        stroke.color = color
        stroke.style = Paint.Style.FILL
        return stroke
    }

    private fun edge(color: Int): Paint = fill(color).apply { style = Paint.Style.STROKE }

    override fun onDraw(canvas: Canvas) {
        val scale = minOf(width / 112f, height / 76f)
        val save = canvas.save()
        canvas.translate((width - scale * 112f) / 2f, (height - scale * 76f) / 2f)
        canvas.scale(scale, scale)
        val lavender = 0xffc2b9ff.toInt()
        val mint = if (connected) 0xff81e8c5.toInt() else lavender
        canvas.drawCircle(54f, 39f, 36f, fill(0x16b8afff))
        canvas.drawCircle(102f, 12f, 2.3f, fill(mint))
        canvas.drawCircle(10f, 54f, 2f, fill(lavender))
        canvas.drawLine(87f, 4f, 87f, 10f, edge(lavender))
        canvas.drawLine(84f, 7f, 90f, 7f, stroke)
        canvas.drawRoundRect(9f, 7f, 77f, 49f, 6f, 6f, fill(0xff211c42.toInt()))
        canvas.drawRoundRect(9f, 7f, 77f, 49f, 6f, 6f, edge(lavender))
        canvas.drawLine(43f, 49f, 43f, 57f, stroke)
        canvas.drawLine(30f, 58f, 56f, 58f, stroke)
        if (connected) {
            canvas.drawCircle(42f, 27f, 13f, fill(0x3371e6bf))
            canvas.drawPath(check, edge(mint))
        } else {
            for (i in 0..2) canvas.drawCircle(34f + i * 8, 28f, 2f, fill(lavender))
        }
        canvas.drawRoundRect(69f, 22f, 98f, 70f, 5f, 5f, fill(0xff302954.toInt()))
        canvas.drawRoundRect(69f, 22f, 98f, 70f, 5f, 5f, edge(mint))
        canvas.drawLine(80f, 27f, 87f, 27f, stroke)
        canvas.drawLine(80f, 65f, 87f, 65f, stroke)
        canvas.drawRoundRect(75f, 34f, 92f, 42f, 2f, 2f, fill(0x88aa99ff.toInt()))
        canvas.drawRoundRect(75f, 46f, 92f, 54f, 2f, 2f, fill(0x7091edd4))
        canvas.restoreToCount(save)
    }
}
