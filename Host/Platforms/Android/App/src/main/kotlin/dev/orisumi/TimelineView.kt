package dev.orisumi

import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.updatePadding
import androidx.recyclerview.widget.ConcatAdapter
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout
import com.google.android.material.appbar.AppBarLayout
import com.google.android.material.appbar.MaterialToolbar
import com.google.android.material.chip.Chip
import com.google.android.material.chip.ChipGroup
import com.google.android.material.color.MaterialColors
import com.google.android.material.datepicker.CalendarConstraints
import com.google.android.material.datepicker.DateValidatorPointBackward
import com.google.android.material.datepicker.MaterialDatePicker
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.progressindicator.LinearProgressIndicator
import dev.orisumi.ui.R
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale
import androidx.appcompat.R as A
import com.google.android.material.R as M

/**
 * The only screen: is capture working, and what happened on one day.
 * Everything shown comes from [render]; the filter, the open row and the scroll position live here and survive it.
 */
class TimelineView(
    private val host: AppCompatActivity,
    private val onDay: (LocalDate) -> Unit,
    private val onRefresh: () -> Unit,
    private val onAccess: () -> Unit,
    private val onTouch: () -> Unit,
    private val onPauseChanged: (Boolean) -> Unit,
    private val onSync: () -> Unit,
) {
    private enum class Filter(val chip: Int, val title: String) {
        ALL(R.id.filter_all, "全部"), SCREEN(R.id.filter_screen, "屏幕"), APP(R.id.filter_app, "应用");

        fun accepts(kind: Kind) = this == ALL || (this == APP) == kind.isApp
    }

    private var shown: Timeline? = null
    private var filter = Filter.ALL

    /** The day last asked for, so quick taps on an arrow add up while a day is still being read. */
    private var wanted = LocalDate.now()

    val root: View = host.layoutInflater.inflate(R.layout.main, null)
    private val bar: AppBarLayout = root.findViewById(R.id.bar)
    private val toolbar: MaterialToolbar = root.findViewById(R.id.toolbar)
    private val refresh = toolbar.menu.findItem(R.id.refresh)
    private val pause = toolbar.menu.findItem(R.id.pause)
    private val date: Button = root.findViewById(R.id.date)
    private val nextDay: View = root.findViewById(R.id.next_day)
    private val backToToday: Button = root.findViewById(R.id.today)
    private val syncing: LinearProgressIndicator = root.findViewById(R.id.syncing)
    private val pull: SwipeRefreshLayout = root.findViewById(R.id.pull)
    private val list: RecyclerView = root.findViewById(R.id.list)
    private val places = LinearLayoutManager(host)
    private val notices = Notices(onAccess, onTouch) { onPauseChanged(false) }
    private val rows = EventRows()

    init {
        toolbar.title = host.appName(host.packageName)
        toolbar.subtitle = "正在读取…"
        toolbar.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                R.id.open_sync -> onSync()
                R.id.refresh -> startRefresh()
                R.id.pause -> togglePause()
            }
            true
        }
        refresh.isEnabled = false
        pause.isEnabled = false

        root.findViewById<View>(R.id.previous_day).setOnClickListener { go(wanted.minusDays(1)) }
        date.setOnClickListener { pickDay() }
        nextDay.setOnClickListener { go(wanted.plusDays(1)) }
        canGoOn(false)
        backToToday.setOnClickListener { go(LocalDate.now()) }
        // The picker outlives this view when the system switches between light and dark.
        @Suppress("UNCHECKED_CAST")
        (host.supportFragmentManager.findFragmentByTag(PICKER) as? MaterialDatePicker<Long>)?.let(::follow)

        root.findViewById<ChipGroup>(R.id.filters).setOnCheckedStateChangeListener { _, checked ->
            filter = Filter.entries.first { it.chip == checked.single() }
            val before = topEntry()
            shown?.let { showEvents(it) { before?.let(::returnTo) } }
        }

        pull.setOnRefreshListener { onRefresh() }
        pull.setColorSchemeColors(MaterialColors.getColor(pull, A.attr.colorPrimary))
        pull.setProgressBackgroundColorSchemeColor(MaterialColors.getColor(pull, M.attr.colorSurfaceContainerHigh))
        pull.isEnabled = false

        list.layoutManager = places
        list.adapter = ConcatAdapter(notices, rows)
        ViewCompat.setOnApplyWindowInsetsListener(root) { _, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            root.updatePadding(left = bars.left, right = bars.right)
            list.updatePadding(bottom = bars.bottom)
            insets
        }
    }

    fun unavailable() {
        toolbar.subtitle = "无法读取本地记录"
        warn(true)
        canRefresh(true)
        pause.isEnabled = false
        notices.show(Notices.State(problem = "请检查手机的剩余空间，再下拉刷新。"))
        bringToTop()
    }

    fun render(state: Timeline) {
        val before = shown
        shown = state
        wanted = state.day

        toolbar.subtitle = statusText(state)
        warn(state.needsCare)
        canRefresh(state.hasAccess && !state.paused)
        pause.title = if (state.paused) "恢复采集" else "暂停采集"
        pause.isEnabled = state.hasAccess || state.paused

        val today = LocalDate.now()
        val name = state.day.format(if (state.day.year == today.year) DAY else DAY_WITH_YEAR)
        date.text = if (state.day == today) "今天 · $name" else name
        date.contentDescription = "${date.text}，选择日期"
        canGoOn(state.day < today)
        backToToday.visibility = visibleIf(state.day != today)
        for (each in Filter.entries)
            root.findViewById<Chip>(each.chip).text = "${each.title} ${state.events.count { each.accepts(it.kind) }}"

        if (before != null && before.day != state.day) {
            rows.clear()
            list.scrollToPosition(0)
        }
        showEvents(state)
        // The status and the notice may both be out of sight, far down the list.
        if (before != null && !before.needsCare && state.needsCare) bringToTop()
    }

    fun showSyncing(running: Boolean) = if (running) syncing.show() else syncing.hide()

    // What is shown

    private val Timeline.needsCare get() = !hasAccess || paused || problem != null || touchProblem != null

    private fun warn(needed: Boolean) = toolbar.setSubtitleTextColor(
        MaterialColors.getColor(toolbar, if (needed) A.attr.colorError else M.attr.colorOnSurfaceVariant))

    private fun bringToTop() {
        bar.setExpanded(true)
        list.scrollToPosition(0)
    }

    private fun statusText(state: Timeline): String {
        val line = when {
            !state.hasAccess -> return "未授权，没有在采集"
            state.paused -> return "采集已暂停"
            state.problem != null -> "采集需要留意"
            state.touchProblem != null -> "点击没有在记录"
            state.lastRead == null -> "已开启，等待新事件"
            else -> "采集正常"
        }
        val read = state.lastRead?.atPhoneZone() ?: return line
        return "$line · ${read.format(if (read.toLocalDate() == LocalDate.now()) CLOCK else DAY_AND_MINUTE)} 读取"
    }

    /** The list holds its place by itself when newer events arrive above it. */
    private fun showEvents(state: Timeline, shown: () -> Unit = {}) {
        val events = state.events.filter { filter.accepts(it.kind) }
        notices.show(Notices.State(
            noAccess = !state.hasAccess,
            paused = state.paused,
            problem = state.problem,
            touch = state.touchProblem.takeIf { state.hasAccess && !state.paused },
            gaps = state.interruptions.joinToString("\n") {
                fun at(ms: Long) = ms.atPhoneZone().let { time ->
                    time.format(if (time.toLocalDate() == state.day) MINUTE else DAY_AND_MINUTE)
                }
                "${at(it.from)} – ${at(it.end)}  ${it.reason}"
            },
            empty = if (events.isEmpty()) emptyText(state) else "",
        ))
        rows.show(events, state.icons, shown)
    }

    /** The first event in view and how far down it is, or null at the top of the list. */
    private fun topEntry(): Pair<Entry, Int>? {
        val position = places.findFirstVisibleItemPosition()
        if (position < 1) return null
        return rows.currentList[position - 1].entry to (places.findViewByPosition(position)?.top ?: 0)
    }

    /** Another filter can leave none of the events that were in view. The time stays. */
    private fun returnTo(before: Pair<Entry, Int>) {
        val index = rows.currentList.indexOfFirst { it.entry.time <= before.first.time }
        val position = if (index < 0) rows.itemCount else index + 1
        places.scrollToPositionWithOffset(position, before.second)
    }

    private fun emptyText(state: Timeline) = when {
        state.events.isNotEmpty() -> "这一天没有${filter.title}事件"
        state.day != LocalDate.now() -> "这一天没有记录\n可能当时没有采集，不代表没用过手机"
        !state.hasAccess || state.paused -> ""
        else -> "今天还没有记录\n切换应用或锁屏后，回到这里查看新事件"
    }

    private fun canGoOn(can: Boolean) {
        nextDay.isEnabled = can
        nextDay.alpha = if (can) 1f else 0.38f
    }

    private fun canRefresh(can: Boolean) {
        pull.isRefreshing = false
        pull.isEnabled = can
        refresh.isEnabled = can
    }

    // What the person does

    private fun startRefresh() {
        pull.isRefreshing = true
        onRefresh()
    }

    /** What happens during a pause is lost for good, so a stray tap must not start one. */
    private fun togglePause() {
        if (shown?.paused == true) return onPauseChanged(false)
        MaterialAlertDialogBuilder(host)
            .setTitle("暂停采集？")
            .setMessage("暂停期间的点击、屏幕和应用事件不会记录，恢复后也不补采。已有记录不受影响。")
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
        if (host.supportFragmentManager.findFragmentByTag(PICKER) != null) return
        val today = LocalDate.now().asPicked()
        MaterialDatePicker.Builder.datePicker()
            .setTitleText("选择日期")
            .setSelection(wanted.asPicked())
            .setCalendarConstraints(CalendarConstraints.Builder().setEnd(today).setValidator(DateValidatorPointBackward.before(today)).build())
            .build()
            .also(::follow)
            .show(host.supportFragmentManager, PICKER)
    }

    private fun follow(picker: MaterialDatePicker<Long>) {
        picker.addOnPositiveButtonClickListener { go(Instant.ofEpochMilli(it).atZone(ZoneOffset.UTC).toLocalDate()) }
    }

    /** The picker takes a day as its midnight in UTC. */
    private fun LocalDate.asPicked() = atStartOfDay(ZoneOffset.UTC).toInstant().toEpochMilli()

    private companion object {
        const val PICKER = "day"
        val DAY: DateTimeFormatter = DateTimeFormatter.ofPattern("M月d日 EEE", Locale.CHINA)
        val DAY_WITH_YEAR: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy年M月d日 EEE", Locale.CHINA)
    }
}

