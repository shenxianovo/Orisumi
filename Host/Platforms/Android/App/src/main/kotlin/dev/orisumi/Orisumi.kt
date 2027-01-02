package dev.orisumi

import android.app.ActivityManager
import android.app.AppOpsManager
import android.app.Application
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Handler
import android.os.Looper
import android.os.Process
import android.os.UserManager
import android.service.notification.NotificationListenerService
import android.util.Log
import java.time.LocalDate
import java.time.ZoneId
import java.util.concurrent.Executors
import org.json.JSONObject

internal val Context.notificationQueue get() = (applicationContext as Orisumi).listenerQueue
internal val Context.pausedAt get() = getSharedPreferences("capture", Context.MODE_PRIVATE).getLong("paused_at", 0L)
internal val Context.capturePaused get() = pausedAt > 0

internal data class CaptureWindow(val end: Long, val action: String)

internal fun captureWindow(cutoff: Long, pause: Boolean?, pausedAt: Long) = when {
    pause == false -> CaptureWindow(cutoff, "resume")
    pausedAt > 0 -> CaptureWindow(minOf(cutoff, pausedAt), "pause")
    pause == true -> CaptureWindow(cutoff, "pause")
    else -> CaptureWindow(cutoff, "read")
}

abstract class Orisumi : Application() {
    // The job and foreground refresh share one writer and one ordered stream of reads.
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val jobs by lazy { getSystemService(JobScheduler::class.java)!! }
    private val ops by lazy { getSystemService(AppOpsManager::class.java)!! }
    private val activity by lazy { getSystemService(ActivityManager::class.java)!! }
    internal val setup by lazy { Setup(this) }
    internal fun left() = setup.left(hasAccess(), locationProblem(), notificationProblem())
    @Volatile var onCaptureChanged: (() -> Unit)? = null

    override fun onCreate() {
        super.onCreate()
        Shell.open(this)
        // A force-stop can drop scheduled work while leaving the saved peers intact.
        worker.execute {
            if (requiresMigration()) {
                schedule(false)
                scheduleSync(false)
            } else if (!readConfig().isNullOrBlank()) scheduleSync(true)
        }
        // A grant or revocation can happen while Settings is still in front.
        // Snapshot denial now, even if access returns before the worker runs.
        ops.startWatchingMode(AppOpsManager.OPSTR_GET_USAGE_STATS, packageName) { _, pkg ->
            if (pkg == packageName) {
                val denied = !hasAccess()
                val cutoff = System.currentTimeMillis()
                if (denied) touchesUntil = cutoff
                worker.execute {
                    problem = if (denied) read(cutoff = cutoff, denied = true) else read()
                    main.post { onCaptureChanged?.invoke() }
                }
            }
        }
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        Shell.follow(this)
    }

    private fun hasAccess() = ops.checkOpNoThrow(
        AppOpsManager.OPSTR_GET_USAGE_STATS, Process.myUid(), packageName
    ) == AppOpsManager.MODE_ALLOWED

    private fun schedule(active: Boolean): Boolean {
        val id = 1
        if (!active) {
            jobs.cancel(id)
            return true
        }
        if (jobs.getPendingJob(id) != null) return true
        val job = JobInfo.Builder(id, ComponentName(this, CaptureJob::class.java))
            .setPeriodic(15 * 60_000L)
            .setPersisted(true)
            .build()
        return jobs.schedule(job) == JobScheduler.RESULT_SUCCESS
    }

    // Implemented by the .NET host. A worker call completes before the next one starts.
    protected abstract fun capture(end: Long, allowed: Boolean, action: String): String
    protected abstract fun requiresMigration(): Boolean
    protected abstract fun queryDay(begin: Long, end: Long): String?
    protected abstract fun readConfig(): String?
    protected abstract fun writeConfig(peers: String): String?
    /** Calls [reportProgress] while it runs and [reportPeer] for each peer. Returns what kept it from running to the end. */
    protected abstract fun runSync(round: Long): String?
    protected abstract fun cancelSync(round: Long)

    // Network I/O must never hold up a pause or a permission revocation.
    private val network = Executors.newSingleThreadExecutor()
    private val peers = mutableListOf<PeerResult>()

