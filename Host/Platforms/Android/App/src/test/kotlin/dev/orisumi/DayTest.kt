package dev.orisumi

import java.time.LocalDate
import org.junit.Assert.*
import org.junit.Test

private const val MINUTE = 60_000L
private const val HOUR = 60 * MINUTE

class DayTest {
    private fun day(uses: List<Use>, gaps: List<Gap> = emptyList(), now: Long? = null) =
        Day(LocalDate.EPOCH, 0, 24 * HOUR, now, State(true, false, now, null, null), uses, emptyMap(), 0, 0, 0, gaps)

    @Test fun splitsUsesAtTheHour() {
        val hours = day(listOf(Use(HOUR - MINUTE, HOUR + 2 * MINUTE, "a")), now = 2 * HOUR - 1).hours()
        assertEquals(listOf(HOUR, 0L), hours.map { it.start })
        assertEquals(listOf(Use(HOUR, HOUR + 2 * MINUTE, "a")), hours[0].uses)
        assertEquals(listOf(Use(HOUR - MINUTE, HOUR, "a")), hours[1].uses)
    }

    @Test fun joinsHoursWithoutUse() {
        val hours = day(listOf(Use(3 * HOUR, 3 * HOUR + MINUTE, "a"))).hours()
        assertEquals(listOf(4 * HOUR to 24 * HOUR, 3 * HOUR to 4 * HOUR, 0L to 3 * HOUR), hours.map { it.start to it.end })
        assertEquals(listOf(true, false, true), hours.map { it.quiet })
    }

    @Test fun keepsHoursWithoutCaptureApart() {
        val gap = Gap(5 * HOUR, 8 * HOUR + 10 * MINUTE, "interrupted")
        val hours = day(listOf(Use(8 * HOUR + 20 * MINUTE, 9 * HOUR, "a")), listOf(gap), now = 9 * HOUR - 1).hours()
        assertEquals(listOf(8 * HOUR to null, 5 * HOUR to "interrupted", 0L to null), hours.map { it.start to it.gone })
        assertEquals(listOf(Gap(8 * HOUR, 8 * HOUR + 10 * MINUTE, "interrupted")), hours[0].gaps)
    }

    @Test fun anHourCapturedInPartIsNotCalledUnused() {
        val gaps = listOf(Gap(0, 2 * HOUR + 20 * MINUTE, "none"), Gap(5 * HOUR, 5 * HOUR + 40 * MINUTE, "interrupted"))
        val hours = day(emptyList(), gaps, now = 7 * HOUR - 1).hours()
        assertEquals(listOf(6 * HOUR, 5 * HOUR, 3 * HOUR, 2 * HOUR, 0L), hours.map { it.start })
        assertEquals(listOf(true, false, true, false, true), hours.map { it.quiet })
        assertFalse(hours.unseen)
        assertTrue(day(emptyList(), listOf(Gap(0, 24 * HOUR, "none"))).hours().unseen)
        assertFalse(day(emptyList(), listOf(Gap(0, 24 * HOUR, "interrupted"))).hours().unseen)
    }

    @Test fun joinsAMomentWithoutAnApp() {
        val uses = listOf(Use(0, MINUTE, "a"), Use(MINUTE + 1000, 2 * MINUTE, "a"), Use(3 * MINUTE, 4 * MINUTE, "a"), Use(4 * MINUTE, 9 * MINUTE, "b"))
        val hour = day(uses, now = 10 * MINUTE).hours().single()
        assertEquals(listOf(Use(0, 2 * MINUTE, "a"), Use(3 * MINUTE, 4 * MINUTE, "a"), Use(4 * MINUTE, 9 * MINUTE, "b")), hour.boxes())
        // Joined for the eye only: the second between them was no use.
        assertEquals(listOf(Use(4 * MINUTE, 9 * MINUTE, "b"), Use(0, 3 * MINUTE - 1000, "a")), hour.totals())
    }

    @Test fun givesAnIconItsNearestPaint() {
        val paints = listOf("#ff5a2b", "#5f9f38", "#2f5fe8").map(::paint)
        val greys = listOf("#3a3f46", "#f6f8fa").map(::paint)
        fun of(vararg pixels: String) = paintOf(IntArray(pixels.size) { paint(pixels[it]) }, paints, greys)
        assertEquals(paints[2], of("#ffffff", "#ffffff", "#0a7cff"))
        assertEquals(paints[0], of("#f03020", "#f03020", "#30a040"))
        assertEquals(greys[1], of("#ffffff", "#ffffff", "#fafafa"))
        assertEquals(greys[0], of("#000000", "#111111"))
        assertNull(paintOf(IntArray(4), paints, greys))
        assertEquals(0x21ffffff, paint("#ffffff21"))
    }

    @Test fun remembersARound() {
        fun peer(name: String, outcome: String = "completed", records: Long = 5, reached: Boolean = true) =
            PeerResult(name, outcome, reached, null, null, null, records, 1000, 500, 250)
        val round = SyncRound(7, listOf(peer("mac"), peer("pc", "failed", 0, reached = false)), null)
        assertEquals(round, SyncRound.read(round.write()))
        assertEquals("out_unreachable" to "unreachable_note", round.trouble to round.missed?.advice)
        assertEquals(5L to 4000L, round.records to round.speed)
        val stopped = SyncRound(0, listOf(peer("mac", "stopped", 0)), null)
        assertTrue(stopped.trouble == "out_stopped" && stopped.moved)
        val second = SyncRound(0, listOf(peer("mac", "failed", 0, reached = false), peer("pc", "stopped", 0)), null)
        assertEquals("pc" to "out_stopped", second.missed?.peer to second.trouble)
        assertNull(SyncRound.read("{}"))
        assertFalse(SyncRound(0, listOf(peer("mac", records = 0)), null).moved)
        assertNull(SyncRound(0, listOf(peer("mac")), null).trouble)
        val none = SyncRound(0, emptyList(), "no_round")
        assertEquals("no_round" to "out_none", SyncRound.read(none.write())!!.let { it.problem to it.trouble })
    }

    @Test fun refusalAdviceUsesTheCode() {
        val refused = PeerResult("mac", "refused", true, "source_not_subscribed", "android", "来源未订阅", 0, 1000, 500, 0)
        val round = SyncRound(7, listOf(refused), null)
        assertEquals(round, SyncRound.read(round.write()))
        assertEquals("refused_source", round.missed?.advice)
        assertEquals("refused_protocol", refused.copy(errorCode = "protocol_mismatch").advice)
        assertEquals("refused_contract", refused.copy(errorCode = "contract_mismatch").advice)
        assertEquals("refused_instance", refused.copy(errorCode = "instance_mismatch").advice)
        assertEquals("refused_other", refused.copy(errorCode = "segment_refused").advice)

        val old = SyncRound.read("""{"at":7,"peers":[{"peer":"mac","outcome":"refused","reached":true,
            "error":"Protocol mismatch","records":0,"bytes":1000,"milliseconds":500,"sending":0}]}""")!!.peers.single()
        assertNull(old.errorCode)
        assertNull(old.errorSource)
        assertEquals("refused_other", old.advice)
    }
}
