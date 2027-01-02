package dev.orisumi

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.Build
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import org.json.JSONObject

internal fun wifiName(value: String?): String? = value?.removeSurrounding("\"")
    ?.takeUnless { it.isEmpty() || it.equals("<unknown ssid>", ignoreCase = true) }

internal fun wifiAddress(value: String?): String? = value?.takeUnless { it.isEmpty() || it == "02:00:00:00:00:00" }

// Direct capabilities reads on Android 12+ omit location-sensitive fields. Wait only on the capture worker.
private fun ConnectivityManager.wifiInfo(): AccessPoint? {
    if (Build.VERSION.SDK_INT < 31) return null
    val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build()
    val answer = ArrayBlockingQueue<NetworkCapabilities>(1)
    val callback = object : ConnectivityManager.NetworkCallback(ConnectivityManager.NetworkCallback.FLAG_INCLUDE_LOCATION_INFO) {
        override fun onCapabilitiesChanged(changed: Network, capabilities: NetworkCapabilities) {
            answer.offer(capabilities)
        }
    }
    registerNetworkCallback(request, callback)
    return try {
        val capabilities = answer.poll(500, TimeUnit.MILLISECONDS) ?: return null
        // A matching network is connected even when its identifiers are redacted.
        (capabilities.transportInfo as? WifiInfo)?.accessPoint() ?: AccessPoint(null, null)
    } finally {
        unregisterNetworkCallback(callback)
    }
}

@Suppress("DEPRECATION")
internal fun Context.wifi(): JSONObject {
    val connectivity = getSystemService(ConnectivityManager::class.java)!!
    // A captive portal can leave cellular as the default network.
    val wifiTransports = sequence {
        for (network in connectivity.allNetworks)
            yield(connectivity.getNetworkCapabilities(network)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true)
    }
    return wifiSample(locationProblem(), wifiTransports, {
        try {
            connectivity.wifiInfo()
        } catch (_: RuntimeException) {
            // Registration can fail when the process reaches its callback limit or access changes.
            null
        }
    }) {
        try {
            applicationContext.getSystemService(WifiManager::class.java)?.connectionInfo?.accessPoint()
        } catch (_: SecurityException) {
            null
        }
    }
}

internal data class AccessPoint(val ssid: String?, val bssid: String?)

private fun WifiInfo.accessPoint() = AccessPoint(wifiName(ssid), wifiAddress(bssid))

internal fun wifiSample(problem: LocationProblem?, wifiTransports: Sequence<Boolean>,
                        read: () -> AccessPoint?, fallback: () -> AccessPoint?): JSONObject {
    val sample = JSONObject().put("observedAt", System.currentTimeMillis())
    val reason = when (problem) {
        LocationProblem.DISABLED -> "location_disabled"
        LocationProblem.NOT_ALLOWED -> "permission_denied"
        else -> null
    }
    var info = if (reason == null) read() else null
    if (info == null && wifiTransports.none { it })
        return sample.put("connected", false).put("ssid", "").put("bssid", "")

    sample.put("connected", true)
    if (reason != null) return sample.put("unavailableReason", reason)

    if (info?.ssid == null || info.bssid == null) {
        val other = fallback()
        // A handover between reads can make the second pair belong to another access point.
        if ((info?.ssid == null && info?.bssid == null) || (other?.ssid != null && other.bssid != null)) info = other
    }
    if (info?.ssid == null || info.bssid == null) sample.put("unavailableReason", "permission_denied")
    return sample.put("ssid", info?.ssid).put("bssid", info?.bssid)
}
