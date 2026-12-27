package dev.orisumi

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.ParcelFileDescriptor
import android.os.Process
import android.os.RemoteException
import android.os.SystemClock
import android.util.Log
import java.io.File
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import moe.shizuku.server.IShizukuService
import rikka.shizuku.Shizuku

/** Why touches are not being recorded. */
enum class TouchProblem { NOT_INSTALLED, NOT_RUNNING, NOT_ALLOWED, NOT_STARTED }

/** The app's end of [TouchReader], over commands that Shizuku runs. All of it waits, so it belongs to the capture worker. */
internal class Touch(private val context: Context) {
    private val file = "/data/local/tmp/${context.packageName}.touch"
    private val version = context.packageManager.getPackageInfo(context.packageName, 0).lastUpdateTime
    // The app can withdraw consent even if Shizuku is no longer available to send "stop".
    private val enabled get() = context.getExternalFilesDir(null)?.resolve("touch-enabled")

    /** What has to be done before touches can be recorded, or null when they are. */
    var problem: TouchProblem? = null
        private set

    /** JSON lines after the one with the ID [after], or null when there is no reader and none could be started. */
    fun fetch(after: Long): String? {
        problem = obstacle()
        if (problem == TouchProblem.NOT_ALLOWED || problem == TouchProblem.NOT_INSTALLED) enabled?.delete()
        if (problem != null) return null
        val marker = enabled
        if (marker == null || !enable(marker)) {
            problem = TouchProblem.NOT_STARTED
            return null
        }
        var lines = ask("fetch $after $version")
        if (lines.isEmpty()) {
            shell("${reader("setsid", "serve")} $version ${context.packageName} '${marker.path}' </dev/null >/dev/null 2>&1 &")
            for (attempt in 1..10) {
                Thread.sleep(250)
                lines = ask("fetch $after $version")
                if (lines.isNotEmpty()) break
            }
        }
        // A reader that cannot read the panel says so once and leaves.
        if (lines.isEmpty() || "\"kind\":\"failed\"" in lines) problem = TouchProblem.NOT_STARTED
        return lines.ifEmpty { null }
    }

    private fun enable(marker: File) = try {
        marker.isFile || marker.createNewFile()
    } catch (e: IOException) {
        Log.w("Orisumi", "Cannot enable touch capture", e)
        false
    }

    /** Ends the reader and returns its lines after the one with the ID [after], or null when there is none. */
    fun stop(after: Long): String? {
        problem = null
        return try {
            if (obstacle() == null) ask("stop $after").ifEmpty { null } else null
        } finally {
            enabled?.delete()
        }
    }

    private fun obstacle() = when {
        !installed() -> TouchProblem.NOT_INSTALLED
        !shizukuRuns() -> TouchProblem.NOT_RUNNING
        Shizuku.checkSelfPermission() != PackageManager.PERMISSION_GRANTED -> TouchProblem.NOT_ALLOWED
        else -> null
    }

    private fun installed() = try {
        context.packageManager.getPackageInfo(SHIZUKU, 0)
        true
    } catch (_: PackageManager.NameNotFoundException) {
        false
    }

    /** Shizuku announces itself shortly after this process has started. Later there is nothing to wait for. */
    private fun shizukuRuns(): Boolean {
        val left = Process.getStartElapsedRealtime() + 3000 - SystemClock.elapsedRealtime()
        if (left <= 0 || Shizuku.pingBinder()) return Shizuku.pingBinder()
        val announced = CountDownLatch(1)
        val listener = Shizuku.OnBinderReceivedListener { announced.countDown() }
        Shizuku.addBinderReceivedListenerSticky(listener)
        announced.await(left, TimeUnit.MILLISECONDS)
        Shizuku.removeBinderReceivedListener(listener)
        return Shizuku.pingBinder()
    }

    private fun ask(request: String) = shell("${reader("", "ask")} '$request'")

    private fun reader(prefix: String, mode: String) = "CLASSPATH='${context.packageCodePath}' $prefix app_process /system/bin " +
        "--nice-name=${context.packageName}:touch ${TouchReader::class.java.name} $mode $file"

    /** What the command prints, empty when it could not be run. */
    private fun shell(command: String): String {
        val service = IShizukuService.Stub.asInterface(Shizuku.getBinder()) ?: return ""
        return try {
            val process = service.newProcess(arrayOf("sh", "-c", command), null, null)
            ParcelFileDescriptor.AutoCloseInputStream(process.inputStream).use { it.readBytes().decodeToString() }
        } catch (e: Exception) {
            if (e !is RemoteException && e !is SecurityException && e !is IOException) throw e
            Log.w("Orisumi", "Cannot reach the touch reader", e)
            ""
        }
    }

    companion object {
        private const val SHIZUKU = "moe.shizuku.privileged.api"

        fun manager(context: Context): Intent? = context.packageManager.getLaunchIntentForPackage(SHIZUKU)
    }
}
