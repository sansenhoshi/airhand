package app.airhand.android.core

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.net.InetAddress
import java.net.NetworkInterface
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread

internal data class NetInterfaceEntry(
    val name: String,
    val ip: String,
    val pointToPoint: Boolean,
)

/**
 * 监听本机活动网络接口并同步给 Rust 直连模块（[Native.setNetworkInterfaces]）。
 *
 * Android 11+（targetSdk ≥ 30）限制普通应用通过 Netlink `RTM_GETLINK` 枚举网卡（Rust 侧 `get_if_addrs` 会失败），
 * 若手机同时开着 VPN（默认路由落在 `tun0`），仅靠默认路由探测会漏掉局域网 `wlan0` / 有线网口 / 手机热点地址。
 * 这里结合 `ConnectivityManager`（含 VPN 与底层物理网络）和尽力而为的 [NetworkInterface] 枚举补齐候选地址。
 */
object NetworkInterfaces {
    private const val TAG = "airhand"

    private data class NetSnapshot(
        val iface: String = "",
        val ips: Set<String> = emptySet(),
        val isVpn: Boolean = false,
    )

    private val lock = Any()
    private val refreshing = AtomicBoolean(false)

    @Volatile
    private var installed = false

    @Volatile
    private var connectivity: ConnectivityManager? = null

    private val networks = HashMap<Network, NetSnapshot>()
    private var lastJson: String? = null

