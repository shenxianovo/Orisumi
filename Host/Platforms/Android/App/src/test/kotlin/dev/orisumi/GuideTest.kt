package dev.orisumi

import org.junit.Assert.*
import org.junit.Test

class GuideTest {
    private val all = Step.entries.toList()

    @Test fun asksForOneThingAtATime() {
        assertEquals(Guide(Step.ACCESS, 1, 5), Guide.of(all, all.toSet(), emptySet()))
        assertEquals(Guide(Step.BATTERY, 2, 5), Guide.of(all, setOf(Step.BATTERY, Step.AUTOSTART), emptySet()))
        assertEquals(Guide(Step.BATTERY, 2, 2), Guide.of(listOf(Step.ACCESS, Step.BATTERY), setOf(Step.BATTERY), emptySet()))
    }

    @Test fun whatWasPutOffIsNotAskedAgain() {
        assertEquals(Guide(Step.AUTOSTART, 3, 5), Guide.of(all, setOf(Step.BATTERY, Step.AUTOSTART), setOf(Step.BATTERY)))
        assertEquals(Guide(Step.NOTIFICATIONS, 5, 5), Guide.of(all, setOf(Step.LOCATION, Step.NOTIFICATIONS), setOf(Step.LOCATION)))
        assertNull(Guide.of(all, setOf(Step.BATTERY, Step.AUTOSTART), setOf(Step.BATTERY, Step.AUTOSTART)))
    }

    @Test fun onlyXiaomiHasAutostart() {
        assertTrue(Guide(Step.BATTERY, 2, all.size).onXiaomi)
        assertFalse(Guide.of(all - Step.AUTOSTART, setOf(Step.LOCATION), emptySet())!!.onXiaomi)
    }

    @Test fun accessThatWasTakenBackComesFirst() =
        assertEquals(Guide(Step.ACCESS, 1, 5), Guide.of(all, setOf(Step.ACCESS, Step.AUTOSTART), setOf(Step.BATTERY)))
}
