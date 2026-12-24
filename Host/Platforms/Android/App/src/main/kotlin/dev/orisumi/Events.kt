package dev.orisumi

import android.graphics.Bitmap
import java.time.LocalDate

data class Entry(val time: Long, val kind: Kind, val packageName: String, val activity: String,
                 val label: String, val observedAt: Long)

data class Interruption(val from: Long, val end: Long, val reason: String)

/** [icons] has the apps of [events] that are installed and visible to this one, by package name. */
data class Timeline(val day: LocalDate, val events: List<Entry>, val icons: Map<String, Bitmap>, val hasAccess: Boolean,
                    val paused: Boolean, val touchProblem: TouchProblem?, val lastRead: Long?, val interruptions: List<Interruption>,
                    val problem: String?)
