package dev.orisumi

import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.view.Gravity
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.view.ViewCompat
import androidx.core.view.accessibility.AccessibilityNodeInfoCompat.AccessibilityActionCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.color.MaterialColors
import dev.orisumi.ui.R
import java.time.Instant
import java.time.ZoneId
import java.time.ZonedDateTime
import java.time.format.DateTimeFormatter
import java.util.Locale
import com.google.android.material.R as M

internal val CLOCK: DateTimeFormatter = DateTimeFormatter.ofPattern("HH:mm:ss", Locale.CHINA)
internal val MINUTE: DateTimeFormatter = DateTimeFormatter.ofPattern("HH:mm", Locale.CHINA)
internal val DAY_AND_MINUTE: DateTimeFormatter = DateTimeFormatter.ofPattern("M月d日 HH:mm", Locale.CHINA)
private val EXACT: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS", Locale.CHINA)

internal fun Long.atPhoneZone(): ZonedDateTime = Instant.ofEpochMilli(this).atZone(ZoneId.systemDefault())
internal fun visibleIf(condition: Boolean) = if (condition) View.VISIBLE else View.GONE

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

private val Kind.icon get() = when (this) {
    Kind.SCREEN_ON, Kind.SCREEN_OFF -> R.drawable.screen
    Kind.UNLOCKED -> R.drawable.unlock
    Kind.LOCKED -> R.drawable.lock
    Kind.RESUMED, Kind.PAUSED, Kind.STOPPED -> R.drawable.app
    Kind.STARTUP, Kind.SHUTDOWN -> R.drawable.power
}

/** Something comes up. The others are its end, and step back. */
private val Kind.begins get() = this == Kind.RESUMED || this == Kind.SCREEN_ON || this == Kind.UNLOCKED || this == Kind.STARTUP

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

/** [hour] is set on the first row of an hour. The [zone] is part of what a row shows, and changes on a journey. */
internal data class EventRow(val entry: Entry, val hour: Int?, val open: Boolean, val zone: ZoneId = ZoneId.systemDefault())

/** A day's events, newest first, in groups by the hour. At most one row is open. */
internal class EventRows : ListAdapter<EventRow, EventHolder>(Same) {
    private var events: List<Entry> = emptyList()
    private var icons: Map<String, Bitmap> = emptyMap()
    private var open: Entry? = null

    init {
        // The list comes from another thread. Until then there is no place in it to go back to.
        stateRestorationPolicy = StateRestorationPolicy.PREVENT_WHEN_EMPTY
    }

    fun show(entries: List<Entry>, icons: Map<String, Bitmap>, shown: () -> Unit) {
        events = entries
        this.icons = icons
        submitList(rows(), shown)
    }

    /** Another day has nothing in common with this one. */
    fun clear() {
        open = null
        submitList(null)
    }

    private fun toggle(entry: Entry) {
        open = entry.takeIf { it != open }
        submitList(rows())
    }

    private fun rows(): List<EventRow> {
        var before: Int? = null
        return events.map { entry ->
            val hour = entry.time.atPhoneZone().hour
            EventRow(entry, hour.takeIf { it != before }, entry == open).also { before = hour }
        }
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) =
        EventHolder(LayoutInflater.from(parent.context).inflate(R.layout.event, parent, false)) { toggle(getItem(it).entry) }

    override fun onBindViewHolder(holder: EventHolder, position: Int) =
        getItem(position).let { holder.bind(it, icons[it.entry.packageName]) }

    private object Same : DiffUtil.ItemCallback<EventRow>() {
        override fun areItemsTheSame(old: EventRow, new: EventRow) = old.entry == new.entry
        override fun areContentsTheSame(old: EventRow, new: EventRow) = old == new
        // Opening a row changes it in place instead of fading in another one.
        override fun getChangePayload(old: EventRow, new: EventRow) = Unit
    }
}

internal class EventHolder(view: View, onTap: (Int) -> Unit) : RecyclerView.ViewHolder(view) {
    private val hour: TextView = view.findViewById(R.id.hour)
    private val icon: ImageView = view.findViewById(R.id.icon)
    private val title: TextView = view.findViewById(R.id.title)
    private val subtitle: TextView = view.findViewById(R.id.subtitle)
    private val detail: TextView = view.findViewById(R.id.detail)
    private val time: TextView = view.findViewById(R.id.time)
    private val symbolPadding = (8 * view.resources.displayMetrics.density).toInt()

    private val event: LinearLayout = view.findViewById(R.id.event)

    init {
        event.setOnClickListener {
            bindingAdapterPosition.takeIf { it != RecyclerView.NO_POSITION }?.let(onTap)
        }
    }

    fun bind(row: EventRow, appIcon: Bitmap?) {
        val (entry, startsHour, open) = row
        val kind = entry.kind
        hour.visibility = visibleIf(startsHour != null)
        hour.text = "$startsHour 时"
        time.text = entry.time.atPhoneZone().format(CLOCK)

        title.text = if (kind.isApp) entry.label else kind.title
        title.setTextColor(color(if (kind.begins) M.attr.colorOnSurface else M.attr.colorOnSurfaceVariant))
        subtitle.visibility = visibleIf(kind.isApp)
        subtitle.text = listOf(kind.title, entry.activity.substringAfterLast('.')).filter(String::isNotEmpty).joinToString(" · ")
        detail.visibility = visibleIf(open)
        event.gravity = if (open) Gravity.TOP else Gravity.CENTER_VERTICAL
        detail.text = if (open) detailOf(entry) else null
        ViewCompat.setStateDescription(event, if (open) "已展开" else "已收起")
        ViewCompat.replaceAccessibilityAction(event, AccessibilityActionCompat.ACTION_CLICK, if (open) "收起" else "展开详情", null)
        showIcon(kind, appIcon.takeIf { kind.isApp })
    }

    private fun showIcon(kind: Kind, app: Bitmap?) {
        icon.alpha = if (app != null && !kind.begins) 0.6f else 1f
        val padding = if (app != null) 0 else symbolPadding
        icon.setPadding(padding, padding, padding, padding)
        if (app != null) {
            icon.background = null
            icon.imageTintList = null
            icon.setImageBitmap(app)
            return
        }
        icon.setBackgroundResource(R.drawable.circle)
        icon.backgroundTintList = ColorStateList.valueOf(
            color(if (kind.begins) M.attr.colorTertiaryContainer else M.attr.colorSurfaceContainerHighest))
        icon.imageTintList = ColorStateList.valueOf(
            color(if (kind.begins) M.attr.colorOnTertiaryContainer else M.attr.colorOnSurfaceVariant))
        icon.setImageResource(kind.icon)
    }

    private fun detailOf(entry: Entry): CharSequence {
        val text = SpannableStringBuilder()
        entry.kind.meaning?.let { text.append(it).append('\n') }
        val facts = listOf(
            "包名" to entry.packageName,
            "Activity" to entry.activity,
            "发生" to entry.time.atPhoneZone().format(EXACT),
            "毫秒" to entry.time.toString(),
            "入库" to entry.observedAt.atPhoneZone().format(EXACT),
        ).filter { it.second.isNotEmpty() }
        facts.forEachIndexed { index, (name, value) ->
            if (index > 0) text.append('\n')
            text.append(name, ForegroundColorSpan(color(M.attr.colorOnSurfaceVariant)), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE).append("  ").append(value)
        }
        return text
    }

    private fun color(attribute: Int) = MaterialColors.getColor(itemView, attribute)
}
