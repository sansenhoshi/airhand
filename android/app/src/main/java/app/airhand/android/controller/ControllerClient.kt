package app.airhand.android.controller

import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Log
import app.airhand.android.core.Native
import app.airhand.android.core.Problem
import app.airhand.android.core.ServerState
import app.airhand.android.data.SettingsStore
import app.airhand.android.data.DeviceStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import org.json.JSONArray
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import org.json.JSONObject
import kotlin.concurrent.thread

/**
 * 控制端与中转服务器的连接（Rust 的 `ControllerService`）：应用在前台、或者有会话时保持连接，
 * 掉线后 Rust 那边自动重连。应用退到后台、也没有会话一段时间后断开，省电。
 */
class ControllerClient(private val settings: SettingsStore, private val devices: DeviceStore) {
    private val lock = Any()

    @Volatile
    private var handle = 0L
    private var foreground = false
    private var users = 0
    private val main = Handler(Looper.getMainLooper())
    private val stopLater = Runnable {
        synchronized(lock) {
            if (!foreground && users == 0) stopLocked()
        }
    }

    private val _server = MutableStateFlow<ServerState>(ServerState.Connecting)
    val server: StateFlow<ServerState> = _server.asStateFlow()

    private val _deviceStatuses = MutableStateFlow<Map<String, DevicePresence>>(emptyMap())
    val deviceStatuses = _deviceStatuses.asStateFlow()
    private val _devicePreviews = MutableStateFlow<Map<String, DevicePreview>>(emptyMap())
    val devicePreviews = _devicePreviews.asStateFlow()
    private var subscribed = ""
    private var lastPreviewAt = 0L
    private var previewCode: String? = null
    private val previewLater = Runnable { synchronized(lock) {
        val code = previewCode ?: return@synchronized
        val status = _deviceStatuses.value[code]
        if (handle == 0L || status?.state != DeviceAvailability.Online || !status.preview) return@synchronized
        lastPreviewAt = android.os.SystemClock.elapsedRealtime()
        runCatching { Native.ctlCall(handle, JSONObject().put("cmd", "devicePreview").put("code", code.toInt()).toString()) }
    } }
    private val subscribeLater = Runnable { synchronized(lock) {
        if (handle == 0L) return@synchronized
        val list = JSONArray()
        devices.flow.value.filter { DevicePresence.validIdentity(it.hostKey) && it.code.toIntOrNull() in 100000..999999 }.forEach { d ->
            list.put(JSONObject().put("code", d.code.toInt()).put("hostKey", d.hostKey).put("resume", Resume.toJson(d.resume)))
        }
        val signature = list.toString()
        if (signature == subscribed) return@synchronized
        val result = runCatching { JSONObject(Native.ctlCall(handle, JSONObject().put("cmd", "watchDevices").put("devices", list).toString())) }.getOrNull()
        if (result != null && !result.has("err")) subscribed = signature
        else main.postDelayed(subscribeLaterTask(), 1500)
    } }
    private fun subscribeLaterTask(): Runnable = subscribeLater
    private fun scheduleSubscription() { main.removeCallbacks(subscribeLater); main.postDelayed(subscribeLater, 500) }
    private fun unknownDevices() {
        _deviceStatuses.value = _deviceStatuses.value.mapValues { (_, s) -> s.copy(state = DeviceAvailability.Unknown, preview = false) }
        _devicePreviews.value = emptyMap()
        main.removeCallbacks(previewLater)
    }

    init {
        CoroutineScope(SupervisorJob() + Dispatchers.Default).launch {
            var keys = emptyMap<String, String?>()
            devices.flow.collect { list -> synchronized(lock) {
                val next = list.associate { it.code to it.hostKey }
                _deviceStatuses.value = _deviceStatuses.value.filterKeys { it in next && next[it] == keys[it] }
                _devicePreviews.value = _devicePreviews.value.filterKeys { it in next && next[it] == keys[it] }
                keys = next
                scheduleSubscription()
            } }
        }
    }

    fun requestDevicePreview(code: String) = synchronized(lock) {
        previewCode = code
        main.removeCallbacks(previewLater)
        val wait = (5000L - (android.os.SystemClock.elapsedRealtime() - lastPreviewAt)).coerceAtLeast(0)
        main.postDelayed(previewLater, wait)
    }

    fun cancelDevicePreview(code: String) = synchronized(lock) {
        if (previewCode == code) { main.removeCallbacks(previewLater); previewCode = null }
    }

    private val _hostOnline = MutableSharedFlow<String>(extraBufferCapacity = 16)

    /** 在等的被控端（6 位控制码）重新上线了 */
    val hostOnline: SharedFlow<String> = _hostOnline.asSharedFlow()

