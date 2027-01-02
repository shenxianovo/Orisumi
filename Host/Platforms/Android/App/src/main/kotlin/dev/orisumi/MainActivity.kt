package dev.orisumi

import android.Manifest
import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.widget.Toast
import java.time.LocalDate
import rikka.shizuku.Shizuku

private const val REQ_LOCATION = 3
private const val REQ_BACKGROUND_LOCATION = 4

class MainActivity : Activity() {
    internal val app get() = application as Orisumi
    private val main = Handler(Looper.getMainLooper())
    private lateinit var screen: DayScreen
    private var sync: SyncSheet? = null
    // Leave today unpinned so returning after midnight follows the new day.
    private var selected: LocalDate? = null

    /** Where sync sends to, empty while it is off. Null until it was read, and when it cannot be. */
    internal var peers: String? = null
        private set
    private var unreadable = false

    internal fun know(peers: String?) {
        this.peers = peers
        unreadable = peers == null
        showSync()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Android 15 does this by itself.
        if (Build.VERSION.SDK_INT >= 30) window.setDecorFitsSystemWindows(false)
        Shell.follow(this)
        selected = savedInstanceState?.getString("day")?.let(LocalDate::parse)
        tried = savedInstanceState?.getString("tried")?.let(Step::valueOf)
        screen = DayScreen(this)
        app.latest?.takeIf { it.date == (selected ?: LocalDate.now()) }?.let(screen::show)
        setContentView(screen.root)
        Shizuku.addRequestPermissionResultListener(touchAnswered)
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        screen.arrange(newConfig)
    }

    override fun onResume() {
        super.onResume()
        app.onCaptureChanged = { refresh(collect = false) }
        app.onSyncChanged = ::showSync
        app.syncPeers(::know)
        showSync()
        // A read takes a moment. What is stored is there at once.
        refresh(collect = false)
        everyMinute.run()
    }

    override fun onPause() {
        main.removeCallbacks(everyMinute)
        app.onCaptureChanged = null
        app.onSyncChanged = null
        super.onPause()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("day", selected?.toString())
        outState.putString("tried", tried?.name)
        super.onSaveInstanceState(outState)
    }

    override fun onDestroy() {
        sync?.dismiss()
        Shizuku.removeRequestPermissionResultListener(touchAnswered)
        super.onDestroy()
    }

    /** While it is looked at, the day keeps up with the clock. */
    private val everyMinute = object : Runnable {
        override fun run() {
            refresh()
            main.postDelayed(this, 60_000)
        }
    }

    internal fun open(day: LocalDate) {
        selected = day.takeUnless { it == LocalDate.now() }
        refresh(collect = false)
    }

    internal fun pause(pause: Boolean) = refresh(pause = pause)

    private fun refresh(collect: Boolean = true, pause: Boolean? = null) {
        val asked = selected ?: LocalDate.now()
        app.refresh(asked, collect, pause) { day, problem ->
            // Another day may have been picked meanwhile. Its own answer is on the way.
            if (!isDestroyed && !isFinishing && asked == (selected ?: LocalDate.now()))
                if (day == null) screen.unavailable(problem) else screen.show(day)
        }
    }

    private val touchAnswered = Shizuku.OnRequestPermissionResultListener { _, _ -> refresh() }

    /** Shizuku asks once. After a refusal, or while it is not running, only its own app can change that. */
    internal fun allowTouch() {
        if (Shizuku.pingBinder() && !Shizuku.shouldShowRequestPermissionRationale()) Shizuku.requestPermission(2)
        else Touch.manager(this)?.let(::startActivity)
    }

    internal fun allowLocation(problem: LocationProblem) {
        when (problem) {
            LocationProblem.NOT_ALLOWED -> askLocation(REQ_LOCATION, Manifest.permission.ACCESS_FINE_LOCATION,
                Manifest.permission.ACCESS_COARSE_LOCATION)
            LocationProblem.BACKGROUND_NOT_ALLOWED -> askLocation(REQ_BACKGROUND_LOCATION, Manifest.permission.ACCESS_BACKGROUND_LOCATION)
            LocationProblem.DISABLED -> try {
                startActivity(Intent(Settings.ACTION_LOCATION_SOURCE_SETTINGS))
            } catch (_: ActivityNotFoundException) {
                tell(Shell.phone("location_disabled"))
            }
        }
    }