    fun install(context: Context) {
        val cm = context.applicationContext.getSystemService(ConnectivityManager::class.java) ?: return
        synchronized(lock) {
            if (installed) return
            installed = true
            connectivity = cm
        }
        val request = NetworkRequest.Builder()
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        runCatching {
            cm.registerNetworkCallback(request, object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    val caps = runCatching { cm.getNetworkCapabilities(network) }.getOrNull()
                    val lp = runCatching { cm.getLinkProperties(network) }.getOrNull()
                    synchronized(lock) {
                        val prev = networks[network]
                        val next = snapshotOf(network, prev, caps, lp)
                        if (prev != next) {
                            networks[network] = next
                            publishLocked()
                        }
                    }
                }

                override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                    val vpn = caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                    synchronized(lock) {
                        val cur = networks[network]
                        if (cur != null && cur.isVpn == vpn) return
                        networks[network] = (cur ?: NetSnapshot()).copy(isVpn = vpn)
                        publishLocked()
                    }
                }

                override fun onLinkPropertiesChanged(network: Network, lp: LinkProperties) {
                    val iface = interfaceNameOf(network, lp)
                    val ips = extractAddresses(lp)
                    synchronized(lock) {
                        val cur = networks[network]
                        val next = (cur ?: NetSnapshot()).copy(iface = iface, ips = ips)
                        if (cur == next) return
                        networks[network] = next
                        publishLocked()
                    }
                }

                override fun onLost(network: Network) {
                    synchronized(lock) {
                        if (networks.remove(network) != null) {
                            publishLocked()
                        }
                    }
                }
            })
        }.onFailure { e ->
            Log.w(TAG, "couldn't register network callback: $e")
        }
        refreshAsync()
    }

    /** 发起会话或开启共享前异步刷新一次，捕获未走上游网络的本地热点 / USB 共享网卡（如 `ap0`、`rndis0`） */
    fun refreshAsync() {
        if (!installed || !refreshing.compareAndSet(false, true)) return
        thread(name = "airhand-netif", isDaemon = true) {
            try {
                val cm = connectivity
                val active = runCatching { cm?.activeNetwork }.getOrNull()
                val caps = active?.let { runCatching { cm?.getNetworkCapabilities(it) }.getOrNull() }
                val lp = active?.let { runCatching { cm?.getLinkProperties(it) }.getOrNull() }
                synchronized(lock) {
                    if (active != null && (caps != null || lp != null)) {
                        networks[active] = snapshotOf(active, networks[active], caps, lp)
                    }
                    publishLocked()
                }
            } finally {
                refreshing.set(false)
            }
        }
    }

    private fun snapshotOf(
        network: Network,
        prev: NetSnapshot?,
        caps: NetworkCapabilities?,
        lp: LinkProperties?,
    ): NetSnapshot {
        val base = prev ?: NetSnapshot()
        val isVpn = caps?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) ?: base.isVpn
        val iface = if (lp != null) interfaceNameOf(network, lp) else base.iface
        val ips = if (lp != null) extractAddresses(lp) else base.ips
        return NetSnapshot(iface = iface, ips = ips, isVpn = isVpn)
    }

    private fun interfaceNameOf(network: Network, lp: LinkProperties): String =
        lp.interfaceName?.trim()?.takeIf { it.isNotEmpty() } ?: "net-${network.hashCode()}"

    private fun extractAddresses(lp: LinkProperties): Set<String> =
        lp.linkAddresses.mapNotNullTo(linkedSetOf()) { cleanHostAddress(it.address) }

    private fun publishLocked() {
        val entries = ArrayList<NetInterfaceEntry>()
        for (snap in networks.values) {
            if (snap.iface.isEmpty()) continue
            for (ip in snap.ips) {
                entries.add(NetInterfaceEntry(snap.iface, ip, snap.isVpn))
            }
        }
        entries.addAll(scanJavaInterfaces())
        val json = mergeAndEncodeInterfaces(entries)
        if (json == lastJson) return
        lastJson = json
        runCatching { Native.setNetworkInterfaces(json) }
            .onFailure { e -> Log.w(TAG, "couldn't sync network interfaces: $e") }
    }

    private fun scanJavaInterfaces(): List<NetInterfaceEntry> {
        val out = ArrayList<NetInterfaceEntry>()
        val all = runCatching { NetworkInterface.getNetworkInterfaces() }.getOrNull() ?: return out
        while (all.hasMoreElements()) {
            val ni = runCatching { all.nextElement() }.getOrNull() ?: continue
            runCatching {
                if (!ni.isUp || ni.isLoopback) return@runCatching
                val name = ni.name?.trim().orEmpty()
                if (name.isEmpty()) return@runCatching
                val p2p = ni.isPointToPoint
                val addrs = ni.inetAddresses ?: return@runCatching
                while (addrs.hasMoreElements()) {
                    val ip = cleanHostAddress(addrs.nextElement()) ?: continue
                    out.add(NetInterfaceEntry(name, ip, p2p))
                }
            }
        }
        return out
    }

    internal fun cleanHostAddress(addr: InetAddress?): String? {
        if (addr == null ||
            addr.isLoopbackAddress ||
            addr.isAnyLocalAddress ||
            addr.isLinkLocalAddress ||
            addr.isMulticastAddress
        ) {
            return null
        }
        val raw = addr.hostAddress ?: return null
        return raw.substringBefore('%').trim().takeIf { it.isNotEmpty() }
    }

    internal fun mergeAndEncodeInterfaces(entries: Iterable<NetInterfaceEntry>): String {
        val merged = LinkedHashMap<Pair<String, String>, Boolean>()
        for (e in entries) {
            val name = e.name.trim()
            val ip = e.ip.substringBefore('%').trim()
            if (name.isEmpty() || ip.isEmpty()) continue
            val key = name to ip
            merged[key] = (merged[key] ?: false) || e.pointToPoint
        }
        val sorted = merged.entries
            .map { (k, p2p) -> NetInterfaceEntry(k.first, k.second, p2p) }
            .sortedWith(compareBy<NetInterfaceEntry> { it.pointToPoint }.thenBy { it.name }.thenBy { it.ip })
        val arr = JSONArray()
        for (e in sorted) {
            arr.put(
                JSONObject()
                    .put("name", e.name)
                    .put("ip", e.ip)
                    .put("pointToPoint", e.pointToPoint),
            )
        }
        return arr.toString()
    }
}
