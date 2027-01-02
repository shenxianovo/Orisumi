package dev.orisumi

import android.media.session.PlaybackState.*
import org.junit.Assert.*
import org.junit.Test

class MediaSessionsTest {
    private val playing = MediaReading("playing", 1.5f, 10_000, 3_000, "A", "B", "C", 60_000)

    @Test fun seeksAreMeasuredAgainstPlaybackAtTheLastKnownSpeed() {
        val progress = playing.copy(updateTime = 7_000, positionMs = 16_000)
        assertFalse(progress.changedFrom(playing))
        assertFalse(progress.copy(positionMs = 17_999).changedFrom(playing))
        assertTrue(progress.copy(positionMs = 18_000).changedFrom(playing))
        assertTrue(progress.copy(positionMs = 14_000).changedFrom(playing))
        val paused = playing.copy(state = "paused")
        assertFalse(paused.copy(updateTime = 30_000).changedFrom(paused))
    }

    @Test fun stateAndMetadataChangesAreImmediate() {
        assertTrue(playing.copy(state = playbackName(STATE_PAUSED)).changedFrom(playing))
        assertTrue(playing.copy(speed = 1f).changedFrom(playing))
        assertTrue(playing.copy(title = "D").changedFrom(playing))
        assertTrue(playing.copy(positionMs = null).changedFrom(playing))
        assertTrue(playing.copy(durationMs = null).changedFrom(playing))
        assertEquals("code_305", playbackName(305))
    }

    @Test fun liveAndUnknownDurationsAreAbsent() {
        assertNull(mediaDuration(-1))
        assertNull(mediaDuration(0))
        assertNull(mediaDuration(null))
        assertEquals(60_000L, mediaDuration(60_000))
    }
}
