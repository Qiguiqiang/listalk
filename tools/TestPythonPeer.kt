// Functional interoperability probe only; the Python test binds its receiver
// to a random loopback port. Never sends to a broadcast or live device.
import com.qi.phoneaudiobridge.Protocol as P
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import org.json.JSONObject

fun main(args: Array<String>) {
    val host = InetAddress.getByName("127.0.0.1")
    val pc = InetSocketAddress(host, args.single().toInt())
    val hello = JSONObject().put("deviceId", "qa-phone").put("name", "Local QA")
        .put("rate", 48000).put("pairCode", "123456").toString().toByteArray()
    fun packet(t: Int, body: ByteArray = byteArrayOf(), seq: Int = 0, rate: Int = 0) =
        P.pack(t, P.flags(P.CODEC_PCM16, rate), seq, 56789, body)
    fun DatagramSocket.sendPacket(b: ByteArray) = send(DatagramPacket(b, b.size, pc))
    fun DatagramSocket.expect(t: Int): Pair<P.Header, ByteArray> {
        val d = DatagramPacket(ByteArray(4096), 4096)
        receive(d)
        check(d.socketAddress == pc)
        val h = checkNotNull(P.unpack(d.data, d.length))
        check(h.type == t)
        return h to d.data.copyOfRange(P.HEADER_SIZE, d.length)
    }
    DatagramSocket(InetSocketAddress(host, 0)).use { phone ->
        phone.soTimeout = 2000
        phone.sendPacket(packet(P.TYPE_DISCOVER))
        check(JSONObject(String(phone.expect(P.TYPE_DISCOVER_RESP).second)).getString("deviceId") == "qa-pc")
        phone.sendPacket(packet(P.TYPE_HELLO, hello))
        phone.expect(P.TYPE_HELLO_ACK) // deliberately discarded by test application
        phone.sendPacket(packet(P.TYPE_HELLO, hello))
        check(JSONObject(String(phone.expect(P.TYPE_HELLO_ACK).second)).getInt("rate") == 48000)
        phone.sendPacket(packet(P.TYPE_RATE_REQ, rate=P.RATE_16K))
        check(phone.expect(P.TYPE_RATE_ACK).first.rateCode == P.RATE_16K)
        for (s in listOf(10, 12, 11))
            phone.sendPacket(packet(P.TYPE_AUDIO, ByteArray(P.frameSamples(P.RATE_16K)*2) { s.toByte() }, s, P.RATE_16K))
        phone.sendPacket(packet(P.TYPE_PING, seq=8))
        val pong = phone.expect(P.TYPE_PONG).first
        check(pong.seq == 8 && pong.timestampUs == 56789L)
        phone.sendPacket(packet(P.TYPE_BYE))
        phone.sendPacket(packet(P.TYPE_DISCOVER))
        phone.expect(P.TYPE_DISCOVER_RESP) // application barrier
    }
    println("Kotlin Protocol ↔ Python Bridge: DISCOVER, repeated HELLO, RATE 16k, three reordered PCM frames, PING/PONG, BYE")
}
