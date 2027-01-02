package dev.orisumi

import org.junit.Assert.*
import org.junit.Test

class WifiTest {
    @Test fun mobileDataCanBeDefaultWhileCampusWifiIsConnected() {
        val campus = AccessPoint("campus", "aa:bb:cc:dd:ee:ff")
        val networks = sequenceOf(false, true)
        val callback = wifiSample(null, networks, { campus }) { error("already identified") }
        assertTrue(callback.getBoolean("connected"))
        assertEquals("campus", callback.getString("ssid"))
        val timeout = wifiSample(null, networks, { null }) { campus }
        assertTrue(timeout.getBoolean("connected"))
        assertEquals(campus.bssid, timeout.getString("bssid"))
    }

    @Test fun missingLocationAccessDoesNotTurnWifiIntoADisconnect() {
        val sample = wifiSample(LocationProblem.NOT_ALLOWED, sequenceOf(false, true),
            { error("access denied") }) { error("access denied") }
        assertTrue(sample.getBoolean("connected"))
        assertTrue(sample.isNull("ssid"))
        assertEquals("permission_denied", sample.getString("unavailableReason"))
    }

    @Test fun callbackTimeoutDiffersFromNoWifi() {
        val hidden = wifiSample(null, sequenceOf(true), { null }) { null }
        assertTrue(hidden.getBoolean("connected"))
        assertTrue(hidden.isNull("ssid"))
        val offline = wifiSample(null, sequenceOf(false), { null }) { error("disconnected") }
        assertFalse(offline.getBoolean("connected"))
        assertEquals("", offline.getString("ssid"))
    }

    @Test fun onlyTheOuterQuotesBelongToAndroid() {
        assertEquals(" café ", wifiName("\" café \""))
        assertEquals("\"home\"", wifiName("\"\"home\"\""))
        assertEquals("0x1234", wifiName("0x1234"))
        assertEquals("aa:bb:cc:dd:ee:ff", wifiAddress("aa:bb:cc:dd:ee:ff"))
    }

    @Test fun anUnreadableFieldIsUnknownEvenOnAConnectedNetwork() {
        for (name in listOf(null, "", "\"\"", "<unknown ssid>", "\"<unknown ssid>\"")) assertNull(wifiName(name))
        for (address in listOf(null, "", "02:00:00:00:00:00")) assertNull(wifiAddress(address))
    }
}
