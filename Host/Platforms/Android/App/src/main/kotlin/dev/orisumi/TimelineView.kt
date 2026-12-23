package dev.orisumi

import android.app.Activity
import android.app.AlertDialog
import android.app.DatePickerDialog
import android.content.Context
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.graphics.drawable.StateListDrawable
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.ScrollView
import android.widget.TextView
import java.time.LocalDate
import java.time.format.DateTimeFormatter
import java.util.Locale

/**
 * The only screen: is capture working, and what happened on one day.
 * Everything shown comes from [render]; the filter, the open row and the scroll position live here and survive it.
 */
class TimelineView(
    private val host: Activity,
    private val onDay: (LocalDate) -> Unit,
    private val onRefresh: () -> Unit,
    private val onAccess: () -> Unit,
    private val onPauseChanged: (Boolean) -> Unit,
    private val onSync: () -> Unit,
) {
    private enum class Filter(val title: String) {
        ALL("全部"), SCREEN("屏幕"), APP("应用");

        fun accepts(kind: Kind) = this == ALL || (this == APP) == kind.isApp
    }

    private var shown: Timeline? = null
    private var filter = Filter.ALL

    /** The day last asked for, so quick taps on an arrow add up while a day is still being read. */
    private var wanted = LocalDate.now()

    private val icon = ImageView(host).apply { setImageDrawable(host.applicationInfo.loadIcon(host.packageManager)) }
    private val status = host.text(13f, Palette.MUTED).apply {
        text = "正在读取…"
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val refresh = button("刷新") { startRefresh() }.apply { isEnabled = false }
    private val pause = button("暂停") { togglePause() }.apply { isEnabled = false }

    private val date = button("") { pickDay() }.apply { textSize = 18f }
    private val nextDay = button("›") { go(wanted.plusDays(1)) }.apply { textSize = 24f; contentDescription = "后一天" }
    private val backToToday = button("今天") { go(LocalDate.now()) }.apply { contentDescription = "回到今天" }

    private val tabs = Filter.entries.associateWith(::tab)

    private val access = accessNotice()
    private val history = host.text(13f, Palette.MUTED).apply {
        setPadding(0, host.dp(8), 0, 0)
    }
    private val problem = host.text(14f, Palette.ALERT).apply {
        background = host.rounded(Palette.ALERT_TINT, 12)
        setPadding(host.dp(14), host.dp(12), host.dp(14), host.dp(12))
    }
    private val empty = host.text(14f, Palette.MUTED).apply {
        gravity = Gravity.CENTER
        setPadding(host.dp(16), host.dp(48), host.dp(16), host.dp(48))
    }

    private val rows = EventRows(host)
    private val list = ListView(host).apply {
        divider = null
        isFastScrollEnabled = true
        clipToPadding = false
        setPadding(0, 0, 0, host.dp(32))
        addHeaderView(notices(), null, false)
        adapter = rows
        setOnItemClickListener { _, _, position, _ -> (getItemAtPosition(position) as? Entry)?.let(rows::toggle) }
    }
    private val controls = ScrollView(host).apply { addView(controlColumn()) }

    private val frame: LinearLayout = object : LinearLayout(host) {
        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            arrange(newConfig)
        }
    }
    val root: View get() = frame

    init {
        frame.setBackgroundColor(Palette.PAPER)
        arrange(host.resources.configuration)
        frame.addView(controls)
        frame.addView(list)
    }

    fun unavailable() {
        status.text = "无法打开本地记录"
        refresh.text = "重试"
        refresh.isEnabled = true
        pause.isEnabled = false
        problem.text = "无法读取采集状态，请检查手机的剩余空间。"
        problem.visibility = View.VISIBLE
        list.setSelection(0)
    }

    fun render(state: Timeline) {
        val before = shown
        shown = state
        wanted = state.day

        refresh.text = "刷新"
        refresh.isEnabled = state.hasAccess && !state.paused
        pause.text = if (state.paused) "恢复" else "暂停"
        pause.contentDescription = if (state.paused) "恢复采集" else "暂停采集"
        pause.isEnabled = state.hasAccess || state.paused
        status.text = statusText(state)

        val today = LocalDate.now()
        val name = state.day.format(if (state.day.year == today.year) DAY else DAY_WITH_YEAR)
        date.text = if (state.day == today) "今天 · $name" else name
        date.contentDescription = "${date.text}，选择日期"
        nextDay.isEnabled = state.day < today
        backToToday.visibility = visibleIf(state.day != today)

        access.visibility = visibleIf(!state.hasAccess)
        problem.visibility = visibleIf(state.problem != null)
        problem.text = state.problem.orEmpty()
        history.visibility = visibleIf(state.interruptions.isNotEmpty())
        history.text = state.interruptions.joinToString("\n") {
            fun at(ms: Long) = ms.atPhoneZone().let { time ->
                time.format(if (time.toLocalDate() == state.day) CLOCK else DAY_AND_MINUTE)
            }
            "${at(it.from)} – ${at(it.end)}  ${it.reason}"
        }
        for ((each, tab) in tabs) tab.text = "${each.title} ${state.events.count { each.accepts(it.kind) }}"

        if (before == null || before.day != state.day) {
            rows.open = null
            showEvents(state, keepPlace = false)
        } else if (before.events != state.events) {
            showEvents(state, keepPlace = true)
        }
        showEmpty(state)
    }

    // What is shown

    private fun statusText(state: Timeline): CharSequence {
        val (line, color) = when {
            !state.hasAccess -> "未授权，没有在采集" to Palette.ALERT
            state.paused -> "采集已暂停" to Palette.SCREEN
            state.problem != null -> "采集需要留意" to Palette.ALERT
            state.lastRead == null -> "已开启，等待新事件" to Palette.GOOD
            else -> "采集正常" to Palette.GOOD
        }
        val read = state.lastRead?.let {
            val at = it.atPhoneZone()
            "\n最近读取 " + at.format(if (at.toLocalDate() == LocalDate.now()) CLOCK else DAY_AND_MINUTE)
        }.orEmpty()
        return SpannableStringBuilder()
            .append("● ", ForegroundColorSpan(color), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            .append(line, ForegroundColorSpan(Palette.INK), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            .append(read)
    }

    private fun showEmpty(state: Timeline) {
        empty.visibility = visibleIf(rows.isEmpty)
        empty.text = when {
            state.events.isNotEmpty() -> "这一天没有${filter.title}事件"
            state.day != LocalDate.now() -> "这一天没有记录\n可能当时没有采集，不代表没用过手机"
            !state.hasAccess -> ""
            state.paused -> "采集已暂停，今天没有记录"
            else -> "今天还没有记录\n切换应用或锁屏后，回到这里查看新事件"
        }
    }

    /** With [keepPlace], what the person was looking at stays put when newer events arrive above it or the filter changes. */
    private fun showEvents(state: Timeline, keepPlace: Boolean) {
        val anchor = if (keepPlace && list.canScrollVertically(-1)) topEntry() else null
        val events = state.events.filter { filter.accepts(it.kind) }
        rows.show(events)

        val same = anchor?.let { (entry, _) -> events.indexOf(entry) } ?: -1
        val index = if (same >= 0 || anchor == null) same else events.indexOfFirst { it.time <= anchor.first.time }
        when {
            anchor == null || events.isEmpty() -> list.setSelection(0)
            index < 0 -> list.setSelection(list.headerViewsCount + events.lastIndex)
            else -> list.setSelectionFromTop(list.headerViewsCount + index, anchor.second)
        }
    }

    private fun topEntry(): Pair<Entry, Int>? = (0 until list.childCount).firstNotNullOfOrNull { child ->
        val position = list.firstVisiblePosition + child
        val entry = if (position < list.adapter.count) list.getItemAtPosition(position) as? Entry else null
        entry?.let { it to list.getChildAt(child).top }
    }

    // What the person does

    private fun choose(chosen: Filter) {
        filter = chosen
        val state = shown ?: return
        showEvents(state, keepPlace = true)
        showEmpty(state)
    }

    private fun startRefresh() {
        refresh.text = "读取中"
        refresh.isEnabled = false
        onRefresh()
    }

    /** What happens during a pause is lost for good, so a stray tap must not start one. */
    private fun togglePause() {
        if (shown?.paused == true) return onPauseChanged(false)
        AlertDialog.Builder(host)
            .setTitle("暂停采集？")
            .setMessage("暂停期间的屏幕和应用事件不会记录，恢复后也不补采。已有记录不受影响。")
            .setPositiveButton("暂停") { _, _ -> onPauseChanged(true) }
            .setNegativeButton("取消", null)
            .show()
    }

    private fun go(day: LocalDate) {
        if (day > LocalDate.now()) return
        wanted = day
        onDay(day)
    }

    private fun pickDay() {
        DatePickerDialog(
            host,
            { _, year, month, day -> go(LocalDate.of(year, month + 1, day)) },
            wanted.year, wanted.monthValue - 1, wanted.dayOfMonth,
        ).apply { datePicker.maxDate = System.currentTimeMillis() }.show()
    }

    // How it is built

    /** Lying on its side a phone is too low to stack the controls above the list. */
    private fun arrange(config: Configuration) {
        val beside = config.screenWidthDp >= 600 && config.screenWidthDp > config.screenHeightDp
        frame.orientation = if (beside) LinearLayout.HORIZONTAL else LinearLayout.VERTICAL
        // Three buttons and the status need the icon's room in a narrow column.
        icon.visibility = visibleIf(!beside && config.screenWidthDp >= 360)
        controls.layoutParams =
            if (beside) LinearLayout.LayoutParams(host.dp(320), MATCH_PARENT)
            else LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT)
        list.layoutParams =
            if (beside) LinearLayout.LayoutParams(0, MATCH_PARENT, 1f)
            else LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f)
    }

    private fun controlColumn() = LinearLayout(host).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(host.dp(16), host.dp(8), host.dp(16), host.dp(8))
        addView(header(), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(dayBar(), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(filterBar(), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    private fun header(): View {
        val words = LinearLayout(host).apply {
            orientation = LinearLayout.VERTICAL
            addView(host.text(17f, bold = true).apply { text = host.appName(host.packageName) })
            addView(status)
        }
        val identity = LinearLayout(host).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(icon, LinearLayout.LayoutParams(host.dp(40), host.dp(40)).apply { marginEnd = host.dp(10) })
            addView(words, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
        }
        val actions = LinearLayout(host).apply {
            addView(refresh)
            addView(pause)
            addView(button("同步") { onSync() }.apply { contentDescription = "同步设置" })
        }
        // Large type leaves no room for the status next to the buttons.
        val stacked = host.resources.configuration.fontScale >= 1.3f
        return LinearLayout(host).apply {
            orientation = if (stacked) LinearLayout.VERTICAL else LinearLayout.HORIZONTAL
            gravity = if (stacked) Gravity.START else Gravity.CENTER_VERTICAL
            addView(
                identity,
                if (stacked) LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT)
                else LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f),
            )
            addView(actions, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
        }
    }

    private fun dayBar() = LinearLayout(host).apply {
        gravity = Gravity.CENTER_VERTICAL
        addView(button("‹") { go(wanted.minusDays(1)) }.apply { textSize = 24f; contentDescription = "前一天" })
        addView(date, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
        addView(backToToday)
        addView(nextDay)
        nextDay.isEnabled = false
        backToToday.visibility = View.GONE
    }

    private fun filterBar() = RadioGroup(host).apply {
        orientation = LinearLayout.HORIZONTAL
        background = host.rounded(Palette.WELL, 12)
        setPadding(host.dp(3), host.dp(3), host.dp(3), host.dp(3))
        for (tab in tabs.values) addView(tab, RadioGroup.LayoutParams(0, WRAP_CONTENT, 1f))
        check(tabs.getValue(filter).id)
        setOnCheckedChangeListener { _, id -> choose(tabs.entries.first { it.value.id == id }.key) }
    }

    private fun tab(each: Filter) = RadioButton(host, null, 0, 0).apply {
        id = View.generateViewId()
        text = each.title
        textSize = 14f
        fontFeatureSettings = "tnum"
        gravity = Gravity.CENTER
        minHeight = host.dp(48)
        isClickable = true
        setTextColor(ColorStateList(
            arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf()),
            intArrayOf(Palette.INK, Palette.MUTED),
        ))
        background = host.ripple(StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_checked), host.rounded(Color.WHITE, 10))
        })
    }

    private fun notices() = LinearLayout(host).apply {
        orientation = LinearLayout.VERTICAL
        // Never of no height: the list would not count it as reached, and not know it is at its top.
        setPadding(0, host.dp(4), 0, 0)
        for (notice in listOf(access, problem, history)) {
            notice.visibility = View.GONE
            addView(notice, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply {
                setMargins(host.dp(16), host.dp(8), host.dp(16), host.dp(4))
            })
        }
        empty.visibility = View.GONE
        addView(empty, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    private fun accessNotice() = LinearLayout(host).apply {
        orientation = LinearLayout.VERTICAL
        background = host.rounded(Palette.APP_TINT, 12)
        setPadding(host.dp(14), host.dp(14), host.dp(14), host.dp(14))
        addView(host.text(16f, bold = true).apply { text = "需要「使用情况访问权限」" })
        addView(host.text(14f, Palette.MUTED).apply {
            text = "只读取屏幕状态和应用切换的记录，不读取屏幕上的内容。数据存在这台手机，开启同步后才会发给其他设备。\n授权前不会采集，已有记录仍可查看。"
            setPadding(0, host.dp(6), 0, host.dp(12))
        })
        addView(button("去授权") { onAccess() }.apply {
            setTextColor(Color.WHITE)
            background = host.ripple(host.rounded(Palette.APP, 10))
            setPadding(host.dp(20), 0, host.dp(20), 0)
        }, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
    }

    /** A real Button, so screen readers call it one, without the theme's look. */
    private fun button(label: String, onClick: () -> Unit): Button = Button(host, null, 0, 0).apply {
        text = label
        textSize = 14f
        typeface = MEDIUM
        gravity = Gravity.CENTER
        minWidth = host.dp(48)
        minHeight = host.dp(48)
        setPadding(host.dp(8), 0, host.dp(8), 0)
        setTextColor(ColorStateList(
            arrayOf(intArrayOf(-android.R.attr.state_enabled), intArrayOf()),
            intArrayOf(Palette.FAINT, Palette.INK),
        ))
        background = host.ripple(null)
        setOnClickListener { onClick() }
    }

    private companion object {
        val DAY: DateTimeFormatter = DateTimeFormatter.ofPattern("M月d日 EEE", Locale.CHINA)
        val DAY_WITH_YEAR: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy年M月d日 EEE", Locale.CHINA)
        val DAY_AND_MINUTE: DateTimeFormatter = DateTimeFormatter.ofPattern("M月d日 HH:mm", Locale.CHINA)
    }
}

internal object Palette {
    /** The same as windowBackground in styles.xml, which shows behind the system bars. */
    const val PAPER = 0xFFF8FAFC.toInt()
    const val WELL = 0xFFE9EEF4.toInt()
    const val LINE = 0xFFD6DDE6.toInt()
    const val INK = 0xFF17191C.toInt()
    const val MUTED = 0xFF646A72.toInt()
    const val FAINT = 0xFFA3A8AE.toInt()
    const val APP = 0xFF125FC3.toInt()
    const val APP_TINT = 0xFFE4EEFB.toInt()
    const val SCREEN = 0xFFE09A1A.toInt()
    const val GOOD = 0xFF2B9A66.toInt()
    const val ALERT = 0xFFC23A20.toInt()
    const val ALERT_TINT = 0xFFFCECE7.toInt()
}

private val MEDIUM: Typeface = Typeface.create(Typeface.DEFAULT, 600, false)

internal fun visibleIf(condition: Boolean) = if (condition) View.VISIBLE else View.GONE

internal fun Context.dp(value: Int) = Math.round(value * resources.displayMetrics.density)

internal fun Context.text(size: Float, color: Int = Palette.INK, bold: Boolean = false) = TextView(this).apply {
    textSize = size
    setTextColor(color)
    fontFeatureSettings = "tnum"
    if (bold) typeface = MEDIUM
}

private fun Context.rounded(color: Int, radius: Int) = GradientDrawable().apply {
    setColor(color)
    cornerRadius = dp(radius).toFloat()
}

private fun Context.ripple(content: Drawable?) =
    RippleDrawable(ColorStateList.valueOf(0x1F17191C), content, rounded(Color.WHITE, 10))
