package app.airhand.android.controller

import app.airhand.android.core.ServerState
import app.airhand.android.data.SavedDevice
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DevicePresenceTest {
    @Test fun statusesAndLastSeenParseWithoutGuessingOffline() {
        assertEquals(DeviceAvailability.Unknown, DeviceAvailability.parse("future"))
        assertEquals(null, DevicePresence.parse(JSONObject("""{"state":"unknown","lastSeenMs":null}""")).lastSeenMs)
        assertEquals(123L, DevicePresence.parse(JSONObject("""{"state":"offline","lastSeenMs":123}""")).lastSeenMs)
    }
    @Test fun onlyAConfirmedOnlinePairedDeviceCanConnect() {
        val device = SavedDevice("123456", hostKey = "ab".repeat(32))
        for (state in DeviceAvailability.entries) {
            val status = DevicePresence(state, 123, true)
            assertEquals(state, DevicePresence.state(device, status, ServerState.Connected))
            assertEquals(DeviceAvailability.Unknown, DevicePresence.state(device, status, ServerState.Connecting))
            assertEquals(DeviceAvailability.Unpaired, DevicePresence.state(device.copy(hostKey = null), status, ServerState.Connected))
        }
        assertEquals(DeviceAvailability.Unknown, DevicePresence.state(device, null, ServerState.Connected))
    }
}
