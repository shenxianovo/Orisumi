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
import android.os.Handler
import android.os.Looper
import android.os.Process
import android.os.UserManager
import android.util.Log
import java.time.LocalDate
import java.time.ZoneId
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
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
            if (!readConfig().isNullOrBlank()) scheduleSync(true)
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
    protected abstract fun queryTimeline(begin: Long, end: Long): String?
    protected abstract fun readConfig(): String?
    protected abstract fun writeConfig(peers: String): String?
    protected abstract fun runSync(): String
    abstract fun cancelSync()

    // Network I/O must never hold up a pause or a permission revocation.
    private val network = Executors.newSingleThreadExecutor()
    private val syncing = AtomicBoolean()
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

    fun saveSync(peers: String, done: (String?) -> Unit) {
        worker.execute {
            var error = writeConfig(peers)
            if (error == null && !scheduleSync(peers.isNotBlank()))
                error = "配置已保存，系统没有接受后台任务。可手动同步。"
            main.post { done(error) }
        }
    }

    fun syncNow(done: (String) -> Unit): Boolean {
        if (!syncing.compareAndSet(false, true)) return false
        network.execute {
            val result = try { runSync() } finally { syncing.set(false) }
            main.post { done(result) }
        }
        return true
    }

    fun queryUsage(begin: Long, end: Long): String {
        val rows = usage(begin, end)
        if (!hasAccess()) throw SecurityException("Usage access revoked")
        return rows
    }

    private fun read(pause: Boolean? = null, cutoff: Long = System.currentTimeMillis(), denied: Boolean = false): String? {
        if (!getSystemService(UserManager::class.java)!!.isUserUnlocked) return null
        val action = when (pause) { true -> "pause"; false -> "resume"; null -> "read" }
        val allowed = !denied && hasAccess()
        val result = capture(cutoff, allowed, action)
        // A revocation during query invalidates the entire batch.
        val revoked = allowed && !hasAccess()
        if (revoked) capture(System.currentTimeMillis(), false, "read")
        val scheduled = schedule(allowed && !revoked && pause != true && result != "paused")
        return when {
            result == "error" -> "本次读取失败，已保存的记录仍可查看。"
            !scheduled -> "系统没有接受后台任务，打开应用时仍会读取。"
            allowed && pause != true && activity.isBackgroundRestricted ->
                "系统限制了后台运行，只有打开应用时才会读取。请在系统的应用信息里把省电策略改成「无限制」。"
            else -> null
        }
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
        return Timeline(day, entries, hasAccess(), data.getBoolean("paused"),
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
        val started = (application as Orisumi).syncNow {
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
