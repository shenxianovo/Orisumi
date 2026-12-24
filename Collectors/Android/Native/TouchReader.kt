package dev.orisumi

import android.app.AppOpsManager
import android.content.Context
import android.content.pm.PackageManager
import android.net.LocalServerSocket
import android.net.LocalSocket
import android.net.LocalSocketAddress
import android.os.Looper
import android.system.Os
import android.util.Log
import android.view.Display
import android.view.Surface
import java.io.DataInputStream
import java.io.File
import java.io.FileInputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import kotlin.concurrent.thread
import kotlin.math.roundToInt
import kotlin.system.exitProcess
import org.json.JSONException
import org.json.JSONObject

/** One finger from landing to lifting, in units of the panel. A place is null when the panel has not told it yet. */
internal data class Press(val at: Long, val finger: Int, val x: Int?, val y: Int?, val lift: Lift?)
internal data class Lift(val at: Long, val x: Int?, val y: Int?)

/**
 * Turns the kernel's multi-touch events (protocol B) into presses. The kernel only sends what changed, so a slot keeps
 * its last place for the next finger, and events belong to [current] until another slot is named. [landed] is called
 * once per finger, before its press is [done].
 */
internal class TouchDecoder(private var current: Int, private val landed: (finger: Int) -> Unit, private val done: (Press) -> Unit) {
    private class Slot(var x: Int? = null, var y: Int? = null, var down: Press? = null, var landing: Boolean = false, var left: Pair<Int?, Int?>? = null)

    private val slots = sortedMapOf<Int, Slot>()

    /** False when the kernel has dropped events. Lifts may be among them, so this decoder cannot go on. */
    fun event(at: Long, type: Int, code: Int, value: Int): Boolean {
        if (type == EV_SYN && code == SYN_DROPPED) {
            for (slot in slots.values) slot.down?.let(done)
            return false
        }
        if (type == EV_SYN && code == SYN_REPORT) report(at)
        if (type != EV_ABS) return true
        val slot = slots.getOrPut(current, ::Slot)
        when (code) {
            ABS_MT_SLOT -> current = value
            ABS_MT_POSITION_X -> slot.x = value
            ABS_MT_POSITION_Y -> slot.y = value
            ABS_MT_TRACKING_ID -> {
                // The next finger may land in the same report, with a place of its own.
                if (slot.left == null) slot.left = slot.x to slot.y
                slot.landing = value >= 0
            }
        }
        return true
    }

    private fun report(at: Long) = slots.forEach { (finger, slot) ->
        val (x, y) = slot.left ?: return@forEach
        slot.down?.let { done(it.copy(lift = Lift(at, x, y))) }
        slot.down = if (slot.landing) Press(at, finger, slot.x, slot.y, null) else null
        if (slot.landing) landed(finger)
        slot.left = null
    }

    private companion object {
        const val EV_SYN = 0
        const val EV_ABS = 3
        const val SYN_REPORT = 0
        const val SYN_DROPPED = 3
        const val ABS_MT_SLOT = 0x2f
        const val ABS_MT_POSITION_X = 0x35
        const val ABS_MT_POSITION_Y = 0x36
        const val ABS_MT_TRACKING_ID = 0x39
    }
}

/** The screen as it is held: its size upright in pixels, and how far the picture on it is turned. */
internal data class Screen(val width: Int, val height: Int, val rotation: Int) {
    /** From a place on the upright panel, given as a share of its width and height, to the pixels of the turned picture. */
    fun place(across: Double, down: Double): Pair<Double, Double> {
        val (x, y) = across * width to down * height
        return when (rotation) {
            Surface.ROTATION_90 -> y to width - x
            Surface.ROTATION_180 -> width - x to height - y
            Surface.ROTATION_270 -> height - y to x
            else -> x to y
        }
    }
}

/**
 * Runs as the shell user in a process of its own, because an app may not read the touch panel. Shizuku starts it (see
 * Touch.kt). It outlives the app, which the system stops between reads: every line stays in a file until the app has
 * stored it. Android lets no app connect to a socket of the shell user, so the app asks through a second, short process
 * of this class.
 *
 * Not one of Shizuku's user services: those crash in LoadedApk.makeApplication on MediaTek systems, up to Shizuku 13.6.0.
 */
