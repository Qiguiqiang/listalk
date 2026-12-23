import com.qi.phoneaudiobridge.ConnectionTrace
import com.qi.phoneaudiobridge.Protocol
import com.qi.phoneaudiobridge.RecoveryPolicy as RP
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketTimeoutException

/** Real loopback datagrams with a virtual retry clock. No LAN discovery or real
 * devices are touched. Exercise a stale 12s-old sighting and first-packet loss. */
fun main() {
    val addr = InetAddress.getLoopbackAddress()
    fun DatagramSocket.sendType(type: Int, port: Int) {
        val b = Protocol.pack(type, 0, 0, 0, byteArrayOf())
        send(DatagramPacket(b, b.size, addr, port))
    }
    fun DatagramSocket.receiveType(timeout: Int): Int? {
        soTimeout = timeout
        val b = ByteArray(100); val p = DatagramPacket(b, b.size)
        return try { receive(p); Protocol.unpack(b, p.length)?.type } catch (_: SocketTimeoutException) { null }
    }
    // Intentionally drop a HELLO before PC handles it, or an ACK before the
    // phone sees it. The second attempt must complete without a newer beacon.
    for (dropFirstAck in listOf(false, true)) {
        DatagramSocket(0, addr).use { phone -> DatagramSocket(0, addr).use { pc ->
            val start = 50_000L; val beacon = start - 12_000L
            var attempts = 0; var lastHello = 0L; var connected = false
            for (tick in 0..29) {
                val now = start + tick * 1_000L
                if (!RP.retryEligible(now, beacon, start + RP.MANUAL_WINDOW_MS) ||
                    now - lastHello < RP.helloBackoffMs(attempts)) continue
                attempts++; lastHello = now
                phone.sendType(Protocol.TYPE_HELLO, pc.localPort)
                check(pc.receiveType(500) == Protocol.TYPE_HELLO)
                if (attempts == 1 && !dropFirstAck) continue
                pc.sendType(Protocol.TYPE_HELLO_ACK, phone.localPort)
                val ack = phone.receiveType(500)
                if (attempts == 1) continue
                connected = ack == Protocol.TYPE_HELLO_ACK
                break
            }
            check(connected && attempts == 2)
        } }
    }
    check(!RP.retryEligible(60_000L, 48_000L, 60_000L))
    check(!RP.retryEligible(60_000L, 48_000L, 0L)) // background fuse remains intact
    val a = RP.LanRoute(42L, setOf("192.168.1.99"))
    check(!RP.needsRebind(a, a))
    check(RP.needsRebind(a, a.copy(handle = 43L))) // DHCP reuse, different socket route
    check(RP.needsRebind(a, a.copy(ipv4 = setOf("192.168.1.21"))))
    val none = RP.LanRoute(null, emptySet())
    check(RP.waitForLan(a, none) && !RP.needsRebind(a, none)) // no VPN/cellular fallback during loss
    check(RP.needsRebind(a, a, sawLoss = true)) // even if the vendor reuses a handle and IP
    val journal = ConnectionTrace(2)
    journal.record(0, "BIND"); journal.record(1, "HELLO"); journal.record(2, "ACK")
    val next = ConnectionTrace(2)
    next.restore(journal.snapshot()); next.restore("stale")
    check(next.snapshot() == journal.snapshot() && next.snapshot().lines().size == 2)
    check(!next.snapshot().contains("BIND"))
    println("LAN handshake: first HELLO/ACK loss recovered; old presence/expiry, network handle, bounded trace PASS")
}
