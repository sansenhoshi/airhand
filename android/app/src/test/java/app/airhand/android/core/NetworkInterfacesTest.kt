package app.airhand.android.core

import org.json.JSONArray
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class NetworkInterfacesTest {
    @Test
    fun cleanHostAddressFiltersUnusableAndStripsZone() {
        assertNull(NetworkInterfaces.cleanHostAddress(null))
        assertNull(NetworkInterfaces.cleanHostAddress(InetAddress.getByName("127.0.0.1")))
        assertNull(NetworkInterfaces.cleanHostAddress(InetAddress.getByName("0.0.0.0")))
        assertNull(NetworkInterfaces.cleanHostAddress(InetAddress.getByName("224.0.0.1")))
        assertNull(NetworkInterfaces.cleanHostAddress(InetAddress.getByName("::1")))
        assertNull(NetworkInterfaces.cleanHostAddress(InetAddress.getByName("fe80::1")))
        assertEquals(
            "192.168.1.25",
            NetworkInterfaces.cleanHostAddress(InetAddress.getByName("192.168.1.25")),
        )
        assertEquals(
            "2408:8207:0:0:0:0:0:1",
            NetworkInterfaces.cleanHostAddress(InetAddress.getByName("2408:8207::1")),
        )
    }

    @Test
    fun mergeAndEncodeDeduplicatesPreservesVpnFlagAndSortsLanFirst() {
        val json = NetworkInterfaces.mergeAndEncodeInterfaces(
            listOf(
                // NetworkInterface 可能没标出虚拟网卡是点对点，但 ConnectivityManager 标了 VPN
                NetInterfaceEntry("tun0", "10.8.0.2", pointToPoint = false),
                NetInterfaceEntry("tun0", "10.8.0.2", pointToPoint = true),
                NetInterfaceEntry("wlan0", "2408:8207::1%wlan0", pointToPoint = false),
                NetInterfaceEntry("wlan0", "192.168.1.25", pointToPoint = false),
                NetInterfaceEntry("ap0", "192.168.43.1", pointToPoint = false),
            ),
        )
        val arr = JSONArray(json)
        assertEquals(4, arr.length())

        assertEquals("ap0", arr.getJSONObject(0).getString("name"))
        assertEquals("192.168.43.1", arr.getJSONObject(0).getString("ip"))
        assertFalse(arr.getJSONObject(0).getBoolean("pointToPoint"))

        assertEquals("wlan0", arr.getJSONObject(1).getString("name"))
        assertEquals("192.168.1.25", arr.getJSONObject(1).getString("ip"))
        assertFalse(arr.getJSONObject(1).getBoolean("pointToPoint"))

        assertEquals("wlan0", arr.getJSONObject(2).getString("name"))
        assertEquals("2408:8207::1", arr.getJSONObject(2).getString("ip"))
        assertFalse(arr.getJSONObject(2).getBoolean("pointToPoint"))

        assertEquals("tun0", arr.getJSONObject(3).getString("name"))
        assertEquals("10.8.0.2", arr.getJSONObject(3).getString("ip"))
        assertTrue(arr.getJSONObject(3).getBoolean("pointToPoint"))
    }
}