class TouchReader private constructor(private val version: String, private val file: File, private val allowed: () -> Boolean) {
    private val pending = ArrayDeque<Pair<Long, String>>()
    private var last = 0L
    @Volatile private var running = true
    private var screen: Screen? = null
    private val screens = mutableMapOf<Int, Screen>()
    private val ready = CountDownLatch(1)

    init {
        if (file.exists()) file.readLines().forEach { line ->
            // The last line is cut short when the phone lost power while it was written.
            val id = try { JSONObject(line).getLong("id") } catch (_: JSONException) { return@forEach }
            pending.add(id to line)
            last = id
        }
        rewrite()
    }

    /** One request a connection: "fetch <after> <version>", or "stop <after>" for all that is left. */
    private fun serve(server: LocalServerSocket) {
        checkAccess()
        thread(name = "touch") { read() }
        // An answer says that touches are being read.
        ready.await()
        while (true) server.accept().use { client ->
            client.soTimeout = 5000
            val request = try { client.inputStream.bufferedReader().readLine().orEmpty().split(' ') } catch (_: IOException) { return@use }
            // The reader of another version leaves without an answer, and the app starts its own.
            val outdated = request[0] == "fetch" && request[2] != version
            if (request[0] == "stop" || outdated) stop()
            if (request[0].isNotEmpty() && !outdated) try {
                client.outputStream.write(fetch(request[1].toLong()).toByteArray())
            } catch (_: IOException) {
                // The app did not get it and asks again.
            }
            if (!running) exitProcess(0)
        }
    }

    // Revocation may happen when neither the app nor Shizuku is running.
    private fun checkAccess() {
        if (!allowed()) {
            stop()
            exitProcess(0)
        }
    }

    /**
     * Drops what the app has stored, up to [after], and returns what follows. The last line of the last batch tells the
     * time. One line always stays, so that the IDs go on from it even if the clock is set back.
     */
    @Synchronized
    private fun fetch(after: Long): String {
        val before = pending.size
        while (pending.size > 1 && pending.first().first <= after) pending.removeFirst()
        if (pending.size != before) rewrite()
        val left = pending.filter { it.first > after }
        val lines = left.take(if (running) BATCH else left.size).mapTo(mutableListOf()) { it.second }
        if (left.size <= BATCH && running) lines.add(JSONObject().put("kind", "alive").put("at", System.currentTimeMillis()).toString())
        return lines.joinToString(",", "[", "]")
    }

    @Synchronized
    private fun stop() {
        write("stop", System.currentTimeMillis())
        running = false
    }

    @Synchronized
    private fun write(kind: String, at: Long, fill: JSONObject.() -> Unit = {}) {
        if (!running) return
        // Follows the clock, so a new file does not repeat the IDs of a lost one.
        last = maxOf(last + 1, System.currentTimeMillis())
        val line = JSONObject().put("id", last).put("kind", kind).put("at", at).apply(fill).toString()
        pending.add(last to line)
        file.appendText(line + "\n")
    }

    private fun rewrite() {
        val next = File(file.path + ".new")
        next.writeText(pending.joinToString("") { it.second + "\n" })
        next.renameTo(file)
    }

    private fun read() {
        try {
            while (true) watch()
        } catch (e: Exception) {
            Log.e("Orisumi", "Cannot read the touch panel", e)
            write("failed", System.currentTimeMillis()) { put("error", e.message ?: e.toString()) }
            stop()
            ready.countDown()
        }
    }

    /** Returns when the kernel has dropped events. The next start makes that a gap. */
    private fun watch() {
        val panel = Panel.find()
        FileInputStream(panel.path).use { input ->
            write("start", System.currentTimeMillis())
            look()
            ready.countDown()
            val decoder = TouchDecoder(panel.slot, { finger ->
                checkAccess()
                screens[finger] = look()
            }) {
                checkAccess()
                save(it, panel)
            }
            val bytes = ByteArray(EVENT)
            val event = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
            val data = DataInputStream(input)
            do data.readFully(bytes) while (decoder.event(event.getLong(0) * 1000 + event.getLong(8) / 1000,
                    event.getShort(16).toInt(), event.getShort(18).toInt(), event.getInt(20)))
        }
    }

    private fun look(): Screen {
        val info = Displays.main()
        val sideways = info.rotation == Surface.ROTATION_90 || info.rotation == Surface.ROTATION_270
        val now = if (sideways) Screen(info.height, info.width, info.rotation) else info
        if (now.width != screen?.width || now.height != screen?.height)
            write("screen", System.currentTimeMillis()) { put("width", now.width).put("height", now.height) }
        screen = now
        return now
    }