    // Both belong to the main thread. A round of the background job shows as well as one started by hand.
    internal var onSyncChanged: (() -> Unit)? = null
    internal var progress: SyncProgress? = null
        private set
    /** The latest round and when each computer last got everything outlive the process. */
    private val history by lazy { getSharedPreferences("sync", MODE_PRIVATE) }

    /** The latest round, unless it was for other addresses than [peers], the ones set now. */
    internal fun lastRound(peers: String?): SyncRound? = history.getString("round", null)?.let(SyncRound::read)
        ?.takeIf { round -> !peers.isNullOrEmpty() && round.peers.all { it.peer in peers.split(',') } }

    /** The time up to which every one of [peers] is known to have everything. */
    internal fun lastSent(peers: String): Long? = peers.split(',').minOf { history.getLong("sent:$it", 0) }.takeIf { it != 0L }

    protected fun reportProgress(peer: String, stage: Int, fraction: Double, records: Long, bytes: Long, speed: Long) {
        val now = SyncProgress(peer, SyncProgress.Stage.entries[stage], fraction.toFloat(), records, bytes, speed)
        main.post {
            progress = now
            onSyncChanged?.invoke()
        }
    }

    protected fun reportPeer(peer: String, outcome: String, reached: Boolean, errorCode: String?, errorSource: String?,
                             error: String?, records: Long, bytes: Long, milliseconds: Long, sending: Long) {
        peers.add(PeerResult(peer, outcome, reached, errorCode, errorSource, error, records, bytes, milliseconds, sending))
    }

    private fun scheduleSync(enabled: Boolean): Boolean {
        if (!enabled) {
            jobs.cancel(2)
            return true
        }
        if (jobs.getPendingJob(2) != null) return true
        val job = JobInfo.Builder(2, ComponentName(this, SyncJob::class.java))
            .setPeriodic(30 * 60_000L)
            .setPersisted(true)
            .setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
            .build()
        return jobs.schedule(job) == JobScheduler.RESULT_SUCCESS
    }

    /** Comma-separated addresses, empty when sync is off, null when they cannot be read. */
    fun syncPeers(show: (String?) -> Unit) {
        worker.execute {
            val peers = readConfig()
            main.post { show(peers) }
        }
    }

    /** The addresses can be saved and still have a problem, when the system takes no background job for them. It is one of the phone's words. */
    fun saveSync(peers: String, done: (saved: Boolean, problem: String?) -> Unit) {
        worker.execute {
            val error = writeConfig(peers)
            val problem = error ?: when {
                peers.isNotBlank() && requiresMigration() -> "problem_migration"
                scheduleSync(peers.isNotBlank()) -> null
                else -> "no_job"
            }
            main.post {
                done(error == null, problem)
            }
        }
    }

    /** The number of the round asked for last. On the main thread, so a round shows and can be stopped before the network thread takes it up. */
    private var asked = 0L

    /** Runs after a round of the background job that has not ended yet. [first] is the peer it will turn to. */
    fun syncNow(first: String, done: () -> Unit) {
        startRound(first, done)
    }

    /** The number of the round, or null when one is running already. */
    fun syncInBackground(done: () -> Unit): Long? = if (progress == null) startRound("", done) else null

    fun stopSync(round: Long = asked) = cancelSync(round)

    private fun startRound(first: String, done: () -> Unit): Long {
        val number = ++asked
        progress = SyncProgress(first, SyncProgress.Stage.CONNECTING, 0f, 0, 0, 0)
        onSyncChanged?.invoke()
        network.execute {
            peers.clear()
            val problem = runSync(number)
            val round = SyncRound(System.currentTimeMillis(), peers.toList(), problem)
            main.post {
                if (number == asked) progress = null
                history.edit().apply {
                    if (problem != null || round.peers.isNotEmpty()) putString("round", round.write())
                    for (peer in round.peers) if (peer.sent) putLong("sent:${peer.peer}", round.at)
                }.apply()
                onSyncChanged?.invoke()
                done()
            }
        }
        return number
    }

