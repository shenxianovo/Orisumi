package dev.orisumi

import android.widget.ListView
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.*
import org.junit.Test

class EventRowsTest {
    @Test fun populateThenRecycleAnExpandedApplicationRowForAScreenEvent() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        instrumentation.runOnMainSync {
            val list = ListView(instrumentation.targetContext)
            val adapter = EventRows(list.context)
            val app = Entry(1000, Kind.RESUMED, "dev.example", "demo.Main", "Demo", 2000)
            val screen = Entry(900, Kind.SCREEN_ON, "", "", "", 2000)
            adapter.show(listOf(app, screen))
            val row = adapter.getView(0, null, list)
            adapter.toggle(app)
            adapter.getView(0, row, list)
            assertEquals(2, adapter.count)
            assertSame(row, adapter.getView(1, row, list))
        }
    }
}
