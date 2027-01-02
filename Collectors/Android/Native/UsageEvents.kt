package dev.orisumi

import android.app.usage.UsageEvents.Event
import android.app.usage.UsageStatsManager
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import org.json.JSONArray
import org.json.JSONObject

internal fun interactionKind(category: String?, action: String?): String? =
    if (category != "android.media") null else when (action) {
        "start" -> "MEDIA_START"
        "stop" -> "MEDIA_STOP"
        else -> null
    }

/** Events of the captured kinds, the codes of all others, and the current names of the apps involved. */
fun Context.usage(from: Long, end: Long): String {
    val events = checkNotNull(getSystemService(UsageStatsManager::class.java)!!.queryEvents(from, end))
    val event = Event()
    val rows = JSONArray()
    val uncaptured = sortedSetOf<Int>()
    val apps = sortedSetOf<String>()
    while (events.getNextEvent(event)) {
        if (event.timeStamp !in from until end) continue
        val type = Kind.byCode[event.eventType]?.name ?: if (Build.VERSION.SDK_INT >= 35 && event.eventType == Event.USER_INTERACTION) {
            try {
                val extras = event.extras
                interactionKind(extras.getString(UsageStatsManager.EXTRA_EVENT_CATEGORY), extras.getString(UsageStatsManager.EXTRA_EVENT_ACTION))
            } catch (_: RuntimeException) {
                null
            }
        } else null
        if (type == null) {
            uncaptured.add(event.eventType)
            continue
        }
        val pkg = event.packageName.orEmpty()
        if (pkg.isNotEmpty()) apps.add(pkg)
        rows.put(JSONObject().put("time", event.timeStamp).put("type", type)
            .put("packageName", pkg).put("activity", event.className.orEmpty()))
    }
    val names = JSONObject()
    for (pkg in apps) names.put(pkg, appName(pkg) ?: JSONObject.NULL)
    return JSONObject().put("events", rows).put("uncaptured", JSONArray(uncaptured)).put("apps", names).toString()
}

/** Null when the app is gone or hidden from this one. */
@Suppress("DEPRECATION")
fun Context.appName(pkg: String): String? = try {
    packageManager.getApplicationInfo(pkg, 0).loadLabel(packageManager).toString()
} catch (_: PackageManager.NameNotFoundException) {
    null
}

enum class Kind(val code: Int) {
    SCREEN_ON(Event.SCREEN_INTERACTIVE), SCREEN_OFF(Event.SCREEN_NON_INTERACTIVE),
    UNLOCKED(Event.KEYGUARD_HIDDEN), LOCKED(Event.KEYGUARD_SHOWN),
    RESUMED(Event.ACTIVITY_RESUMED), PAUSED(Event.ACTIVITY_PAUSED), STOPPED(Event.ACTIVITY_STOPPED),
    STARTUP(Event.DEVICE_STARTUP), SHUTDOWN(Event.DEVICE_SHUTDOWN);

    companion object {
        val byCode = entries.associateBy { it.code }
    }
}
