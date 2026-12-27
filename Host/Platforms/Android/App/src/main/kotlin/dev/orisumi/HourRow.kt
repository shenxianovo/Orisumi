package dev.orisumi

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Typeface
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.widget.LinearLayout
import kotlin.math.max
import kotlin.math.min

/** An hour of the day as a belt with a box for every app, and under it, once opened, what they were. */
internal class HourRow(context: Context, private val onTap: (Hour) -> Unit) : LinearLayout(context) {
    private val belt = Belt(context)
    private val list = context.column()
    private var shown: Shown? = null

    private data class Shown(val hour: Hour, val open: Boolean, val now: Long?, val apps: Map<String, App>)

    init {
        orientation = VERTICAL
        addView(belt, MATCH_PARENT, context.dp(HEIGHT))
        addView(list.at(width = MATCH_PARENT, start = LABEL, end = END))
        belt.setOnClickListener { shown?.let { onTap(it.hour) } }
        belt.accessibleAs(android.widget.Button::class.java.name) { Shell.phone(if (shown?.open == true) "close_hour" else "open_hour") }
    }

    fun show(day: Day, hour: Hour, open: Boolean) {
        val next = Shown(hour, open, day.now, day.apps)
        if (next == shown) return
        shown = next
        belt.show(day, hour)
        val totals = hour.totals()
        belt.contentDescription = (listOf(Shell.clock(hour.start)) + totals.take(5).map { "${day.apps[it.app]?.name} ${amount(it.end - it.from)}" } +
            hour.gaps.map { Shell.phone("gap_${it.reason}") }).joinToString(", ")
        list.removeAllViews()
        list.show(open)
        if (!open) return
        for (use in totals) day.apps[use.app]?.let { list.addView(line(it.paint, it.name, use.from, use.end - use.from)) }
        for (gap in hour.gaps) list.addView(line(null, Shell.phone("gap_${gap.reason}"), gap.from, gap.end - gap.from))
        list.setPadding(0, context.dp(4), 0, context.dp(8))
    }

    private fun amount(milliseconds: Long) = Shell.span(milliseconds).let { "${it.first} ${it.second}" }

    private fun line(paint: Int?, name: String, from: Long, milliseconds: Long): View {
        val side = context.side
        val (number, unit) = Shell.span(milliseconds)
        return context.row(
            Swatch(context, paint).at(width = context.dp(10), height = context.dp(10)),
            context.text(name).apply {
                maxLines = 2
                ellipsize = android.text.TextUtils.TruncateAt.END
            }.at(width = 0, weight = 1f, start = 8),
            context.text(Shell.clock(from), 12f, side.muted).at(start = 8),
            context.row(context.text(number, 14f, face = Shell.wide), context.text(unit, 11f, side.muted).at(start = 2)).apply {
                gravity = Gravity.END or Gravity.CENTER_VERTICAL
                minimumWidth = context.dp(62)
            }.at(start = 8),
        ).apply { minimumHeight = context.dp(28) }
    }

    private class Swatch(context: Context, paint: Int?) : View(context) {
        private val fill = if (paint != null) Paint().apply { color = paint } else context.hatching(context.side.ink)
        private val edge = Paint().apply {
            color = context.side.edge
            style = Paint.Style.STROKE
            strokeWidth = context.dp(1f)
        }

