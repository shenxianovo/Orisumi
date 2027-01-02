package dev.orisumi

import java.time.LocalDate
import kotlin.math.max
import kotlin.math.min

/** [app] was in front while the phone was in use, empty where that isn't known. */
internal data class Use(val from: Long, val end: Long, val app: String)

/** Not captured and why, or nothing to tell whether the phone was in use: one of the gap_ words. */
internal data class Gap(val from: Long, val end: Long, val reason: String)

internal data class App(val name: String, val paint: Int)

/** What capture is doing. [problem] is one of the problem_ words. */
internal data class State(val hasAccess: Boolean, val paused: Boolean, val lastRead: Long?, val taps: TouchProblem?,
                          val problem: String?, val location: LocationProblem? = null, val notifications: NotificationProblem? = null,
                          val guide: Guide? = null, val later: Set<Step> = emptySet())

/** One day from [start] to [end], known up to [now] when that is today. */
internal data class Day(val date: LocalDate, val start: Long, val end: Long, val now: Long?, val state: State, val uses: List<Use>,
                        val apps: Map<String, App>, val used: Long, val switches: Int, val taps: Long?, val gaps: List<Gap>)

/** One row of a day: an hour, or a stretch of hours without use, [gone] when that is because nothing was captured. */
internal data class Hour(val start: Long, val end: Long, val uses: List<Use>, val gaps: List<Gap>, val gone: String? = null) {
    /** Nothing to show but one word. An hour that was captured in part keeps its belt. */
    val quiet get() = uses.isEmpty() && (gaps.isEmpty() || gone != null)

    /** The uses as they are drawn: a moment without an app in front, as while one opens another, doesn't break a box. */
    fun boxes(): List<Use> = mutableListOf<Use>().also { boxes ->
        for (use in uses) {
            val last = boxes.lastOrNull()
            if (last != null && last.app == use.app && use.from - last.end < JOINED) boxes[boxes.size - 1] = last.copy(end = use.end)
            else boxes.add(use)
        }
    }

    /** Each app's time in this hour and when it first came up, the longest first. */
    fun totals(): List<Use> = uses.groupBy { it.app }.map { (app, all) -> Use(all[0].from, all[0].from + all.sumOf { it.end - it.from }, app) }
        .sortedByDescending { it.end - it.from }
}

private const val HOUR = 3_600_000L
private const val JOINED = 30_000L
/** Seconds without capture, as around an update of the app, are not worth a mark. */
private const val BRIEF = 60_000L

/** Newest first. */
internal fun Day.hours(): List<Hour> {
    val until = min(end, now ?: end)
    val rows = mutableListOf<Hour>()
    for (from in start until until step HOUR) {
        val to = min(from + HOUR, end)
        val seen = uses.map { Use(max(it.from, from), min(it.end, to), it.app) }.filter { it.end > it.from }
        val lost = gaps.map { Gap(max(it.from, from), min(min(it.end, to), until), it.reason) }.filter { it.end - it.from >= BRIEF }
        val gone = if (seen.isEmpty()) lost.firstOrNull { it.end - it.from > min(to, until) - from - BRIEF }?.reason else null
        val last = rows.lastOrNull()
        val row = Hour(from, to, seen, lost, gone)
        if (row.quiet && last != null && last.quiet && last.gone == gone) rows[rows.size - 1] = last.copy(end = to)
        else rows.add(row)
    }
    return rows.reversed()
}

/** Capture had not begun, or never ran. */
internal val List<Hour>.unseen get() = all { it.gone == "none" }