    /** 应用进入 / 离开前台 */
    fun setForeground(fg: Boolean) = synchronized(lock) {
        foreground = fg
        if (fg) {
            main.removeCallbacks(stopLater)
            startLocked()
        } else if (users == 0) {
            main.removeCallbacks(stopLater)
            main.postDelayed(stopLater, IDLE_STOP_MS)
        }
    }

    /** 会话开始用这条连接（会话结束时 [release]） */
    fun acquire() = synchronized(lock) {
        users++
        main.removeCallbacks(stopLater)
        startLocked()
    }

    fun release() = synchronized(lock) {
        users = (users - 1).coerceAtLeast(0)
        if (users == 0 && !foreground) {
            main.removeCallbacks(stopLater)
            main.postDelayed(stopLater, IDLE_STOP_MS)
        }
    }

    /** 服务器设置变了：用新设置重新连接（正在进行的会话会断开） */
    fun restart() = synchronized(lock) {
        stopLocked()
        _deviceStatuses.value = emptyMap()
        if (foreground || users > 0) startLocked()
    }

    private fun startLocked() {
        if (handle != 0L) return
        val s = settings.value
        val cfg = JSONObject()
            .put("server", s.server)
            .put("fingerprint", s.fingerprint)
            .put("trust", s.trustJson())
            .put("name", settings.deviceName())
            .put("os", osName())
            // 本机的端到端加密身份：配对过的电脑靠它认出本机
            .put("identity", settings.identity())
        val h = try {
            Native.ctlStart(cfg.toString())
        } catch (e: IllegalArgumentException) {
            Log.w(TAG, "can't start the controller: ${e.message}")
            _server.value = ServerState.Disconnected(Problem("failed", e.message))
            return
        }
        handle = h
        subscribed = ""
        scheduleSubscription()
        _server.value = ServerState.Connecting
        thread(name = "airhand-ctl-events", isDaemon = true) { pump(h) }
    }

    private fun stopLocked() {
        val h = handle
        if (h == 0L) return
        handle = 0L
        Native.ctlStop(h)
        subscribed = ""
        main.removeCallbacks(subscribeLater)
        unknownDevices()
        _server.value = ServerState.Connecting
    }

    private fun pump(h: Long) {
        while (handle == h) {
            val text = Native.ctlPollEvent(h, 500) ?: continue
            val e = runCatching { JSONObject(text) }.getOrNull() ?: continue
            if (handle != h) continue
            when (e.optString("type")) {
                "server" -> synchronized(lock) {
                    if (handle != h) return@synchronized
                    _server.value = ServerState.parse(e.getJSONObject("state"))
                    if (_server.value !is ServerState.Connected) unknownDevices() else scheduleSubscription()
                }
                "deviceStatus" -> synchronized(lock) {
                    if (handle != h) return@synchronized
                    val status = e.optJSONObject("status") ?: return@synchronized
                    val code = status.optInt("code").toString()
                    if (devices.get(code) == null) return@synchronized
                    val value = DevicePresence.parse(status)
                    _deviceStatuses.value = _deviceStatuses.value + (code to value)
                    if (value.state != DeviceAvailability.Online || !value.preview) _devicePreviews.value = _devicePreviews.value - code
                }
                "devicePreview" -> synchronized(lock) {
                    if (handle != h) return@synchronized
                    val code = e.optInt("code").toString()
                    val status = _deviceStatuses.value[code]
                    if (status?.state != DeviceAvailability.Online || !status.preview) return@synchronized
                    val preview = e.optJSONObject("preview")
                    val array = preview?.optJSONArray("png")
                    val width = preview?.optInt("width") ?: 0
                    val height = preview?.optInt("height") ?: 0
                    if (array != null && array.length() in 24..262144 && width in 1..640 && height in 1..360) {
                        val png = ByteArray(array.length()) { array.optInt(it).toByte() }
                        _devicePreviews.value = _devicePreviews.value + (code to DevicePreview(png, preview!!.optLong("capturedMs")))
                    } else _devicePreviews.value = _devicePreviews.value - code
                }
                "hostOnline" -> _hostOnline.tryEmit(e.optInt("code").toString())
                // 第一次连上服务器：记下它的证书指纹（不重新连接）
                "serverTrust" -> settings.learnTrust(e.optString("server"), e.optString("fp"))
                "identity" -> settings.learnIdentity(e.optString("key"))
            }
        }
    }

    /** 当前的句柄，没有连接（例如设置不对）时为 0。会话的命令见 [Commands] */
    fun handle(): Long = handle

    companion object {
        private const val TAG = "airhand"
        private const val IDLE_STOP_MS = 60_000L

        fun osName(): String = "Android ${Build.VERSION.RELEASE}"
    }
}
