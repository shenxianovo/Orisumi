package dev.orisumi

import android.app.AlertDialog
import android.app.DatePickerDialog
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Paint
import android.os.Build
import android.transition.AutoTransition
import android.transition.TransitionManager
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.WindowInsets
import android.widget.Button
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import dev.orisumi.ui.R
import java.time.LocalDate
import java.time.format.DateTimeFormatter

/**
 * The only screen: is capture working, what one day looked like, and whether it reached the computer.
 * Everything shown comes from [show] and [showSync]; which hours are open and the scroll position live here.
 */
internal class DayScreen(private val host: MainActivity) {
    private val side = host.side

    /** The day last asked for, so quick taps on an arrow add up while a day is still being read. */
    private var wanted = LocalDate.now()
    private var day: Day? = null
    /** What the person opened or closed. Untouched, the latest hour in use is open. */
    private val touched = mutableMapOf<Long, Boolean>()

    private val date = host.text(size = 56f, face = Shell.wide, fixed = true)
    private val weekday = host.text(size = 14f, face = Shell.bold)
    private val today = host.text(Shell.phone("today"), 13f, face = Shell.bold)
    private val next = arrow(R.drawable.next, "next_day") { go(wanted.plusDays(1)) }
    private val good = host.text(Shell.code("capturing"), face = Shell.bold)
    private val plate = host.plate()
    private val read = host.text(paint = side.muted)
    private val note = host.prose()
    private val pause = host.act(Shell.phone("pause")) { askToPause() }
    private val first = host.act(first = true)
    private val toggleCapture = host.act()
    private val help = host.row(first, toggleCapture.at(start = 8))
    private val used = Figure(host, Shell.phone("used"))
    private val switches = Figure(host, Shell.phone("switches"))
    private val taps = Figure(host, Shell.phone("taps"))
    private val figures = Figures(host, used, switches, taps)
    private val guide = GuideView(host)
    private val about: List<View>
    private val head: LinearLayout
    private val list = host.column()
    private val scroll = ScrollView(host)
    /** What was put off in the guide is no trouble. It can be taken up again from under the day. */
    private val rest = host.act { host.setUpRest() }
    private val sync = SyncBar(host)
    val root: LinearLayout

    init {
        today.apply {
            setPadding(0, host.dp(8), host.dp(12), host.dp(6))
            accessibleAs(Button::class.java.name)
            setOnClickListener { go(LocalDate.now()) }
        }
        date.accessibleAs(Button::class.java.name)
        date.setOnClickListener { pickDay() }
        val days = host.row(
                date.at(start = -2),
                host.column(today, weekday.at()).at(width = 0, weight = 1f, start = 10),
                arrow(R.drawable.previous, "previous_day") { go(wanted.minusDays(1)) },
                next,
            ).apply { gravity = Gravity.BOTTOM }
        val doing = host.row(good, plate, read.at(width = 0, weight = 1f, start = 8), pause).wide(top = 12).apply { minimumHeight = host.dp(44) }
        about = listOf(days, doing, note)
        head = host.column(
            guide,
            days,
            doing,
            note.wide(top = 2),
            help.wide(top = 10),
            figures.wide(top = 24).apply { visibility = View.INVISIBLE },
        ).apply { setPadding(host.dp(20), host.dp(20), host.dp(20), host.dp(10)) }
        list.setPadding(host.dp(20), host.dp(4), host.dp(20), host.dp(12))
        scroll.apply {
            isVerticalScrollBarEnabled = false
            isVerticalFadingEdgeEnabled = true
            setFadingEdgeLength(host.dp(20))
            addView(host.column(list.at(width = MATCH_PARENT), rest.at(start = 20)).apply { setPadding(0, 0, 0, host.dp(16)) })
        }
        root = host.column()
        root.background = Floor(host)
        arrange(host.resources.configuration)
        root.addView(scroll.at(width = MATCH_PARENT, height = 0, weight = 1f))
        root.addView(sync.at(width = MATCH_PARENT))
        if (Build.VERSION.SDK_INT >= 30) root.setOnApplyWindowInsetsListener { _, insets ->
            val bars = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
            root.setPadding(bars.left, bars.top, bars.right, 0)
            sync.setPadding(0, 0, 0, bars.bottom)
            insets
        }
        showDate()
        showState(null)
        // Known without the store, which takes a moment the first time.
        guide(host.app.left().guide)
    }

