package dev.orisumi

import android.view.Surface
import org.junit.Assert.*
import org.junit.Test

class TouchDecoderTest {
    private val pressed = mutableListOf<Press>()
    private val landed = mutableListOf<Int>()
    private val decoder = TouchDecoder(0, { landed.add(it) }, pressed::add)

    private fun frame(at: Long, vararg events: Pair<Int, Int>) {
        for ((code, value) in events) decoder.event(at, 3, code, value)
        decoder.event(at, 0, 0, 0)
    }

    @Test fun aSlideKeepsItsTwoEnds() {
        frame(10, ID to 1, X to 100, Y to 200)
        frame(20, X to 150)
        frame(30, X to 180, Y to 210)
        assertTrue(pressed.isEmpty())
        frame(40, ID to -1)
        assertEquals(listOf(Press(10, 0, 100, 200, Lift(40, 180, 210))), pressed)
        // The kernel does not repeat a place that has not changed.
        frame(50, ID to 2, X to 181)
        frame(60, ID to -1)
        assertEquals(Press(50, 0, 181, 210, Lift(60, 181, 210)), pressed.last())
    }

    @Test fun twoFingersAreTwoPresses() {
        frame(10, ID to 1, X to 1, Y to 1, SLOT to 1, ID to 2, X to 2, Y to 2)
        frame(20, SLOT to 0, ID to -1)
        frame(30, SLOT to 1, X to 3)
        frame(40, ID to -1)
        assertEquals(listOf(0, 1), landed)
        assertEquals(listOf(Press(10, 0, 1, 1, Lift(20, 1, 1)), Press(10, 1, 2, 2, Lift(40, 3, 2))), pressed)
    }

    @Test fun aFingerLandsInTheReportThatLiftsTheLastOne() {
        frame(10, ID to 1, X to 1, Y to 2)
        frame(20, ID to -1, ID to 2, X to 8, Y to 9)
        frame(30, ID to -1)
        assertEquals(listOf(Press(10, 0, 1, 2, Lift(20, 1, 2)), Press(20, 0, 8, 9, Lift(30, 8, 9))), pressed)
    }

    @Test fun lostEventsLeaveTheLiftUnknown() {
        frame(10, ID to 1, X to 1, Y to 1)
        assertFalse(decoder.event(20, 0, 3, 0))
        assertEquals(listOf(Press(10, 0, 1, 1, null)), pressed)
    }

    @Test fun placesFollowTheTurnedPicture() {
        fun at(rotation: Int) = Screen(100, 200, rotation).place(0.1, 0.1)
        assertEquals(10.0 to 20.0, at(Surface.ROTATION_0))
        assertEquals(20.0 to 90.0, at(Surface.ROTATION_90))
        assertEquals(90.0 to 180.0, at(Surface.ROTATION_180))
        assertEquals(180.0 to 10.0, at(Surface.ROTATION_270))
    }

    private companion object {
        const val SLOT = 0x2f
        const val X = 0x35
        const val Y = 0x36
        const val ID = 0x39
    }
}
