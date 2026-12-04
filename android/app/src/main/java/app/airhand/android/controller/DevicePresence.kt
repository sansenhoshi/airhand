package app.airhand.android.controller

import app.airhand.android.core.ServerState
import app.airhand.android.data.SavedDevice
import org.json.JSONObject

enum class DeviceAvailability(val wire: String) {
    Online("online"), Offline("offline"), Unknown("unknown"), Unpaired("unpaired");
    companion object {
        fun parse(wire: String) = entries.firstOrNull { it.wire == wire } ?: Unknown
    }
}

data class DevicePresence(val state: DeviceAvailability, val lastSeenMs: Long?, val preview: Boolean) {
    companion object {
        fun validIdentity(key: String?): Boolean = key != null && key.length == 64 && key.any { it != '0' } && key.all { it in "0123456789abcdefABCDEF" }
        fun parse(o: JSONObject) = DevicePresence(
            DeviceAvailability.parse(o.optString("state")),
            if (o.isNull("lastSeenMs")) null else o.optLong("lastSeenMs").takeIf { it > 0 },
            o.optBoolean("preview"),
        )

        fun state(device: SavedDevice, presence: DevicePresence?, server: ServerState): DeviceAvailability = when {
            server !is ServerState.Connected -> DeviceAvailability.Unknown
            !validIdentity(device.hostKey) -> DeviceAvailability.Unpaired
            else -> presence?.state ?: DeviceAvailability.Unknown
        }
    }
}

data class DevicePreview(val png: ByteArray, val capturedMs: Long)