    /** On its side the phone has no room for a head that stays in place. */
    fun arrange(configuration: Configuration) {
        val parent = if (configuration.screenHeightDp < 560) list else root
        if (head.parent === parent) return
        (head.parent as? LinearLayout)?.removeView(head)
        parent.addView(head, 0)
        val room = if (parent === list) 0 else host.dp(20)
        head.setPadding(room, host.dp(20), room, host.dp(10))
    }

    fun show(next: Day) {
        val before = day
        val hours = next.hours()
        day = next
        wanted = next.date
        showDate()
        showState(next.state)
        used.set(if (hours.unseen) "—" to "" else Shell.span(next.used))
        switches.set(times(next.switches.toLong().takeUnless { hours.unseen }))
        taps.set(times(next.taps))
        taps.setOnClickListener { host.tell(Shell.phone("taps_not_installed")) }
        taps.isClickable = next.state.taps == TouchProblem.NOT_INSTALLED
        if (before?.date != next.date) {
            touched.clear()
            list.scrollTo(0, 0)
            scroll.scrollTo(0, 0)
        }
        figures.visibility = if (next.state.guide == null) View.VISIBLE else View.GONE
        rest.show(next.now != null && next.state.guide == null && next.state.later.isNotEmpty())
        rest.text = Shell.phone("guide_rest", next.state.later.size.toString())
        wait(false)
        showHours(next, hours)
    }

    private fun times(count: Long?) = if (count == null) "—" to "" else Shell.count(count) to Shell.say("times")

    /** What is on the screen still belongs to another day. */
    private fun wait(waiting: Boolean) {
        figures.alpha = if (waiting) 0.25f else 1f
        for (i in 0 until list.childCount) list.getChildAt(i).let { if (it !== head) it.alpha = figures.alpha }
    }

    fun unavailable(problem: String?) {
        guide(null)
        good.show(false)
        plate.show(true)
        plate.text = Shell.say("unreadable")
        read.text = ""
        pause.show(false)
        help.show(false)
        note.show(true)
        note.text = Shell.phone(problem ?: "no_space")
        if (day?.date == wanted) return
        day = null
        figures.visibility = View.INVISIBLE
        clear()
    }

    private fun clear(from: Int = 0) {
        val offset = if (head.parent === list) 1 else 0
        while (list.childCount > from + offset) list.removeViewAt(list.childCount - 1)
    }

    fun showSync(peers: String?, unreadable: Boolean) = sync.show(peers, unreadable)

    private fun showDate() {
        date.text = "${wanted.monthValue}.${"%02d".format(wanted.dayOfMonth)}"
        val now = LocalDate.now()
        val name = wanted.format(DateTimeFormatter.ofPattern("EEE", Shell.locale))
        weekday.text = if (wanted.year == now.year) name else "$name ${wanted.year}"
        date.contentDescription = "${date.text} ${weekday.text}, ${Shell.phone("pick_day")}"
        today.show(wanted != now)
        next.isEnabled = wanted < now
        next.imageAlpha = if (next.isEnabled) 255 else 90
    }

    private class Help(val plate: String, val note: String, val act: String? = null, val run: () -> Unit = {})

    /** While something is left to set up, that takes the place of the day's own head. */
    private fun guide(now: Guide?) {
        guide.show(now != null)
        about.forEach { it.show(now == null) }
        if (now != null) guide.show(now)
    }

    private fun showState(state: State?) {
        val help = when {
            state == null -> null
            !state.hasAccess -> Help(Shell.phone("no_access"), Shell.phone("no_access_note"), Shell.phone("allow")) { host.open(Step.ACCESS) }
            state.paused -> Help(Shell.phone("paused"), Shell.phone("paused_note"), Shell.phone("resume")) { host.pause(false) }
            else -> captureHelp(state)
        }
        good.show(help == null)
        good.text = if (state == null) Shell.say("reading") else Shell.code("capturing")
        plate.show(help != null)
        plate.text = help?.plate
        read.text = if (state == null || state.paused || !state.hasAccess) "" else state.lastRead?.let { Shell.phone("read_at", Shell.moment(it)) } ?: Shell.phone("not_read")
        note.show(help != null)
        note.text = help?.note
        // Other channels can keep running without usage access.
        this.help.show(help?.act != null)
        first.text = help?.act
        first.setOnClickListener { help?.run?.invoke() }
        toggleCapture.show(state != null && (!state.paused || !state.hasAccess))
        toggleCapture.text = Shell.phone(if (state?.paused == true) "resume" else "pause")
        toggleCapture.setOnClickListener { if (state?.paused == true) host.pause(false) else askToPause() }
        pause.show(state != null && !state.paused && help?.act == null)
        guide(state?.guide)
        if (state?.guide != null) this.help.show(false)
    }

