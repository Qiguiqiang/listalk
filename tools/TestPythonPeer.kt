// The phone's end of the encrypted channel against a live PC: the Python peer in its product test,
// the Windows engine in tools/camera-check. Functional probe only; the test binds its receiver
// to a random loopback port. Never sends to a broadcast or live device.
import com.qi.phoneaudiobridge.Protocol as P
import com.qi.phoneaudiobridge.SecureChannel
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import org.json.JSONObject

fun main(args: Array<String>) {
    val host = InetAddress.getByName("127.0.0.1")
    val pc = InetSocketAddress(host, args.single().toInt())
    fun packet(t: Int, body: ByteArray = byteArrayOf(), seq: Int = 0, rate: Int = 0) =
        P.pack(t, P.flags(P.CODEC_PCM16, rate), seq, 56789, body)
    fun DatagramSocket.raw(b: ByteArray) = send(DatagramPacket(b, b.size, pc))
    fun DatagramSocket.next(): ByteArray {
        val d = DatagramPacket(ByteArray(4096), 4096)
        receive(d)
        check(d.socketAddress == pc)
        return d.data.copyOf(d.length)
    }
    DatagramSocket(InetSocketAddress(host, 0)).use { phone ->
        phone.soTimeout = 2000
        fun discover() {
            phone.raw(packet(P.TYPE_DISCOVER))
            while (true) {
                val b = phone.next()
                if (P.unpack(b, b.size)!!.type != P.TYPE_DISCOVER_RESP) continue
                val o = JSONObject(String(b, P.HEADER_SIZE, b.size - P.HEADER_SIZE))
                check(o.getString("deviceId") == "qa-pc" && !o.has("tokenHash")) { "a beacon must not carry anything secret" }
                return
            }
        }
        fun open(): SecureChannel {
            val c = SecureChannel()
            phone.raw(c.first())
            val b = phone.next(); val h = P.unpack(b, b.size)!!
            check(h.type == P.TYPE_KX2 && h.seq == c.sid && b.size == c.first().size)
            check(!c.onSecond(ByteArray(SecureChannel.KX2_SIZE) { 4 }) && !c.ready) { "a point off the curve is refused" }
            check(c.onSecond(b.copyOfRange(P.HEADER_SIZE, b.size)))
            return c
        }
        fun expect(c: SecureChannel, t: Int): Pair<P.Header, ByteArray> {
            while (true) {
                val b = phone.next()
                check(P.unpack(b, b.size)!!.type == P.TYPE_SEALED) { "readable packet inside a session" }
                val torn = b.copyOf().also { it[it.size - 1] = (it[it.size - 1] + 1).toByte() }
                check(c.open(torn, torn.size) == null) { "a changed packet is refused" }
                val inside = checkNotNull(c.open(b, b.size))
                check(c.open(b, b.size) == null) { "a repeated packet is refused" }
                val h = P.unpack(inside, inside.size)!!
                if (h.type == P.TYPE_PING || h.type == P.TYPE_VIDEO_CTRL) continue
                check(h.type == t) { "got ${h.type}, not $t" }
                return h to inside.copyOfRange(P.HEADER_SIZE, inside.size)
            }
        }
        val base = JSONObject().put("deviceId", "qa-phone").put("name", "Local QA").put("rate", 48000)
        fun hello(o: JSONObject) = packet(P.TYPE_HELLO, o.toString().toByteArray())
        discover()
        // Up to 3.1 this was enough to get in.
        phone.raw(hello(JSONObject(base.toString()).put("pairCode", "123456")))
        phone.raw(packet(P.TYPE_AUDIO, ByteArray(960)))
        discover()

        val c = open()
        val greeting = hello(JSONObject(base.toString()).put("pairCode", "123456"))
        phone.raw(c.third(greeting))
        val first = expect(c, P.TYPE_HELLO_ACK).second // deliberately discarded by test application
        phone.raw(c.third(greeting))
        val ack = JSONObject(String(expect(c, P.TYPE_HELLO_ACK).second))
        check(ack.getInt("rate") == 48000 && ack.getBoolean("pair") && !ack.has("token") && !ack.has("verifyCode"))
        check(!String(first).contains(c.verifyCode) && !String(first).contains(c.pairKey)) { "secrets stay home" }
        println("CODE ${c.verifyCode}"); System.out.flush()
        // Nobody there has compared the codes yet: this sound goes nowhere.
        phone.raw(c.seal(packet(P.TYPE_AUDIO, ByteArray(960), 1)))
        Thread.sleep(700)
        phone.raw(c.seal(packet(P.TYPE_RATE_REQ, rate = P.RATE_16K)))
        check(expect(c, P.TYPE_RATE_ACK).first.rateCode == P.RATE_16K)
        for (s in listOf(10, 12, 11)) {
            val sound = c.seal(packet(P.TYPE_AUDIO, ByteArray(P.frameSamples(P.RATE_16K) * 2) { s.toByte() }, s, P.RATE_16K))
            phone.raw(sound); phone.raw(sound) // the copy must not count
        }
        phone.raw(c.seal(packet(P.TYPE_PING, seq = 8)))
        val pong = expect(c, P.TYPE_PONG).first
        check(pong.seq == 8 && pong.timestampUs == 56789L)
        phone.raw(packet(P.TYPE_BYE)) // forged: in the clear
        phone.raw(c.seal(packet(P.TYPE_PING, seq = 9)))
        check(expect(c, P.TYPE_PONG).first.seq == 9) { "a forged goodbye ends nothing" }
        phone.raw(c.seal(packet(P.TYPE_BYE)))

        // Reconnect with the key both ends worked out, each proving it to the other.
        val again = open()
        phone.raw(again.third(hello(JSONObject(base.toString()).put("proof", again.prove(c.pairKey, "phone")))))
        val back = JSONObject(String(expect(again, P.TYPE_HELLO_ACK).second))
        check(!back.optBoolean("pair") && again.proven(c.pairKey, "pc", back.getString("proof")))
        phone.raw(again.seal(packet(P.TYPE_BYE)))
        discover() // application barrier
    }
    println("Kotlin SecureChannel <-> PC: pairing, codes, sealed sound, replay, forgery, reconnect")
}
