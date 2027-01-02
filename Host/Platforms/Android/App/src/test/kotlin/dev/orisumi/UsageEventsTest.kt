package dev.orisumi

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class UsageEventsTest {
    @Test
    fun mapsMediaPlaybackInteractionsOnly() {
        assertEquals("MEDIA_START", interactionKind("android.media", "start"))
        assertEquals("MEDIA_STOP", interactionKind("android.media", "stop"))
        assertNull(interactionKind("android.media", "pause"))
        assertNull(interactionKind("other.category", "start"))
        assertNull(interactionKind(null, "start"))
        assertNull(interactionKind("android.media", null))
    }
}
