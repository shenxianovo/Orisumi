package dev.orisumi

import android.app.usage.UsageEvents.Event
import android.app.usage.UsageStatsManager
import android.content.Context
import android.content.pm.PackageManager
import org.json.JSONArray
import org.json.JSONObject

/** Events of the captured kinds, the codes of all others, and the current names of the apps involved. */
fun Context.usage(from: Long, end: Long): String {
    val events = checkNotNull(getSystemService(UsageStatsManager::class.java)!!.queryEvents(from, end))
    val event = Event()
    val rows = JSONArray()
    val uncaptured = sortedSetOf<Int>()
    val apps = sortedSetOf<String>()
    while (events.getNextEvent(event)) {
        if (event.timeStamp !in from until end) continue
        val kind = Kind.byCode[event.eventType]
        if (kind == null) {
            uncaptured.add(event.eventType)
            continue
        }
        val pkg = event.packageName.orEmpty()
        if (pkg.isNotEmpty()) apps.add(pkg)
        rows.put(JSONObject().put("time", event.timeStamp).put("type", kind.name)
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
