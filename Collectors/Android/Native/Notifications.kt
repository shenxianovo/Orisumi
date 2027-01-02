package dev.orisumi

import android.app.Notification
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.service.notification.NotificationListenerService
import android.service.notification.NotificationListenerService.*
import android.service.notification.StatusBarNotification
import android.util.Log
import java.util.concurrent.Executors
import java.util.concurrent.FutureTask
import org.json.JSONArray
import org.json.JSONObject

internal enum class NotificationProblem { NOT_ALLOWED, NOT_CONNECTED }

internal val Context.listenerComponent get() = ComponentName(this, OrisumiNotificationListener::class.java)

internal fun Context.notificationProblem(): NotificationProblem? = when {
    !getSystemService(NotificationManager::class.java)!!.isNotificationListenerAccessGranted(listenerComponent) ->
        NotificationProblem.NOT_ALLOWED
    !OrisumiNotificationListener.connected -> NotificationProblem.NOT_CONNECTED
    else -> null
}

internal data class NotificationMeta(
    val packageName: String, val channelId: String?, val category: String?, val groupKey: String?,
    val isOngoing: Boolean, val isGroupSummary: Boolean, val postTime: Long
) {
    fun change(previous: NotificationMeta?): String? = when {
        previous == null -> "posted"
        this == previous || isOngoing && this == previous.copy(postTime = postTime) -> null
        else -> "updated"
    }

    fun event(key: String, kind: String, occurredAt: Long = postTime, reason: String? = null) = JSONObject()
        .put("key", key).put("eventKind", kind).put("occurredAt", occurredAt).put("packageName", packageName)
        .put("channelId", channelId).put("category", category).put("groupKey", groupKey)
        .put("isOngoing", isOngoing).put("isGroupSummary", isGroupSummary).put("removeReason", reason)
}

private fun StatusBarNotification.metadata() = NotificationMeta(
    packageName, notification.channelId, notification.category, groupKey.takeIf { isGroup },
    isOngoing, notification.flags and Notification.FLAG_GROUP_SUMMARY != 0, postTime
)

internal fun removalReason(reason: Int) = when (reason) {
    REASON_CLICK -> "click"
    REASON_CANCEL -> "cancel"
    REASON_CANCEL_ALL -> "cancel_all"
    REASON_ERROR -> "error"
    REASON_PACKAGE_CHANGED -> "package_changed"
    REASON_USER_STOPPED -> "user_stopped"
    REASON_PACKAGE_BANNED -> "package_banned"
    REASON_APP_CANCEL -> "app_cancel"
    REASON_APP_CANCEL_ALL -> "app_cancel_all"
    REASON_LISTENER_CANCEL -> "listener_cancel"
    REASON_LISTENER_CANCEL_ALL -> "listener_cancel_all"
    REASON_GROUP_SUMMARY_CANCELED -> "group_summary_canceled"
    REASON_GROUP_OPTIMIZATION -> "group_optimization"
    REASON_PACKAGE_SUSPENDED -> "package_suspended"
    REASON_PROFILE_TURNED_OFF -> "profile_turned_off"
    REASON_UNAUTOBUNDLED -> "unautobundled"
    REASON_CHANNEL_BANNED -> "channel_banned"
    REASON_SNOOZED -> "snoozed"
    REASON_TIMEOUT -> "timeout"
    REASON_CHANNEL_REMOVED -> "channel_removed"
    REASON_CLEAR_DATA -> "clear_data"
    REASON_ASSISTANT_CANCEL -> "assistant_cancel"
    REASON_LOCKDOWN -> "lockdown"
    REASON_BUNDLE_DISMISSED -> "bundle_dismissed"
    else -> "code_$reason"
}

internal fun listenerEvent(kind: String, observed: Long = System.currentTimeMillis()) =
    JSONObject().put("kind", kind).put("observedAt", observed)

internal fun listenerBatch(state: String, media: JSONArray?, events: JSONArray) = JSONObject()
    .put("state", state).put("events", events).put("currentMedia", media)
    .put("mediaState", if (state == "connected" && media == null) "read_failed" else state)

internal interface MediaFeed {
    fun start(): JSONArray?
    fun snapshot(): JSONArray
    fun stop()
}

// Notification delivery continues if media registration or the initial controller read fails.
internal class ListenerCapture(private val send: (JSONObject) -> Unit) {
    var recording = false
        private set
    private var sessions: MediaFeed? = null