    private fun askLocation(code: Int, vararg permissions: String) {
        if (!asks(permissions.first())) {
            openAppSettings()
            return
        }
        getPreferences(MODE_PRIVATE).edit().putBoolean(permissions.first(), true).apply()
        requestPermissions(permissions, code)
    }

    /** Whether the system still asks for [permission] itself. After that only the app's own settings can change it. */
    private fun asks(permission: String): Boolean {
        // On Android 11+ the background grant lives in Settings. Some phones silently deny a repeat request.
        val inSettings = permission == Manifest.permission.ACCESS_BACKGROUND_LOCATION && Build.VERSION.SDK_INT >= 30
        return !getPreferences(MODE_PRIVATE).getBoolean(permission, false) || !inSettings && shouldShowRequestPermissionRationale(permission)
    }

    internal fun asks(problem: LocationProblem) = when (problem) {
        LocationProblem.NOT_ALLOWED -> asks(Manifest.permission.ACCESS_FINE_LOCATION)
        LocationProblem.BACKGROUND_NOT_ALLOWED -> asks(Manifest.permission.ACCESS_BACKGROUND_LOCATION)
        LocationProblem.DISABLED -> false
    }

    /** What to do about [problem]. The app's own settings open on a page that doesn't say where to go on. */
    internal fun note(problem: LocationProblem) = when {
        problem == LocationProblem.DISABLED -> "location_disabled"
        !asks(problem) -> "location_in_settings"
        problem == LocationProblem.NOT_ALLOWED -> "location_not_allowed"
        else -> "location_background_not_allowed"
    }

    internal fun openAppSettings() {
        try {
            startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")))
        } catch (_: ActivityNotFoundException) {
            tell(Shell.phone("find_location"))
        }
    }

    internal fun openSync() = (sync ?: SyncSheet(this).also { sync = it }).open()

    private fun showSync() {
        screen.showSync(peers, unreadable)
        sync?.update()
    }

    internal fun tell(words: String) {
        if (!isDestroyed) Toast.makeText(this, words, Toast.LENGTH_LONG).show()
    }

    private var pendingNetwork: (() -> Unit)? = null

    internal fun withLocalNetwork(action: () -> Unit) {
        if (Build.VERSION.SDK_INT < 37 ||
            checkSelfPermission(Manifest.permission.ACCESS_LOCAL_NETWORK) == PackageManager.PERMISSION_GRANTED) {
            action()
            return
        }
        pendingNetwork = action
        requestPermissions(arrayOf(Manifest.permission.ACCESS_LOCAL_NETWORK), 1)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQ_BACKGROUND_LOCATION && grantResults.isEmpty()) openAppSettings()
        if (requestCode != 1) return
        val action = pendingNetwork
        pendingNetwork = null
        if (grantResults.firstOrNull() != PackageManager.PERMISSION_GRANTED) tell(Shell.phone("no_network"))
        action?.invoke()
    }

    /** The step whose screen was opened from here. Coming back without it says that something was in the way. */
    internal var tried: Step? = null
        private set

    internal fun open(step: Step) {
        if (step == Step.LOCATION) {
            app.locationProblem()?.let(::allowLocation)
            return
        }
        for (intent in app.setup.screens(step)) {
            try {
                startActivity(intent)
                tried = step
                return
            } catch (_: ActivityNotFoundException) {
                // Some vendor settings apps only expose the full list.
            } catch (_: SecurityException) {
                // And some keep a screen of theirs to themselves.
            }
        }
        tell(if (step == Step.NOTIFICATIONS) Shell.phone("find_notifications") else Shell.phone("find_access"))
    }

    internal fun answer(step: Step) {
        app.setup.answer(step)
        refresh(collect = false)
    }

    internal fun setUpRest() {
        tried = null
        app.setup.again()
        refresh(collect = false)
    }
}
