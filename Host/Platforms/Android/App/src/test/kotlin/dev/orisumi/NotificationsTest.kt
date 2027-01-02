package dev.orisumi

import android.service.notification.NotificationListenerService.*
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class NotificationsTest {
    private val first = NotificationMeta("chat", "friends", "msg", "group", false, false, 100)

    @Test fun failedMediaStartupRetriesWithoutRestartingNotifications() {
        val events = mutableListOf<JSONObject>()
        var starts = 0
        var stops = 0
        var current = JSONArray()
        val listener = ListenerCapture { events.add(it) }
        fun refresh() = listener.refresh({
            object : MediaFeed {
                override fun start(): JSONArray? = if (++starts == 1) null else current
                override fun snapshot() = current
                override fun stop() { stops++ }
            }
        }) { JSONArray().put(first.event("chat:1", "snapshot")) }

        assertNull(refresh())
        assertTrue(listener.recording)
        assertEquals(1, stops)
        assertEquals("media_session", events.single { it.getString("kind") == "error" }.getString("scope"))
        val baseline = events.single { it.getString("kind") == "connected" }
        assertFalse(baseline.has("media"))
        assertEquals(1, baseline.getJSONArray("notifications").length())

        assertEquals(0, refresh()!!.length())
        assertEquals("media_snapshot", events.last().getString("kind"))
        assertEquals(0, events.last().getJSONArray("media").length())
        current = JSONArray().put(JSONObject().put("key", "player/1"))
        assertEquals("player/1", refresh()!!.getJSONObject(0).getString("key"))
        assertEquals(2, starts)
        assertEquals(3, events.size)

        listener.stop()
        assertFalse(listener.recording)
        assertEquals(2, stops)
        refresh()
        assertEquals("connected", events.last().getString("kind"))
        assertEquals("player/1", events.last().getJSONArray("media").getJSONObject(0).getString("key"))
    }

    @Test fun aFailedMediaReadAndAnEmptySessionListHaveDifferentCoverage() {
        val failed = listenerBatch("connected", null, JSONArray())
        assertEquals("connected", failed.getString("state"))
        assertEquals("read_failed", failed.getString("mediaState"))
        assertFalse(failed.has("currentMedia"))
        val empty = listenerBatch("connected", JSONArray(), JSONArray())
        assertEquals("connected", empty.getString("mediaState"))
        assertEquals(0, empty.getJSONArray("currentMedia").length())
        assertEquals("paused", listenerBatch("paused", null, JSONArray()).getString("mediaState"))
    }

    @Test fun anotherMessageInTheSameChatIsAnUpdate() {
        assertEquals("posted", first.change(null))
        assertNull(first.change(first))
        assertEquals("updated", first.copy(postTime = 101).change(first))
    }

    @Test fun ongoingProgressRefreshesAreSilentButMetadataChangesAreNot() {
        val progress = first.copy(isOngoing = true)
        assertEquals("updated", progress.change(first))
        assertNull(progress.copy(postTime = 101).change(progress))
        assertEquals("updated", progress.copy(category = "transport").change(progress))
        assertEquals("updated", progress.copy(isGroupSummary = true).change(progress))
        assertEquals("updated", first.change(progress))
    }

    @Test fun removalReasonsKeepTheSourceOfTheDismissal() {
        assertEquals("click", removalReason(REASON_CLICK))
        assertEquals("cancel", removalReason(REASON_CANCEL))
        assertEquals("app_cancel", removalReason(REASON_APP_CANCEL))
        assertEquals("timeout", removalReason(REASON_TIMEOUT))
        assertEquals("assistant_cancel", removalReason(REASON_ASSISTANT_CANCEL))
        assertEquals("lockdown", removalReason(REASON_LOCKDOWN))
        assertEquals("code_305", removalReason(305))
        val row = first.event("a", "removed", 200, removalReason(REASON_CLICK))
        assertEquals(200L, row.getLong("occurredAt"))
        assertEquals("click", row.getString("removeReason"))
    }
}