    // Only the capture worker talks to the reader.
    private val touch by lazy { Touch(this) }
    internal val locations by lazy { Locations(this) }
    internal val listenerQueue by lazy { JsonlQueue(this, "notification") }
    private var pollLocation = true

    private fun savePause(at: Long) {
        check(getSharedPreferences("capture", MODE_PRIVATE).edit().putLong("paused_at", at).commit())
    }

    fun pauseTime() = pausedAt

    fun readNotifications(paused: Boolean): String = OrisumiNotificationListener.refresh(this, paused).toString()

    fun confirmNotifications(id: Long) = listenerQueue.confirm(id)

    fun readSensors(paused: Boolean): String {
        val data = JSONObject().put("location", locations.read(paused, onCaptureChanged != null, pollLocation))
        if (!paused && !locations.active.stopping) {
            val network = wifi()
            if (!locations.active.stopping) data.put("wifi", network)
        }
        return data.toString()
    }

    fun confirmLocations(id: Long) = locations.confirm(id)

    private var closing = false

    /** When a pause was confirmed or access withdrawn that still waits for the worker. The read under way stores no touch after it. */
    @Volatile private var touchesUntil = Long.MAX_VALUE
    fun touchesUntil() = touchesUntil

    /** Called while [capture] runs, unless it has nothing to record. */
    fun fetchTouches(after: Long): String? = if (closing) touch.stop(after) else touch.fetch(after)

    fun queryUsage(begin: Long, end: Long): String {
        val rows = usage(begin, end)
        if (!hasAccess()) throw SecurityException("Usage access revoked")
        return rows
    }

    /** Returns what is wrong with it, as one of the phone's words. */
    private fun read(pause: Boolean? = null, cutoff: Long = System.currentTimeMillis(), denied: Boolean = false, poll: Boolean = true): String? {
        if (!getSystemService(UserManager::class.java)!!.isUserUnlocked) return null
        if (pause == false) savePause(0)
        val (end, action) = captureWindow(cutoff, pause, pausedAt)
        val allowed = !denied && hasAccess()
        closing = !allowed || action == "pause"
        if (closing) touchesUntil = Long.MAX_VALUE
        pollLocation = poll
        val result = try {
            capture(end, allowed, action)
        } finally {
            if (pause == true) locations.active.pauseHandled()
        }
        if (result == "paused" && !capturePaused) savePause(end)
        if (result == "migration") {
            touch.stop(0)
            locations.listen(false)
            schedule(false)
            scheduleSync(false)
            return "problem_migration"
        }
        // A revocation during query invalidates the entire batch.
        val revoked = allowed && !hasAccess()
        if (revoked) {
            closing = true
            val revokedWindow = captureWindow(System.currentTimeMillis(), null, pausedAt)
            capture(revokedWindow.end, false, revokedWindow.action)
        }
        // Capture asks for nothing when it was paused before, but an earlier stop may have failed.
        if (closing || result == "paused") touch.stop(0)
        val active = !capturePaused && (allowed && !revoked || locationProblem() != LocationProblem.NOT_ALLOWED ||
            notificationProblem() != NotificationProblem.NOT_ALLOWED)
        val scheduled = schedule(active)
        return when {
            result == "error" -> "problem_read"
            !scheduled -> "problem_job"
            active && activity.isBackgroundRestricted -> "problem_background"
            else -> null
        }
    }

    // Only the worker touches these. A language or a new app changes a name, so they last as long as the process.
    private val apps = mutableMapOf<Pair<String, String>, App>()

