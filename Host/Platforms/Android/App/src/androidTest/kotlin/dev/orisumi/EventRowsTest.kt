package dev.orisumi

import android.view.ContextThemeWrapper
import android.view.LayoutInflater
import android.view.View
import android.widget.TextView
import androidx.test.platform.app.InstrumentationRegistry
import dev.orisumi.ui.R
import org.junit.Assert.*
import org.junit.Test

class EventRowsTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val context = ContextThemeWrapper(instrumentation.targetContext, R.style.Orisumi)

    @Test fun recycleAnExpandedApplicationRowForAScreenEvent() = instrumentation.runOnMainSync {
        val app = Entry(1000, Kind.RESUMED, "dev.example", "demo.Main", "Demo", 2000)
        val screen = Entry(900, Kind.SCREEN_ON, "", "", "", 2000)
        val view = LayoutInflater.from(context).inflate(R.layout.event, null)
        val holder = EventHolder(view) {}
        fun shows(id: Int) = view.findViewById<View>(id).visibility == View.VISIBLE
        holder.bind(EventRow(app, hour = 1, open = true), null)
        assertTrue(shows(R.id.hour) && shows(R.id.subtitle) && shows(R.id.detail))
        holder.bind(EventRow(screen, hour = null, open = false), null)
        assertFalse(shows(R.id.hour) || shows(R.id.subtitle) || shows(R.id.detail))
        assertEquals("屏幕亮起", view.findViewById<TextView>(R.id.title).text)
    }

    @Test fun describeARoundByWhatArrived() {
        fun peer(name: String, outcome: String = "completed", records: Long = 5, reached: Boolean = true) =
            PeerResult(name, outcome, reached, null, records, 1000, 500, 250)
        assertEquals("已发到 mac", SyncRound(0, listOf(peer("mac")), null).headline)
        assertEquals("mac 已是最新", SyncRound(0, listOf(peer("mac", records = 0)), null).headline)
        val missed = SyncRound(0, listOf(peer("mac"), peer("pc", "failed", 0, reached = false)), null)
        assertTrue(missed.failed && missed.headline == "2 台电脑中有 1 台没有收到" && missed.advice.startsWith("连不上 pc。"))
        val stopped = SyncRound(0, listOf(peer("mac", "stopped", 0)), null)
        assertTrue(!stopped.failed && stopped.headline == "已停止")
        assertTrue(stopped.moved)
        assertFalse(SyncRound(0, listOf(peer("mac", records = 0)), null).moved)
        assertEquals(4000, SyncRound(0, listOf(peer("mac")), null).speed)
        assertEquals(7, SyncRound(0, listOf(peer("mac"), peer("pc", records = 2)), null).records)
    }
}
