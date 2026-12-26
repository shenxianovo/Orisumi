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
import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Handler
import android.os.Looper
import android.os.Process
import android.os.UserManager
import android.util.Log
import java.time.LocalDate
import java.time.ZoneId
import java.util.concurrent.Executors
import org.json.JSONObject

abstract class Orisumi : Application() {
    // The job and foreground refresh share one writer and one ordered stream of reads.
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val jobs by lazy { getSystemService(JobScheduler::class.java)!! }
    private val ops by lazy { getSystemService(AppOpsManager::class.java)!! }
    private val activity by lazy { getSystemService(ActivityManager::class.java)!! }
    var onCaptureChanged: ((String?) -> Unit)? = null

    override fun onCreate() {
        super.onCreate()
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
                worker.execute {
                    val problem = read(denied = denied)
                    main.post { onCaptureChanged?.invoke(problem) }
                }
            }
        }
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
    protected abstract fun queryTimeline(begin: Long, end: Long): String?
    protected abstract fun readConfig(): String?
    protected abstract fun writeConfig(peers: String): String?
    /** Calls [reportProgress] while it runs and [reportPeer] for each peer. Returns what kept it from running to the end. */
    protected abstract fun runSync(): String?
    abstract fun cancelSync()

    // Network I/O must never hold up a pause or a permission revocation.
    private val network = Executors.newSingleThreadExecutor()
    private val peers = mutableListOf<PeerResult>()

    // Both belong to the main thread. A round of the background job shows as well as one started by hand.
    internal var onSyncChanged: (() -> Unit)? = null
    internal var progress: SyncProgress? = null
        private set
    internal var lastRound: SyncRound? = null
        private set

    /** A negative count of [records] is an unknown one. */
    protected fun reportProgress(peer: String, stage: Int, fraction: Double, records: Long, bytes: Long, speed: Long) {
        val now = SyncProgress(peer, SyncProgress.Stage.entries[stage], fraction.toFloat(), records.takeIf { it >= 0 }, bytes, speed)
        main.post {
            progress = now
            onSyncChanged?.invoke()
        }
    }

    protected fun reportPeer(peer: String, outcome: String, reached: Boolean, error: String?, records: Long, bytes: Long,
                             milliseconds: Long, sending: Long) {
        peers.add(PeerResult(peer, outcome, reached, error, records.takeIf { it >= 0 }, bytes, milliseconds, sending))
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

    /** The addresses can be saved and still have a problem, when the system takes no background job for them. */
    fun saveSync(peers: String, done: (saved: Boolean, problem: String?) -> Unit) {
        worker.execute {
            val error = writeConfig(peers)
            val problem = error ?: when {
                peers.isNotBlank() && requiresMigration() -> "地址已保存，请先迁移手机上的旧数据，再开启同步。"
                scheduleSync(peers.isNotBlank()) -> null
                else -> "地址已保存，但系统没有安排后台同步，只能手动同步。"
            }
            main.post {
                if (error == null && peers.isBlank()) lastRound = null
                done(error == null, problem)
            }
        }
    }

    /** Runs after a round of the background job that has not ended yet. [first] is the peer it will turn to. */
    fun syncNow(first: String, done: () -> Unit) {
        progress = SyncProgress(first, SyncProgress.Stage.CONNECTING, 0f, null, 0, 0)
        onSyncChanged?.invoke()
        startRound(done)
    }

    /** False when a round is running already. */
    fun syncInBackground(done: () -> Unit): Boolean {
        if (progress != null) return false
        startRound(done)
        return true
    }

    private fun startRound(done: () -> Unit) = network.execute {
        peers.clear()
        val problem = runSync()
        val round = SyncRound(System.currentTimeMillis(), peers.toList(), problem)
        main.post {
            progress = null
            if (problem != null || round.peers.isNotEmpty()) lastRound = round
            onSyncChanged?.invoke()
            done()
        }
    }

    // Only the capture worker talks to the reader.
    private val touch by lazy { Touch(this) }

    private var closing = false

    /** Called while [capture] runs, unless it has nothing to record. */
    fun fetchTouches(after: Long): String? = if (closing) touch.stop(after) else touch.fetch(after)

    fun queryUsage(begin: Long, end: Long): String {
        val rows = usage(begin, end)
        if (!hasAccess()) throw SecurityException("Usage access revoked")
        return rows
    }

    private fun read(pause: Boolean? = null, cutoff: Long = System.currentTimeMillis(), denied: Boolean = false): String? {
        if (!getSystemService(UserManager::class.java)!!.isUserUnlocked) return null
        val action = when (pause) { true -> "pause"; false -> "resume"; null -> "read" }
        val allowed = !denied && hasAccess()
        closing = !allowed || pause == true
        val result = capture(cutoff, allowed, action)
        if (result == "migration") {
            touch.stop(0)
            schedule(false)
            scheduleSync(false)
            return "请先迁移手机上的旧数据，再开启采集和同步。"
        }
        // A revocation during query invalidates the entire batch.
        val revoked = allowed && !hasAccess()
        if (revoked) {
            closing = true
            capture(System.currentTimeMillis(), false, "read")
        }
        // Capture asks for nothing when it was paused before, but an earlier stop may have failed.
        if (closing || result == "paused") touch.stop(0)
        val scheduled = schedule(allowed && !revoked && pause != true && result != "paused")
        return when {
            result == "error" -> "本次读取失败，已保存的记录仍可查看。"
            !scheduled -> "系统没有接受后台任务，打开应用时仍会读取。"
            allowed && pause != true && activity.isBackgroundRestricted ->
                "系统限制了后台运行，只有打开应用时才会读取。请在系统的应用信息里把省电策略改成「无限制」。"
            else -> null
        }
    }

    // Only the worker touches these.
    private val icons = mutableMapOf<String, Bitmap?>()

    private fun appIcon(pkg: String): Bitmap? = try {
        val size = (40 * resources.displayMetrics.density).toInt()
        Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888).also { bitmap ->
            packageManager.getApplicationIcon(pkg).run {
                setBounds(0, 0, size, size)
                draw(Canvas(bitmap))
            }
        }
    } catch (_: PackageManager.NameNotFoundException) {
        null
    }

    private fun timeline(day: LocalDate, problem: String?): Timeline? {
        val zone = ZoneId.systemDefault()
        val begin = day.atStartOfDay(zone).toInstant().toEpochMilli()
        val end = day.plusDays(1).atStartOfDay(zone).toInstant().toEpochMilli()
        val data = JSONObject(queryTimeline(begin, end) ?: return null)
        val labels = mutableMapOf<String, String>()
        val rows = data.getJSONArray("events")
        val entries = List(rows.length()) { i ->
            val row = rows.getJSONObject(i)
            val pkg = row.getString("packageName")
            val name = labels.getOrPut(pkg) { if (pkg.isEmpty()) "" else appName(pkg) ?: pkg }
            Entry(row.getLong("time"), Kind.valueOf(row.getString("type")), pkg,
                row.getString("activity"), name, row.getLong("observedAt"))
        }
        val gaps = data.getJSONArray("interruptions")
        val shown = labels.keys.mapNotNull { pkg -> icons.getOrPut(pkg) { appIcon(pkg) }?.let { pkg to it } }.toMap()
        return Timeline(day, entries, shown, hasAccess(), data.getBoolean("paused"), touch.problem,
            if (data.isNull("lastRead")) null else data.getLong("lastRead"),
            List(gaps.length()) { i ->
                val gap = gaps.getJSONObject(i)
                Interruption(gap.getLong("from"), gap.getLong("end"), gap.getString("reason"))
            }, problem)
    }

    fun refresh(day: LocalDate, pause: Boolean?, collect: Boolean, previousProblem: String?, show: (Timeline?) -> Unit) {
        val cutoff = System.currentTimeMillis()
        worker.execute {
            val problem = if (collect) read(pause, cutoff) else previousProblem
            val result = try {
                timeline(day, problem)
            } catch (e: RuntimeException) {
                Log.e("Orisumi", "Cannot read local timeline", e)
                null
            }
            main.post { show(result) }
        }
    }

    fun background(finished: () -> Unit) {
        worker.execute {
            val problem = read()
            main.post {
                finished()
                onCaptureChanged?.invoke(problem)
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

/** The system wakes the app when the clock or the time zone is changed, so the new value is read at once. */
class ClockReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        (context.applicationContext as Orisumi).background { pending.finish() }
    }
}

class SyncJob : JobService() {
    private var running: JobParameters? = null

    override fun onStartJob(params: JobParameters): Boolean {
        running = params
        val started = (application as Orisumi).syncInBackground {
            if (running === params) {
                running = null
                jobFinished(params, false)
            }
        }
        if (!started) running = null
        return started
    }

    override fun onStopJob(params: JobParameters): Boolean {
        running = null
        (application as Orisumi).cancelSync()
        return false
    }
}