    fun refresh(createMedia: () -> MediaFeed, notifications: () -> JSONArray): JSONArray? {
        sessions?.let { return it.snapshot() }
        val connecting = !recording
        recording = true
        val row = listenerEvent(if (connecting) "connected" else "media_snapshot")
        val snapshot = try {
            sessions = createMedia()
            sessions?.start()
        } catch (_: RuntimeException) {
            null
        }
        if (snapshot == null) {
            sessions?.stop()
            sessions = null
            send(listenerEvent("error").put("scope", "media_session"))
        } else row.put("media", snapshot)
        if (connecting) {
            try {
                row.put("notifications", notifications())
            } catch (_: RuntimeException) {
                send(listenerEvent("error").put("scope", "notification"))
            }
        }
        if (connecting || snapshot != null) send(row)
        return snapshot
    }

    fun stop() {
        recording = false
        sessions?.stop()
        sessions = null
    }
}

// Android dispatches both listeners on the main looper. Only whitelisted fields leave this thread.
class OrisumiNotificationListener : NotificationListenerService() {
    companion object {
        @Volatile private var current: OrisumiNotificationListener? = null
        internal val connected get() = current != null
        private val deliveries = Executors.newSingleThreadExecutor()

        /** Capture the connection state and enqueue a read at the same point in callback order. */
        internal fun refresh(context: Context, paused: Boolean): JSONObject {
            val update = FutureTask {
                val state = if (paused || context.capturePaused) "paused" else when (context.notificationProblem()) {
                    NotificationProblem.NOT_ALLOWED -> "permission_denied"
                    NotificationProblem.NOT_CONNECTED -> "not_connected"
                    null -> "connected"
                }
                val media = if (state == "connected") current?.startListening() else {
                    current?.stopListening()
                    null
                }
                deliveries.submit<JSONObject> {
                    listenerBatch(state, media, JSONArray(context.notificationQueue.read()))
                }
            }
            context.mainExecutor.execute(update)
            return update.get().get()
        }
    }

    private val notifications = mutableMapOf<String, NotificationMeta>()
    private val capture = ListenerCapture(::send)
    private val recording get() = capture.recording && !capturePaused

    private fun send(row: JSONObject) {
        val queue = notificationQueue
        deliveries.execute {
            try {
                queue.append(row)
            } catch (_: Exception) {
                Log.e("Orisumi", "Cannot queue notification listener event")
            }
        }
    }

    private fun startListening(): JSONArray? {
        if (capturePaused) return null
        return capture.refresh({ MediaSessions(this, { recording }, ::send) }) {
            val snapshot = JSONArray()
            for (item in checkNotNull(activeNotifications)) {
                if (item.packageName == packageName) continue
                val meta = item.metadata()
                notifications[item.key] = meta
                snapshot.put(meta.event(item.key, "snapshot"))
            }
            snapshot
        }
    }

    private fun stopListening() {
        capture.stop()
        notifications.clear()
    }

    override fun onListenerConnected() {
        current?.stopListening()
        current = this
        startListening()
        (application as Orisumi).background(poll = false) {}
    }

    override fun onListenerDisconnected() = disconnect()

    override fun onDestroy() {
        disconnect()
        super.onDestroy()
    }

    private fun disconnect() {
        if (current !== this) return
        current = null
        if (recording) send(listenerEvent("disconnected"))
        stopListening()
        (application as Orisumi).background(poll = false) {}
    }

    private inline fun notification(item: StatusBarNotification, event: (Long) -> JSONObject?) {
        if (!recording || item.packageName == packageName) return
        val observed = System.currentTimeMillis()
        try {
            val data = event(observed) ?: return
            send(listenerEvent("notification", observed).put("notification", data))
        } catch (_: RuntimeException) {
            send(listenerEvent("error", observed).put("scope", "notification"))
        }
    }

    override fun onNotificationPosted(sbn: StatusBarNotification) {
        notification(sbn) {
            val meta = sbn.metadata()
            meta.change(notifications.put(sbn.key, meta))?.let { meta.event(sbn.key, it) }
        }
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification, rankingMap: RankingMap, reason: Int) {
        notification(sbn) { observed ->
            val meta = notifications.remove(sbn.key) ?: sbn.metadata()
            meta.event(sbn.key, "removed", observed, removalReason(reason))
        }
    }
}