    private fun app(pkg: String): App {
        if (pkg.isEmpty()) return App(Shell.phone("unknown_app"), Shell.look.other)
        val size = 24
        val pixels = IntArray(size * size)
        try {
            val bitmap = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888)
            packageManager.getApplicationIcon(pkg).run {
                setBounds(0, 0, size, size)
                draw(Canvas(bitmap))
            }
            bitmap.getPixels(pixels, 0, size, 0, 0, size, size)
        } catch (_: PackageManager.NameNotFoundException) {
            // Uninstalled, or hidden from this app.
        }
        return App(appName(pkg) ?: pkg, paintOf(pixels, Shell.look.apps, Shell.look.greys) ?: Shell.look.other)
    }

    private fun day(date: LocalDate, problem: String?): Day? {
        val zone = ZoneId.systemDefault()
        val begin = date.atStartOfDay(zone).toInstant().toEpochMilli()
        val end = date.plusDays(1).atStartOfDay(zone).toInstant().toEpochMilli()
        val now = System.currentTimeMillis()
        val data = JSONObject(queryDay(begin, end) ?: return null)
        fun <T> all(name: String, one: (JSONObject) -> T) = data.getJSONArray(name).let { rows -> List(rows.length()) { one(rows.getJSONObject(it)) } }
        val uses = all("uses") { Use(it.getLong("from"), it.getLong("end"), it.getString("app")) }
        val left = left()
        return Day(date, begin, end, now.takeIf { it in begin until end },
            State(hasAccess(), data.getBoolean("paused"), if (data.isNull("lastRead")) null else data.getLong("lastRead"), touch.problem, problem,
                locationProblem(), notificationProblem(), if (data.getBoolean("paused")) null else left.guide, left.later),
            uses, uses.map { it.app }.distinct().associateWith { pkg -> apps.getOrPut(pkg to Shell.locale.language) { app(pkg) } },
            data.getLong("usedMs"), data.getInt("switches"), if (data.isNull("taps")) null else data.getLong("taps"),
            all("gaps") { Gap(it.getLong("from"), it.getLong("end"), it.getString("reason")) })
    }

    /** The day last shown, for a screen that is made again, as in another language or paint. */
    internal var latest: Day? = null
        private set

    /** What the latest read had to say. Only the worker touches it. */
    private var problem: String? = null

    /** Shows [day] as it is stored, after a read when it is to [collect] first. Without a day, the problem says why, if it is known. */
    internal fun refresh(day: LocalDate, collect: Boolean, pause: Boolean? = null, show: (Day?, String?) -> Unit) {
        val cutoff = System.currentTimeMillis()
        if (pause == true) {
            if (!capturePaused) savePause(cutoff)
            touchesUntil = cutoff
            locations.active.pause()
        }
        worker.execute {
            if (collect) {
                problem = read(pause, cutoff)
                // A disconnect itself requests a background read. Only a foreground refresh should request a rebind.
                if (!capturePaused && notificationProblem() == NotificationProblem.NOT_CONNECTED) {
                    try {
                        NotificationListenerService.requestRebind(listenerComponent)
                    } catch (_: SecurityException) {
                        // Access was revoked after the check.
                    }
                }
            }
            val result = try {
                day(day, problem)
            } catch (e: RuntimeException) {
                Log.e("Orisumi", "Cannot read the local day", e)
                null
            }
            val problem = problem
            main.post {
                latest = result
                show(result, problem)
            }
        }
    }

    fun background(poll: Boolean = true, finished: () -> Unit) {
        worker.execute {
            problem = read(poll = poll)
            main.post {
                finished()
                onCaptureChanged?.invoke()
            }
        }
    }
}

class CaptureJob : JobService() {
    private var running: JobParameters? = null

    override fun onStartJob(params: JobParameters): Boolean {
        running = params
        (application as Orisumi).background {
            if (running === params) {
                running = null
                jobFinished(params, false)
            }
        }
        return true
    }

    override fun onStopJob(params: JobParameters): Boolean {
        running = null
        return false
    }
}

/** Restore passive delivery at boot and record clock changes without waiting for a GPS request in a broadcast. */
class ClockReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action !in setOf(Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_TIME_CHANGED, Intent.ACTION_TIMEZONE_CHANGED)) return
        val pending = goAsync()
        (context.applicationContext as Orisumi).background(poll = false) { pending.finish() }
    }
}

class SyncJob : JobService() {
    private var running: JobParameters? = null
    private var round: Long? = null

    override fun onStartJob(params: JobParameters): Boolean {
        running = params
        round = (application as Orisumi).syncInBackground {
            if (running === params) {
                running = null
                jobFinished(params, false)
            }
        }
        if (round == null) running = null
        return round != null
    }

    override fun onStopJob(params: JobParameters): Boolean {
        running = null
        round?.let((application as Orisumi)::stopSync)
        return false
    }
}