    private fun captureHelp(state: State): Help? {
        val location = state.location.takeUnless { Step.LOCATION in state.later }
        val notifications = state.notifications.takeUnless { Step.NOTIFICATIONS in state.later }
        // Without Shizuku nothing is wrong: taps are an extra, and their figure says what they need.
        val taps = state.taps.takeUnless { it == TouchProblem.NOT_INSTALLED }
        val notes = listOfNotNull(state.problem, location?.let(host::note), notifications?.note, taps?.note)
        if (notes.isEmpty()) return null
        val title = when {
            notes.size > 1 || state.problem != null -> "needs_care"
            location != null -> "no_location"
            notifications != null -> "no_notifications"
            else -> "no_taps"
        }
        val note = notes.joinToString("\n") { Shell.phone(it) }
        if (location != null) {
            val action = if (location == LocationProblem.DISABLED) "open_location" else "allow_location"
            return Help(Shell.phone(title), note, Shell.phone(action)) { host.allowLocation(location) }
        }
        if (notifications != null)
            return Help(Shell.phone(title), note, Shell.phone("allow_notifications")) { host.open(Step.NOTIFICATIONS) }
        return Help(Shell.phone(title), note, when (taps) {
            TouchProblem.NOT_RUNNING -> Shell.phone("open_shizuku")
            TouchProblem.NOT_ALLOWED -> Shell.phone("allow")
            else -> null
        }, host::allowTouch)
    }

    private val NotificationProblem.note get() = when (this) {
        NotificationProblem.NOT_ALLOWED -> "notifications_not_allowed"
        NotificationProblem.NOT_CONNECTED -> "notifications_not_connected"
    }

    private val TouchProblem.note get() = when (this) {
        TouchProblem.NOT_INSTALLED -> "taps_not_installed"
        TouchProblem.NOT_RUNNING -> "taps_not_running"
        TouchProblem.NOT_ALLOWED -> "taps_not_allowed"
        TouchProblem.NOT_STARTED -> "taps_not_started"
    }

    private val List<Hour>.latest get() = firstOrNull { it.uses.isNotEmpty() }

    private fun showHours(day: Day, hours: List<Hour>) {
        val latest = hours.latest
        val offset = if (head.parent === list) 1 else 0
        if (hours.unseen) {
            clear()
            // Without access or while paused the note above says why.
            if (day.state.guide == null && (day.now == null || day.state.hasAccess && !day.state.paused))
                list.addView(host.prose(Shell.phone(if (day.now == null) "empty_day" else "empty_today"), 14f).wide(top = 24))
            return
        }
        hours.forEachIndexed { index, hour ->
            val at = index + offset
            val old = list.getChildAt(at)
            if (hour.quiet) {
                if (old != null) list.removeViewAt(at)
                list.addView(QuietRow(host, hour), at, LinearLayout.LayoutParams(MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT))
            } else {
                val row = old as? HourRow ?: HourRow(host, ::toggle).also {
                    if (old != null) list.removeViewAt(at)
                    list.addView(it, at)
                }
                row.show(day, hour, touched[hour.start] ?: (hour == latest))
            }
        }
        clear(hours.size)
    }

    private fun toggle(hour: Hour) {
        val day = day ?: return
        val hours = day.hours()
        touched[hour.start] = !(touched[hour.start] ?: (hour.start == hours.latest?.start))
        TransitionManager.beginDelayedTransition(list, AutoTransition().apply { duration = 180 })
        showHours(day, hours)
    }

    // What the person does

    /** What happens during a pause is lost for good, so a stray tap must not start one. */
    private fun askToPause() {
        // One clause to a line: the dialog is just too narrow for both, and would leave a single character on the second.
        val note = Shell.phone("paused_note").replaceFirst(Regex("(?<=[，、,]) ?"), "\n")
        AlertDialog.Builder(host).setTitle(Shell.phone("pause_title")).setMessage(note)
            .setPositiveButton(Shell.phone("pause")) { _, _ -> host.pause(true) }.setNegativeButton(Shell.say("cancel"), null).show()
    }

