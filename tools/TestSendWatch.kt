import com.qi.phoneaudiobridge.SendWatch
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketAddress
import java.net.SocketException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/** A network that has stopped taking anything: send() comes back when somebody closes the socket. */
private class Clogged : DatagramSocket(null as SocketAddress?) {
    val waiting = CountDownLatch(2)
    private val closing = CountDownLatch(1)
    override fun send(p: DatagramPacket) { waiting.countDown(); closing.await(); throw SocketException("closed") }
    override fun close() { closing.countDown(); super.close() }
}

private fun want(ok: Boolean, what: String) { if (!ok) throw AssertionError(what) }

fun main() {
    var now = 1000L
    val watch = SendWatch { now }
    val packet = { DatagramPacket(ByteArray(10), 10, InetAddress.getLoopbackAddress(), 9) }
    fun refused(s: DatagramSocket) = try { watch.send(s, packet()); false } catch (_: SocketException) { true }

    val good = DatagramSocket(0, InetAddress.getLoopbackAddress())
    want(!refused(good), "sending works")
    now += 60_000
    want(watch.closeStuck().isEmpty() && !good.isClosed, "a send that has come back is not watched any more")

    val bad = Clogged()
    val back = CountDownLatch(2)
    repeat(2) { thread { if (refused(bad)) back.countDown() } }
    want(bad.waiting.await(5, TimeUnit.SECONDS), "both are waiting")
    now += SendWatch.BUSY_MS
    want(refused(bad), "a third one does not queue up behind them")
    want(!refused(good), "the other way is free")
    now += SendWatch.STUCK_MS - SendWatch.BUSY_MS - 1
    want(watch.closeStuck().isEmpty() && !bad.isClosed, "a slow network is given time")
    now += 1
    want(watch.closeStuck() == setOf<DatagramSocket>(bad) && bad.isClosed, "then the socket is closed")
    want(back.await(5, TimeUnit.SECONDS), "which lets every thread go")
    want(!refused(good), "and the other socket goes on")
    good.close()
    println("PASS: a network that takes nothing holds no thread for longer than ${SendWatch.STUCK_MS / 1000} s")
}
