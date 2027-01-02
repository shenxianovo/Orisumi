package dev.orisumi

import android.Manifest.permission.ACCESS_BACKGROUND_LOCATION
import android.Manifest.permission.ACCESS_FINE_LOCATION
import android.annotation.SuppressLint
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.os.Looper
import android.provider.Settings
import android.util.Log
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import org.json.JSONArray
import org.json.JSONObject

internal enum class LocationProblem { NOT_ALLOWED, BACKGROUND_NOT_ALLOWED, DISABLED }

internal fun Context.locationProblem(): LocationProblem? = when {
    checkSelfPermission(ACCESS_FINE_LOCATION) != PackageManager.PERMISSION_GRANTED -> LocationProblem.NOT_ALLOWED
    !getSystemService(LocationManager::class.java)!!.isLocationEnabled -> LocationProblem.DISABLED
    checkSelfPermission(ACCESS_BACKGROUND_LOCATION) != PackageManager.PERMISSION_GRANTED -> LocationProblem.BACKGROUND_NOT_ALLOWED
    else -> null
}

private fun Context.bootId() = Settings.Global.getInt(contentResolver, Settings.Global.BOOT_COUNT).toString()

@Suppress("DEPRECATION")
private fun Location.sample(observed: Long, trigger: String) = JSONObject()
    .put("observedAt", observed).put("fixedAt", time).put("elapsedRealtimeNs", elapsedRealtimeNanos)
    .put("provider", provider.orEmpty()).put("trigger", trigger).put("latitude", latitude).put("longitude", longitude)
    .put("accuracyM", accuracy.takeIf { hasAccuracy() }).put("altitudeM", altitude.takeIf { hasAltitude() })
    .put("verticalAccuracyM", verticalAccuracyMeters.takeIf { hasVerticalAccuracy() })
    .put("speedMps", speed.takeIf { hasSpeed() }).put("speedAccuracyMps", speedAccuracyMetersPerSecond.takeIf { hasSpeedAccuracy() })
    .put("bearingDeg", bearing.takeIf { hasBearing() }).put("bearingAccuracyDeg", bearingAccuracyDegrees.takeIf { hasBearingAccuracy() })
    .put("isMock", if (Build.VERSION.SDK_INT >= 31) isMock else isFromMockProvider)

class PassiveLocationReceiver : BroadcastReceiver() {
    @Suppress("DEPRECATION")
    override fun onReceive(context: Context, intent: Intent) {
        val observed = System.currentTimeMillis()
        // In a batch KEY_LOCATION_CHANGED repeats the last element of KEY_LOCATIONS.
        val batch = if (Build.VERSION.SDK_INT >= 31)
            intent.getParcelableArrayExtra(LocationManager.KEY_LOCATIONS)?.filterIsInstance<Location>().orEmpty() else emptyList()
        val fixes = batch.ifEmpty { listOfNotNull(intent.getParcelableExtra<Location>(LocationManager.KEY_LOCATION_CHANGED)) }
        if (fixes.isEmpty()) return
        val pending = goAsync()
        deliveries.execute {
            try {
                (context.applicationContext as Orisumi).locations.receive(fixes, observed)
            } catch (e: Exception) {
                Log.e("Orisumi", "Cannot queue passive locations", e)
            } finally {
                pending.finish()
            }
        }
    }

    companion object {
        private val deliveries = Executors.newSingleThreadExecutor()

        internal fun drain() { deliveries.submit {}.get() }
    }
}

internal fun acceptPassive(observed: Long, pausedAt: Long, listening: Boolean) =
    if (pausedAt > 0) observed < pausedAt else listening

internal fun pollDue(now: Long, last: Long) = last == 0L || now < last || now - last >= 12 * 60_000L

/** The main thread can interrupt a worker waiting for a fix, including before the request starts. */
internal class LocationPoll {
    @Volatile var stopping = false
        private set
    @Volatile private var waiting: CompletableFuture<Location?>? = null

    fun pause() {
        stopping = true
        waiting?.cancel(false)
    }

    fun pauseHandled() { stopping = false }

    fun request(read: (CompletableFuture<Location?>) -> Location?): Location? {
        val answer = CompletableFuture<Location?>()
        waiting = answer
        try {
            return if (stopping) null else read(answer)
        } finally {
            waiting = null
        }
    }
}

internal class PassiveRegistration(private val change: (Boolean) -> Unit) {
    private var registered = false

