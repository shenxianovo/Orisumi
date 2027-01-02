package dev.orisumi

import android.app.AppOpsManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.os.Process
import android.provider.Settings
import android.view.Gravity
import android.widget.LinearLayout

/** What a new installation still needs, in the order it is asked for. */
internal enum class Step { ACCESS, BATTERY, AUTOSTART, LOCATION, NOTIFICATIONS }

/** What is left to set up: the [guide] to show now, and what the person put [later]. */
internal data class Left(val guide: Guide?, val later: Set<Step>)

/** The step to take now, as [number] of [count]. */
internal data class Guide(val step: Step, val number: Int, val count: Int) {
    /** Its phones answer the battery request with a page of their own. */
    val onXiaomi get() = count == Step.entries.size

    companion object {
        /** [open] are the steps of [all] the phone hasn't allowed yet, [answered] those the person put off or said are done. */
        fun of(all: List<Step>, open: Set<Step>, answered: Set<Step>): Guide? =
            all.firstOrNull { it in open && it !in answered }?.let { Guide(it, all.indexOf(it) + 1, all.size) }
    }
}

/** Asks the phone what it allows. Once nothing was left to do, the guide only comes back when the person asks for it. */
internal class Setup(private val context: Context) {
    private val saved = context.getSharedPreferences("guide", Context.MODE_PRIVATE)

    /** Xiaomi's own list of apps that may start by themselves. Only its phones have it. */
    private val autostart = Intent().setComponent(ComponentName("com.miui.securitycenter", "com.miui.permcenter.autostart.AutoStartManagementActivity"))
        .takeIf { context.packageManager.resolveActivity(it, 0) != null }

    fun left(hasAccess: Boolean, location: LocationProblem?, notifications: NotificationProblem?): Left {
        val open = buildSet {
            if (!hasAccess) add(Step.ACCESS)
            if (!context.getSystemService(PowerManager::class.java)!!.isIgnoringBatteryOptimizations(context.packageName)) add(Step.BATTERY)
            if (autostart != null && startsItself() != true) add(Step.AUTOSTART)
            if (location != null) add(Step.LOCATION)
            if (notifications == NotificationProblem.NOT_ALLOWED) add(Step.NOTIFICATIONS)
        }
        val all = Step.entries.filter { it != Step.AUTOSTART || autostart != null }
        val answered = all.filterTo(mutableSetOf()) { saved.getBoolean(it.name, false) }
        // Allowed after all: if it is taken away again, that is news.
        val settled = answered - open
        if (settled.isNotEmpty()) saved.edit().apply { settled.forEach { remove(it.name) } }.apply()
        val guide = if (saved.getBoolean("done", false)) null else Guide.of(all, open, answered)
        if (guide == null) saved.edit().putBoolean("done", true).apply()
        // Where autostart can't be read, the answer was that it is on.
        return Left(guide, (answered intersect open).filterTo(mutableSetOf()) { it != Step.AUTOSTART || startsItself() != null })
    }

    /** Asks again for what was put off. */
    fun again() = saved.edit().clear().apply()

    fun answer(step: Step) = saved.edit().putBoolean(step.name, true).apply()

    /** The screens to try for [step], the closest first. */
    fun screens(step: Step): List<Intent> {
        val app = Uri.parse("package:${context.packageName}")
        return when (step) {
            Step.ACCESS -> listOf(Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS, app), Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS))
            Step.BATTERY -> listOf(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, app), Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
            Step.AUTOSTART -> listOfNotNull(autostart)
            // Asked for in a dialog of the system's.
            Step.LOCATION -> emptyList()
            Step.NOTIFICATIONS -> listOfNotNull(if (Build.VERSION.SDK_INT < 30) null else Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS)
                .putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, context.listenerComponent.flattenToString()),
                Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS))
        } + Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, app)
    }

    /** Xiaomi keeps this as an app op without a name. Null where it can't be read: then the person says when it is done. */
    fun startsItself(): Boolean? = try {
        val check = AppOpsManager::class.java.getMethod("checkOpNoThrow", Int::class.java, Int::class.java, String::class.java)
        check.invoke(context.getSystemService(AppOpsManager::class.java), 10008, Process.myUid(), context.packageName) == AppOpsManager.MODE_ALLOWED
    } catch (_: ReflectiveOperationException) {
        null
    }
}

/** One step: how far along, what it is for, and the button that goes there. */
internal class GuideView(private val host: MainActivity) : LinearLayout(host) {
    private val number = host.text(size = 76f, face = Shell.wide, fixed = true)
    private val count = host.text(size = 26f, paint = host.side.muted, face = Shell.wide, fixed = true)
    private val title = host.text(size = 20f, face = Shell.bold)
    private val note = host.prose(size = 14f)
    private val go = host.act(first = true)
    private val info = host.act(Shell.phone("app_info")) { host.openAppSettings() }
    private val later = host.act()

    init {
        orientation = VERTICAL
        addView(host.row(number.at(start = -3), count.at(start = 4)).apply {
            gravity = Gravity.BOTTOM
            isBaselineAligned = true
        })
        addView(title.at(top = 12))
        addView(note.wide(top = 6))
        addView(host.row(go, info.at(start = 8), later.at(start = 8)).wide(top = 16))
    }

    fun show(guide: Guide) {
        val step = guide.step
        val tried = host.tried == step
        val location = host.app.locationProblem() ?: LocationProblem.NOT_ALLOWED
        number.text = "${guide.number}"
        count.text = "/${guide.count}"
        title.text = when (step) {
            Step.ACCESS -> Shell.phone("guide_usage")
            Step.BATTERY -> Shell.phone("guide_battery")
            Step.AUTOSTART -> Shell.phone("guide_autostart")
            Step.LOCATION -> Shell.phone("guide_location")
            Step.NOTIFICATIONS -> Shell.phone("guide_notifications")
        }
        note.text = when (step) {
            Step.ACCESS -> if (tried) Shell.phone("guide_usage_blocked") else Shell.phone("guide_usage_note")
            Step.BATTERY -> if (guide.onXiaomi) Shell.phone("guide_battery_xiaomi") else Shell.phone("guide_battery_note")
            Step.AUTOSTART -> Shell.phone("guide_autostart_note")
            Step.LOCATION -> Shell.phone(host.note(location))
            Step.NOTIFICATIONS -> if (tried) Shell.phone("guide_usage_blocked") else Shell.phone("notifications_not_allowed")
        }
        val dialog = step == Step.BATTERY && !guide.onXiaomi || step == Step.LOCATION && host.asks(location)
        go.text = if (dialog) Shell.phone("guide_allow") else Shell.say("guide_open")
        go.setOnClickListener { host.open(step) }
        // The switches Android holds back for an app from outside the store.
        info.show(tried && (step == Step.ACCESS || step == Step.NOTIFICATIONS))
        // The day is made of app usage, so that step can't be put off.
        later.show(step != Step.ACCESS)
        later.text = if (step == Step.AUTOSTART && tried && host.app.setup.startsItself() == null) Shell.phone("guide_opened") else Shell.say("guide_later")
        later.setOnClickListener { host.answer(step) }
    }
}
