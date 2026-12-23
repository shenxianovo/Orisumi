package dev.orisumi

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.view.View
import android.view.ViewGroup
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.BaseAdapter
import android.widget.LinearLayout
import java.time.Instant
import java.time.ZoneId
import java.time.ZonedDateTime
import java.time.format.DateTimeFormatter
import java.util.Locale

internal val CLOCK: DateTimeFormatter = DateTimeFormatter.ofPattern("HH:mm:ss", Locale.CHINA)
private val EXACT: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS", Locale.CHINA)

internal fun Long.atPhoneZone(): ZonedDateTime = Instant.ofEpochMilli(this).atZone(ZoneId.systemDefault())

internal val Kind.isApp get() = this == Kind.RESUMED || this == Kind.PAUSED || this == Kind.STOPPED

private val Kind.title get() = when (this) {
    Kind.SCREEN_ON -> "屏幕亮起"
    Kind.SCREEN_OFF -> "屏幕关闭"
    Kind.UNLOCKED -> "锁屏界面隐藏"
    Kind.LOCKED -> "锁屏界面显示"
    Kind.RESUMED -> "进入前台"
    Kind.PAUSED -> "界面暂停"
    Kind.STOPPED -> "界面停止"
    Kind.STARTUP -> "手机启动"
    Kind.SHUTDOWN -> "关机前的存盘标记"
}

/** What the system's word does and does not say, where it is easily read as more. */
private val Kind.meaning get() = when (this) {
    Kind.SCREEN_ON -> "屏幕进入可操作状态，不一定是手动点亮。"
    Kind.SCREEN_OFF -> "屏幕退出可操作状态，息屏显示也算关闭。"
    Kind.UNLOCKED -> "只说明锁屏界面不再显示，不等于有人解锁成功。"
    Kind.RESUMED -> "这个界面进入前台。分屏时可能同时有多个前台界面。"
    Kind.PAUSED -> "这个界面不再处于最前，可能仍看得见。"
    Kind.STOPPED -> "这个界面已看不见，应用可能仍在后台运行。"
    Kind.SHUTDOWN -> "系统最后保存使用记录的时间，可能早于实际关机。"
    Kind.LOCKED, Kind.STARTUP -> null
}

/** A day's events, newest first, in groups by the hour. At most one row is open. */
internal class EventRows(private val context: Context) : BaseAdapter() {
    private var entries: List<Entry> = emptyList()
    var open: Entry? = null

    fun show(events: List<Entry>) {
        entries = events
        notifyDataSetChanged()
    }

    fun toggle(entry: Entry) {
        open = entry.takeIf { it != open }
        notifyDataSetChanged()
    }

    override fun getCount() = entries.size
    override fun getItem(position: Int) = entries[position]
    override fun getItemId(position: Int) = position.toLong()

    override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
        val row = convertView as? EventRow ?: EventRow(context)
        val last = position == entries.lastIndex || startsHour(position + 1)
        row.bind(entries[position], startsHour(position), last, entries[position] === open)
        return row
    }

    private fun startsHour(position: Int) = position == 0 ||
        entries[position].time.atPhoneZone().hour != entries[position - 1].time.atPhoneZone().hour
}

private class EventRow(context: Context) : LinearLayout(context) {
    private val hour = context.text(13f, Palette.MUTED, bold = true).apply {
        setPadding(0, context.dp(18), 0, context.dp(4))
        isAccessibilityHeading = true
    }
    private val time = context.text(13f, Palette.MUTED).apply { isSingleLine = true }
    private val title = context.text(16f)
    private val subtitle = context.text(13f, Palette.MUTED)
    private val detail = context.text(13f).apply {
        setPadding(0, context.dp(8), 0, context.dp(6))
        setLineSpacing(0f, 1.25f)
    }
    private val body = LinearLayout(context).apply {
        minimumHeight = context.dp(48)
        setPadding(0, context.dp(10), 0, context.dp(10))
        val words = LinearLayout(context).apply {
            orientation = VERTICAL
            addView(title)
            baselineAlignedChildIndex = 0
            addView(subtitle)
            addView(detail)
        }
        addView(time, LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
        addView(words, LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = context.dp(2 * RAIL) })
    }