    fun listen(enabled: Boolean): Boolean {
        if (enabled && registered) return true
        registered = false
        change(enabled)
        registered = enabled
        return registered
    }
}

internal class Locations(private val context: Context) {
    private val manager = context.getSystemService(LocationManager::class.java)!!
    private val prefs = context.getSharedPreferences("location", Context.MODE_PRIVATE)
    private val queue = JsonlQueue(context, "location")
    private val delivery by lazy {
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
        PendingIntent.getBroadcast(context, 0, Intent(context, PassiveLocationReceiver::class.java), flags)
    }
    val active = LocationPoll()

    @Synchronized fun receive(fixes: List<Location>, observed: Long) {
        if (!acceptPassive(observed, context.pausedAt, prefs.getBoolean("listening", false)) || context.locationProblem() != null) return
        val boot = context.bootId()
        val rows = fixes.map { it.sample(observed, "passive").put("bootId", boot) }
        queue.append(rows)
    }

    @SuppressLint("MissingPermission")
    private val registration = PassiveRegistration { enabled ->
        if (enabled) manager.requestLocationUpdates(LocationManager.PASSIVE_PROVIDER, 60_000L, 0f, delivery)
        else manager.removeUpdates(delivery)
    }

    @Synchronized fun listen(enabled: Boolean): Boolean {
        val listening = try {
            registration.listen(enabled && !active.stopping)
        } catch (e: RuntimeException) {
            Log.w("Orisumi", "Cannot change passive registration", e)
            false
        }
        if (prefs.getBoolean("listening", false) != listening)
            check(prefs.edit().putBoolean("listening", listening).commit())
        return listening
    }

    fun read(paused: Boolean, foreground: Boolean, poll: Boolean): JSONObject {
        // Delivery holds the registration lock. Wait outside it, before disabling passive reception.
        PassiveLocationReceiver.drain()
        val problem = context.locationProblem()
        val passive = listen(!paused && problem == null)
        val allowed = problem == null || foreground && problem == LocationProblem.BACKGROUND_NOT_ALLOWED
        val batch = JSONObject().put("bootId", context.bootId()).put("mode", if (passive) "notify" else "poll")
        val fixes = JSONArray(queue.read())
        batch.put("samples", fixes)
        if (paused) return batch.put("state", "paused")
        if (!allowed) return batch.put("state", if (problem == LocationProblem.DISABLED) "location_disabled" else "permission_denied")

        batch.put("state", "available")
        try {
            val providers = manager.allProviders
            val provider = listOfNotNull(
                if (Build.VERSION.SDK_INT >= 31) LocationManager.FUSED_PROVIDER else null,
                LocationManager.NETWORK_PROVIDER, LocationManager.GPS_PROVIDER
            ).firstOrNull { it in providers && manager.isProviderEnabled(it) }
            if (provider == null) return if (passive) batch else batch.put("state", "provider_unavailable")
            val now = System.currentTimeMillis()
            if (poll && !active.stopping && pollDue(now, prefs.getLong("last_poll_at", 0))) {
                prefs.edit().putLong("last_poll_at", now).apply()
                val location = current(provider)
                if (!active.stopping) {
                    if (location == null) batch.put("pollError", "No fix from $provider")
                    else fixes.put(location.sample(System.currentTimeMillis(), "poll").put("id", 0))
                }
            }
        } catch (_: TimeoutException) {
            batch.put("pollError", "Location request timed out")
        } catch (e: Exception) {
            if (!active.stopping) batch.put("pollError", e.toString())
        }
        return batch
    }

    fun confirm(id: Long) = queue.confirm(id)

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    private fun current(provider: String): Location? = active.request { answer ->
        if (Build.VERSION.SDK_INT >= 30) {
            val signal = CancellationSignal()
            try {
                manager.getCurrentLocation(provider, signal, context.mainExecutor) { answer.complete(it) }
                return@request answer.get(10, TimeUnit.SECONDS)
            } finally {
                signal.cancel()
            }
        }
        val listener = object : LocationListener {
            override fun onLocationChanged(location: Location) { answer.complete(location) }
            override fun onProviderDisabled(provider: String) { answer.complete(null) }
            override fun onProviderEnabled(provider: String) {}
            override fun onStatusChanged(provider: String?, status: Int, extras: Bundle?) {}
        }
        try {
            manager.requestSingleUpdate(provider, listener, Looper.getMainLooper())
            return@request answer.get(10, TimeUnit.SECONDS)
        } finally {
            manager.removeUpdates(listener)
        }
    }
}