        override fun onDraw(canvas: Canvas) {
            canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), fill)
            canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), edge)
        }
    }

    private class Belt(context: Context) : View(context) {
        private val side = context.side
        private val d = context.dp(1f)
        private val fill = Paint(Paint.ANTI_ALIAS_FLAG)
        private val hatch = context.hatching(side.ink)
        private val face = Path()
        private var day: Day? = null
        private var hour: Hour? = null

        fun show(day: Day, hour: Hour) {
            this.day = day
            this.hour = hour
            invalidate()
        }

        private fun letters(typeface: Typeface, size: Float, paint: Int) = fill.apply {
            color = paint
            this.typeface = typeface
            textSize = size
            textLocale = Shell.locale
            letterSpacing = if (typeface == Shell.wide) -0.02f else 0f
        }

        override fun onDraw(canvas: Canvas) {
            val day = day ?: return
            val hour = hour ?: return
            val left = LABEL * d
            val right = width - END * d
            val top = TOP * d
            val bottom = top + TALL * d
            fun x(time: Long) = left + (right - left) * (time - hour.start) / (hour.end - hour.start)

            if (isPressed || isFocused) canvas.drawRect(0f, top - 8 * d, width.toFloat(), bottom + 5 * d, fill.apply { color = side.belt })
            letters(Shell.wide, 19 * d, side.ink)
            canvas.drawText(String.format(java.util.Locale.ROOT, "%02d", hour.start.atPhoneZone().hour), 0f, bottom - 2 * d, fill)
            canvas.drawRect(left, top, right, bottom, fill.apply { color = side.belt })
            canvas.drawRect(left, bottom, right, bottom + d, fill.apply { color = side.line })
            for (gap in hour.gaps) canvas.drawRect(x(gap.from), top, max(x(gap.from) + 2 * d, x(gap.end)), bottom, hatch)
            for (use in hour.boxes()) {
                val from = x(use.from)
                val to = max(from + 1.5f * d, x(use.end) - 0.7f * d)
                day.apps[use.app]?.let { box(canvas, from, to, top, bottom, it) }
            }
            val now = day.now?.takeIf { it in hour.start until hour.end } ?: return
            val at = x(now)
            val paint = Shell.look.now
            canvas.drawRect(at - d, top - 10 * d, at + d, bottom, fill.apply { color = paint })
            val words = Shell.clock(now)
            letters(Shell.wide, 11 * d, Shell.look.inkOnPaint)
            val half = fill.measureText(words) / 2 + 4 * d
            val middle = at.coerceIn(half, width - half)
            canvas.drawRect(middle - half, 0f, middle + half, 15 * d, fill.apply { color = paint })
            canvas.drawText(words, middle - half + 4 * d, 11.5f * d, letters(Shell.wide, 11 * d, Shell.look.inkOnPaint))
        }

        /** Seen from the front, as on the pages of Viz. It ends, side and all, where its time does, so the next one and the gaps stay visible. */
        private fun box(canvas: Canvas, left: Float, right: Float, top: Float, bottom: Float, app: App) {
            val out = min(DEEP * 0.62f * d, (right - left) * 0.45f)
            val up = DEEP * 0.5f * d
            val front = right - out
            face.rewind()
            face.moveTo(left, top); face.lineTo(left + out, top - up); face.lineTo(right, top - up); face.lineTo(front, top); face.close()
            canvas.drawPath(face, fill.apply { color = app.paint.mixed(WHITE, 0.24) })
            face.rewind()
            face.moveTo(front, top); face.lineTo(right, top - up); face.lineTo(right, bottom - up); face.lineTo(front, bottom); face.close()
            canvas.drawPath(face, fill.apply { color = app.paint.mixed(SHADE, 0.3) })
            canvas.drawRect(left, top, front, bottom, fill.apply { color = app.paint })
            var rib = left + 8 * d
            while (rib < front - d) {
                canvas.drawRect(rib, top, rib + d, bottom, fill.apply { color = 0x21000000 })
                canvas.drawRect(rib + d, top, rib + 2 * d, bottom, fill.apply { color = 0x1affffff })
                rib += 10 * d
            }
            letters(Shell.bold, 11 * d, if (app.paint.isBright) Shell.look.inkOnPaint else WHITE)
            if (fill.measureText(app.name) < front - left - 10 * d)
                canvas.drawText(app.name, left + 6 * d, (top + bottom) / 2 + 4 * d, fill)
        }

        override fun drawableStateChanged() {
            super.drawableStateChanged()
            invalidate()
        }
    }

    companion object {
        /** In dp: the room the hour takes, what the boxes need above them, their height and how far they reach back. */
        const val LABEL = 36
        const val END = 8
        const val HEIGHT = 46
        private const val TOP = 15
        private const val TALL = 26
        private const val DEEP = 10
    }
}

/** Hours in which nothing was in front, or nothing captured. */
internal class QuietRow(context: Context, row: Hour) : LinearLayout(context) {
    init {
        val side = context.side
        gravity = Gravity.CENTER_VERTICAL
        fun hour(time: Long) = String.format(java.util.Locale.ROOT, "%02d", time.atPhoneZone().hour)
        // Midnight ends a day as 24.
        val until = hour(row.end).let { if (it == "00") "24" else it }
        addView(context.text("${hour(row.start)}–$until", 13f, side.muted, Shell.wide, fixed = true).at(width = context.dp(62)))
        addView(Dashes(context).at(width = context.dp(10), height = context.dp(1)))
        val gone = row.gone
        addView((if (gone == null) context.text(Shell.phone("quiet"), 12f, side.muted) else context.plate(Shell.phone("gap_$gone"), 12f)).at(start = 6, end = 6))
        addView(Dashes(context).at(width = 0, height = context.dp(1), weight = 1f, end = HourRow.END))
        minimumHeight = context.dp(36)
    }

    private class Dashes(context: Context) : View(context) {
        private val line = Paint().apply { color = context.side.muted }
        private val step = context.dp(3f)

        override fun onDraw(canvas: Canvas) {
            var x = 0f
            while (x < width) {
                canvas.drawRect(x, 0f, min(x + step, width.toFloat()), height.toFloat(), line)
                x += step * 2
            }
        }
    }
}