private val TouchProblem.advice get() = when (this) {
    TouchProblem.NOT_INSTALLED -> "读触摸屏要借助 Shizuku。装好并启动它，再回到这里。"
    TouchProblem.NOT_RUNNING -> "Shizuku 没在运行，手机重启后要重新启动它。在它的应用里用无线调试启动，或者接上电脑启动。"
    TouchProblem.NOT_ALLOWED -> "授权后会记录全屏点击的坐标和按住时长，包括锁屏和输入法。应用退出后仍会记录。可在右上角菜单暂停采集。"
    TouchProblem.NOT_STARTED -> "Shizuku 没能启动读触摸屏的程序。下拉刷新会再试一次。"
}

private val TouchProblem.action get() = when (this) {
    TouchProblem.NOT_RUNNING -> "打开 Shizuku"
    TouchProblem.NOT_ALLOWED -> "去授权"
    TouchProblem.NOT_INSTALLED, TouchProblem.NOT_STARTED -> null
}

/** The one item above the events: what is wrong, what is missing, or that there is nothing. */
private class Notices(private val onAccess: () -> Unit, private val onTouch: () -> Unit, private val onResume: () -> Unit) : RecyclerView.Adapter<Notices.Holder>() {
    data class State(val noAccess: Boolean = false, val paused: Boolean = false, val problem: String? = null,
                     val touch: TouchProblem? = null,
                     val gaps: String = "", val empty: String = "")