    private fun go(to: LocalDate) {
        if (to > LocalDate.now()) return
        wanted = to
        showDate()
        wait(to != day?.date)
        host.open(to)
    }

    private fun pickDay() = DatePickerDialog(host, { _, year, month, day -> go(LocalDate.of(year, month + 1, day)) },
        wanted.year, wanted.monthValue - 1, wanted.dayOfMonth).apply { datePicker.maxDate = System.currentTimeMillis() }.show()

    private fun arrow(icon: Int, name: String, onTap: () -> Unit) = ImageView(host).apply {
        setImageResource(icon)
        setColorFilter(side.ink)
        scaleType = ImageView.ScaleType.CENTER
        background = host.pressable(0, side.belt.faded(3f))
        contentDescription = Shell.phone(name)
        accessibleAs(Button::class.java.name)
        setOnClickListener { onTap() }
    }.at(width = host.dp(46), height = host.dp(46))
}

/** How far a round has got, as a line in the paint of the present. */
internal class Progress(host: android.content.Context) : View(host) {
    private val fill = Paint().apply { color = Shell.look.now }
    var share: Float = 0f
        set(value) {
            field = value
            invalidate()
        }

    override fun onDraw(canvas: Canvas) = canvas.drawRect(0f, 0f, width * share, height.toFloat(), fill)
}

/** Whether the day reached the computer. The left side opens what there is to know and set. */
private class SyncBar(private val host: MainActivity) : FrameLayout(host) {
    private val app = host.application as Orisumi
    private val side = host.side
    private val title = host.text(size = 14f, face = Shell.bold)
    private val plate = host.plate(size = 12f)
    private val line = host.text(size = 12f, paint = side.muted)
    private val act = host.act()
    private val progress = Progress(host)

    init {
        setBackgroundColor(side.near)
        val left = host.column(title.apply { maxLines = 1; ellipsize = android.text.TextUtils.TruncateAt.END },
            host.row(plate, line.at()).at(top = 4)).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(host.dp(20), host.dp(12), host.dp(12), host.dp(12))
            background = host.pressable(0, side.belt.faded(3f))
            accessibleAs(Button::class.java.name) { Shell.phone("open_sync") }
            setOnClickListener { host.openSync() }
        }
        addView(host.column(
            View(host).apply { setBackgroundColor(side.line) }.at(width = MATCH_PARENT, height = host.dp(1)),
            host.row(left.at(width = 0, weight = 1f), act.at(end = 20)),
        ), LayoutParams(MATCH_PARENT, LayoutParams.WRAP_CONTENT))
        addView(progress, LayoutParams(MATCH_PARENT, host.dp(2)))
    }

    /** [peers] is null until the settings were read, or when they are [unreadable], and empty while sync is off. */
    fun show(peers: String?, unreadable: Boolean) {
        val running = app.progress
        val last = app.lastRound(peers)
        title.text = when {
            !running?.peer.isNullOrEmpty() -> running.peer
            peers.isNullOrEmpty() -> Shell.phone("sync")
            else -> peers.replace(",", ", ")
        }
        val trouble = if (running != null) null else if (unreadable) "sync_unreadable" else last?.trouble?.takeIf { it != "out_stopped" }
        plate.show(trouble != null)
        plate.text = trouble?.let(Shell::phone)
        line.at(start = if (trouble != null) 8 else 0)
        line.text = when {
            running != null -> running.line()
            peers == null -> ""
            peers.isEmpty() -> Shell.phone("sync_off")
            else -> app.lastSent(peers)?.let { Shell.phone("sent_at", Shell.moment(it)) } ?: Shell.phone("not_sent")
        }
        progress.share = running?.fraction ?: 0f
        act.show(running != null || peers != null || unreadable)
        act.text = when {
            running != null -> Shell.phone("stop_sync")
            peers.isNullOrEmpty() -> Shell.phone("set_up")
            else -> Shell.phone("sync_now")
        }
        act.setOnClickListener {
            when {
                app.progress != null -> app.stopSync()
                peers.isNullOrEmpty() -> host.openSync()
                else -> host.withLocalNetwork { if (app.progress == null) app.syncNow(peers.substringBefore(',')) {} }
            }
        }
    }
}

internal fun SyncProgress.line() = when (stage) {
    SyncProgress.Stage.SENDING -> "${Shell.phone(stage.words)} ${(fraction * 100).toInt()}% · ${Shell.phone("records", Shell.count(records))}"
    else -> Shell.phone(stage.words)
}
