package com.guardianlink.parent

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View
import kotlin.math.max

/**
 * A small self-drawn bar chart for daily screen time — no external charting dependency, just a
 * Canvas. Shows one bar per day with a compact hour/minute label above it; today's bar is drawn
 * in the full gold accent so it stands out.
 */
class ScreenTimeChartView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    data class Bar(val label: String, val seconds: Long, val isToday: Boolean = false)

    private val bars = mutableListOf<Bar>()

    private val barPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0x66D4AF37.toInt() }
    private val todayPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0xFFD4AF37.toInt() }
    private val valuePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = 0xFFE8E6E3.toInt()
        textAlign = Paint.Align.CENTER
        textSize = 10f * resources.displayMetrics.scaledDensity
    }
    private val labelPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = 0xFF9BA3C7.toInt()
        textAlign = Paint.Align.CENTER
        textSize = 11f * resources.displayMetrics.scaledDensity
    }
    private val zeroPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0x33D4AF37.toInt() }

    fun setBars(list: List<Bar>) {
        bars.clear()
        bars.addAll(list)
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        if (bars.isEmpty()) return

        val density = resources.displayMetrics.scaledDensity
        val maxSeconds = bars.maxOf { it.seconds }.coerceAtLeast(1)
        val labelHeight = 26f * density
        val chartBottom = height - labelHeight
        val slot = width.toFloat() / bars.size
        val barWidth = slot * 0.52f

        for ((i, bar) in bars.withIndex()) {
            val cx = slot * i + slot / 2f
            if (bar.seconds <= 0) {
                // Tidy baseline stub so empty days still read as "nothing".
                canvas.drawRoundRect(
                    RectF(cx - barWidth / 2f, chartBottom - 3f * density, cx + barWidth / 2f, chartBottom),
                    1.5f * density, 1.5f * density, zeroPaint)
            } else {
                val h = max(5f * density, chartBottom * (bar.seconds.toFloat() / maxSeconds))
                val top = chartBottom - h
                val paint = if (bar.isToday) todayPaint else barPaint
                canvas.drawRoundRect(
                    RectF(cx - barWidth / 2f, top, cx + barWidth / 2f, chartBottom),
                    6f * density, 6f * density, paint)
                canvas.drawText(formatCompact(bar.seconds), cx, top - 7f * density, valuePaint)
            }
            canvas.drawText(bar.label, cx, height - 6f * density, labelPaint)
        }
    }

    private fun formatCompact(seconds: Long): String {
        val h = seconds / 3600
        val m = (seconds % 3600) / 60
        return if (h > 0) "${h}h" else "${m}m"
    }
}