    private fun save(press: Press, panel: Panel) {
        val held = screens.getValue(press.finger)
        fun JSONObject.at(x: Int?, y: Int?, names: Pair<String, String>) {
            if (x == null || y == null) return
            val (across, down) = held.place(x / (panel.maxX + 1.0), y / (panel.maxY + 1.0))
            put(names.first, (across * 10).roundToInt() / 10.0).put(names.second, (down * 10).roundToInt() / 10.0)
        }
        write("press", press.at) {
            put("finger", press.finger).put("rotation", held.rotation)
            at(press.x, press.y, "x" to "y")
            press.lift?.let {
                put("held", maxOf(0, it.at - press.at))
                at(it.x, it.y, "upX" to "upY")
            }
        }
    }

    private class Panel(val path: String, val slot: Int, val maxX: Int, val maxY: Int) {
        companion object {
            private val DEVICE = Regex("""add device \d+: (\S+)""")
            private val AXIS = Regex("""\b(002f|0035|0036)\s+: value (-?\d+), min 0, max (\d+)""")

            /** The first input device that reports the places of several fingers. */
            fun find(): Panel {
                var path = ""
                var slot = 0
                var maxX = 0
                val list = ProcessBuilder("getevent", "-p").redirectErrorStream(true).start()
                for (line in list.inputStream.bufferedReader().readLines()) {
                    DEVICE.find(line)?.let {
                        path = it.groupValues[1]
                        maxX = 0
                    }
                    val (axis, value, max) = AXIS.find(line)?.destructured ?: continue
                    when (axis) {
                        "002f" -> slot = value.toInt()
                        "0035" -> maxX = max.toInt()
                        "0036" -> if (maxX > 0) return Panel(path, slot, maxX, max.toInt())
                    }
                }
                error("no touch panel among the input devices")
            }
        }
    }

    /** A process without an app has no Context to ask. */
    private object Displays {
        private val global = Class.forName("android.hardware.display.DisplayManagerGlobal")
        private val instance = global.getMethod("getInstance").invoke(null)
        private val read = global.getMethod("getDisplayInfo", Int::class.java)

        /** The size of the picture as it is turned now. */
        fun main(): Screen {
            val info = read.invoke(instance, Display.DEFAULT_DISPLAY)!!
            fun field(name: String) = info.javaClass.getField(name).getInt(info)
            return Screen(field("logicalWidth"), field("logicalHeight"), field("rotation"))
        }
    }

    companion object {
        private const val BATCH = 2000
        private const val EVENT = 24

        /** "serve <file> <version> <package> <marker>" reads the panel; "ask <file> <request>" prints its answer. */
        @JvmStatic
        fun main(args: Array<String>) {
            val (mode, path, text) = args
            if (mode == "ask") return ask(path, text)
            Os.umask(63) // 0077
            // Two readers would record every touch twice, and only one can have the name.
            val server = try { LocalServerSocket(path) } catch (_: IOException) { exitProcess(1) }
            TouchReader(text, File(path), access(args[3], File(args[4]))).serve(server)
        }

        // A shell process has no application context. Check the system grants, not the app's last observation.
        @Suppress("DEPRECATION")
        private fun access(pkg: String, marker: File): () -> Boolean {
            Looper.prepareMainLooper()
            val activity = Class.forName("android.app.ActivityThread")
            val thread = activity.getMethod("systemMain").invoke(null)
            val context = activity.getMethod("getSystemContext").invoke(thread) as Context
            val pm = context.packageManager
            val uid = pm.getApplicationInfo(pkg, 0).uid
            val ops = context.getSystemService(AppOpsManager::class.java)!!
            return {
                marker.isFile &&
                    pm.checkPermission("moe.shizuku.manager.permission.API_V23", pkg) == PackageManager.PERMISSION_GRANTED &&
                    ops.unsafeCheckOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, uid, pkg) == AppOpsManager.MODE_ALLOWED
            }
        }

        private fun ask(path: String, request: String) = LocalSocket().use { socket ->
            try {
                socket.connect(LocalSocketAddress(path))
                socket.soTimeout = 10_000
                socket.outputStream.write("$request\n".toByteArray())
                System.out.write(socket.inputStream.readBytes())
                System.out.flush()
            } catch (_: IOException) {
                // Nobody is reading.
            }
        }
    }
}