    class Holder(view: View) : RecyclerView.ViewHolder(view)

    private var state = State()

    fun show(next: State) {
        if (next == state) return
        state = next
        notifyItemChanged(0, Unit)
    }

    override fun getItemCount() = 1

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val view = LayoutInflater.from(parent.context).inflate(R.layout.notices, parent, false)
        view.findViewById<View>(R.id.grant).setOnClickListener { onAccess() }
        view.findViewById<View>(R.id.allow_touch).setOnClickListener { onTouch() }
        view.findViewById<View>(R.id.resume).setOnClickListener { onResume() }
        return Holder(view)
    }

    override fun onBindViewHolder(holder: Holder, position: Int) {
        fun set(notice: Int, visible: Boolean, text: Int = 0, words: String? = null) {
            holder.itemView.findViewById<View>(notice).visibility = visibleIf(visible)
            if (text != 0) holder.itemView.findViewById<TextView>(text).text = words
        }
        set(R.id.no_access, state.noAccess)
        set(R.id.paused, state.paused)
        set(R.id.problem, state.problem != null, R.id.problem_text, state.problem)
        set(R.id.no_touch, state.touch != null, R.id.no_touch_text, state.touch?.advice)
        set(R.id.allow_touch, state.touch?.action != null, R.id.allow_touch, state.touch?.action)
        set(R.id.gaps, state.gaps.isNotEmpty(), R.id.gaps_text, state.gaps)
        set(R.id.empty, state.empty.isNotEmpty(), R.id.empty, state.empty)
    }
}