    private val line = Paint().apply {
        color = Palette.LINE
        strokeWidth = context.dp(2).toFloat()
    }
    private val dot = Paint(Paint.ANTI_ALIAS_FLAG).apply { strokeWidth = context.dp(2).toFloat() }
    private var kind = Kind.RESUMED
    private var first = false
    private var last = false

    init {
        orientation = VERTICAL
        setPadding(context.dp(16), 0, context.dp(16), 0)
        setWillNotDraw(false)
        addView(hour)
        addView(body, LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    fun bind(entry: Entry, first: Boolean, last: Boolean, open: Boolean) {
        kind = entry.kind
        this.first = first
        this.last = last
        val at = entry.time.atPhoneZone()
        hour.visibility = visibleIf(first)
        hour.text = "${at.hour} 时"
        time.text = at.format(CLOCK)

        // Coming to the front is what one looks for; leaving it stays readable but steps back.
        title.setTextColor(if (kind == Kind.PAUSED || kind == Kind.STOPPED) Palette.MUTED else Palette.INK)
        title.text = if (kind.isApp) entry.label else kind.title
        subtitle.visibility = visibleIf(kind.isApp)
        subtitle.text = listOf(kind.title, entry.activity.substringAfterLast('.')).filter(String::isNotEmpty).joinToString(" · ")

        detail.visibility = visibleIf(open)
        if (open) detail.text = detailOf(entry)
        invalidate()
    }

    private fun detailOf(entry: Entry): CharSequence {
        val text = SpannableStringBuilder()
        kind.meaning?.let { text.append(it).append('\n') }
        val facts = listOf(
            "包名" to entry.packageName,
            "Activity" to entry.activity,
            "发生" to entry.time.atPhoneZone().format(EXACT),
            "毫秒" to entry.time.toString(),
            "入库" to entry.observedAt.atPhoneZone().format(EXACT),
        ).filter { it.second.isNotEmpty() }
        facts.forEachIndexed { index, (name, value) ->
            if (index > 0) text.append('\n')
            text.append(name, ForegroundColorSpan(Palette.MUTED), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE).append("  ").append(value)
        }
        return text
    }

    /** The rail: apps blue, the screen amber, power black; filled when something begins, hollow when it ends. */
    override fun onDraw(canvas: Canvas) {
        val x = (body.left + time.right + context.dp(RAIL)).toFloat()
        val y = body.top + time.top + time.baseline - time.textSize * 0.36f
        canvas.drawLine(x, if (first) y else 0f, x, if (last) y else height.toFloat(), line)

        val radius = context.dp(if (kind == Kind.RESUMED || kind == Kind.SCREEN_ON || kind == Kind.SCREEN_OFF) 5 else 4).toFloat()
        dot.style = Paint.Style.FILL
        dot.color = Palette.PAPER
        canvas.drawCircle(x, y, radius + context.dp(2), dot)
        dot.color = when (kind) {
            Kind.RESUMED -> Palette.APP
            Kind.PAUSED, Kind.STOPPED -> Palette.FAINT
            Kind.STARTUP, Kind.SHUTDOWN -> Palette.INK
            else -> Palette.SCREEN
        }
        if (kind == Kind.RESUMED || kind == Kind.SCREEN_ON || kind == Kind.UNLOCKED || kind == Kind.STARTUP) {
            canvas.drawCircle(x, y, radius, dot)
        } else {
            dot.style = Paint.Style.STROKE
            canvas.drawCircle(x, y, radius - dot.strokeWidth / 2, dot)
        }
    }

    private companion object {
        /** From the time to the rail, and again from the rail to the words. */
        const val RAIL = 14
    }
}
