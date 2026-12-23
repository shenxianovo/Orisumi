package dev.orisumi

import java.time.LocalDate

data class Entry(val time: Long, val kind: Kind, val packageName: String, val activity: String,
                 val label: String, val observedAt: Long)

data class Interruption(val from: Long, val end: Long, val reason: String)

data class Timeline(val day: LocalDate, val events: List<Entry>, val hasAccess: Boolean,
                    val paused: Boolean, val lastRead: Long?, val interruptions: List<Interruption>,
                    val problem: String?)

