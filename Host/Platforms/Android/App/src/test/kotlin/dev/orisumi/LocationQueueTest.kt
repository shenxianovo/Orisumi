package dev.orisumi

import java.nio.file.Files
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class LocationQueueTest {
    @Test fun queuedReadAndRestartRespectTheOriginalPause() {
        assertEquals(CaptureWindow(100, "pause"), captureWindow(150, null, 100))
        assertEquals(CaptureWindow(200, "read"), captureWindow(200, null, 0))
        assertEquals(CaptureWindow(90, "pause"), captureWindow(90, null, 100))
        assertEquals(CaptureWindow(210, "resume"), captureWindow(210, false, 100))
    }

    @Test fun deliveryUsesTheTimeTheBroadcastArrived() {
        assertTrue(acceptPassive(99, 100, true))
        assertTrue(acceptPassive(99, 100, false))
        assertFalse(acceptPassive(100, 100, true))
        assertFalse(acceptPassive(101, 100, true))
        assertFalse(acceptPassive(100, 0, false))
    }

    @Test fun refreshingTheScreenKeepsThePassiveRegistration() {
        val requests = mutableListOf<Boolean>()
        val registration = PassiveRegistration { requests.add(it) }
        repeat(3) { assertTrue(registration.listen(true)) }
        assertFalse(registration.listen(false))
        assertTrue(registration.listen(true))
        assertEquals(listOf(true, false, true), requests)
    }

    @Test fun foregroundRefreshAndPauseDuringPoll() {
        val last = 1_800_000_000_000L
        assertFalse(pollDue(last + 11 * 60_000, last))
        assertTrue(pollDue(last + 12 * 60_000, last))
        assertTrue(pollDue(last - 60_000, last))

        val poll = LocationPoll()
        poll.request { answer ->
            poll.pause()
            assertTrue(answer.isCancelled)
            null
        }
        poll.request { error("must not start a second request before the queued pause") }
        poll.pauseHandled()
        assertFalse(poll.stopping)
    }

    @Test fun restartAndDeliveryDuringCommit() {
        val dir = Files.createTempDirectory("location").toFile()
        try {
            val file = dir.resolve("location-queue.jsonl")
            var last = 0L
            fun reopen() = JsonlQueue(file) { count -> last.also { last += count } }
            fun row() = JSONObject().put("observedAt", 1234L)
            reopen().append(listOf(row(), row()))
            last++ // Reserved ID 3 before a crash in append.
            file.appendText("{\"id\":3")
            val queue = reopen()
            val batch = queue.read()
            assertEquals(listOf(1L, 2L), batch.map { it.getLong("id") })
            queue.append(row().put("kind", "connected"))
            queue.confirm(batch.last().getLong("id"))
            queue.confirm(2)
            assertEquals(listOf(4L), reopen().read().map { it.getLong("id") })
            queue.confirm(4)
            assertEquals(emptyList<JSONObject>(), queue.read())
            reopen().append(row())
            assertEquals(5L, reopen().read().single().getLong("id"))
        } finally {
            dir.deleteRecursively()
        }
    }
}
