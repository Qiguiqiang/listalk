// The camera over weak networks: the shipped VideoPace, packet splitter and reassembler, joined by a
// simulated way with a speed, a queue, a distance and losses. The sound shares that queue.
import com.qi.phoneaudiobridge.VideoPace
import com.qi.phoneaudiobridge.VideoPackets
import com.qi.phoneaudiobridge.VideoReassembler
import java.util.PriorityQueue
import java.util.Random

/** [mbit]: the speed at a given ms. */
private class Way(val mbit: (Long) -> Double, val queueBytes: Int, val delayMs: Double, val loss: Double) {
    constructor(mbit: Double, queueBytes: Int, delayMs: Double, loss: Double) : this({ mbit }, queueBytes, delayMs, loss)
}
private class Result(val fps: Double, val bytes: Int, val soundLateMs: Double, val soundLostPct: Double, val longestGapMs: Long) {
    override fun toString() = "%.1f pictures/s of %d KB, sound waits %.0f ms, %.1f %% of it lost, longest standstill %d ms"
        .format(fps, bytes / 1000, soundLateMs, soundLostPct, longestGapMs)
}

/** How a phone hands a picture over, after the loop in AudioEngine: [sleepMs] is how long its sleep(1)
 * really takes, [packetMs] what one packet costs. */
private class Phone(val sleepMs: Double = 1.1, val packetMs: Double = 0.06)

/** 40 s of camera at 30 pictures/s; the first 10 s are left to find the right size. */
private fun run(way: Way, paced: Boolean, phone: Phone = Phone()): Result {
    val random = Random(7)
    val pace = VideoPace().apply { reset(paced) }
    val pc = VideoReassembler(maxBytes = 250_000)
    class Packet(val at: Double, val size: Int, val frag: VideoPackets.Frag?)
    class Answer(val at: Double, val picture: Int, val lost: Int, val tookMs: Long)
    val queue = ArrayDeque<Packet>() // at the slowest point of the way; at = when it got there
    var queued = 0; var credit = 0.0
    val under = PriorityQueue<Packet>(compareBy { it.at })
    val back = PriorityQueue<Answer>(compareBy { it.at })
    class Leaving(val at: Double, val size: Int, val frag: VideoPackets.Frag, val last: (() -> Unit)?)
    val leaving = ArrayDeque<Leaving>(); var busyUntil = 0.0
    var picture = 0; var told = -1; var shown = 0; var bytes = 0L; var sizes = 0
    var soundSent = 0; var soundGot = 0; val soundWaits = ArrayList<Double>(); var lastShown = 10_000L; var gap = 0L
    fun transmit(now: Long, size: Int, frag: VideoPackets.Frag?) {
        if (queued + size > way.queueBytes) return
        queue.addLast(Packet(now.toDouble(), size, frag)); queued += size
    }
    for (now in 0L until 40_000L) {
        while (back.isNotEmpty() && back.peek().at <= now) back.poll().let { pace.got(it.picture, it.lost, it.tookMs, now) }
        if (now % 10 == 0L) { if (now >= 10_000) soundSent++; transmit(now, 1000, null) }
        // One picture may wait while the one before is still leaving.
        if (now % 33 == 0L && busyUntil < now + 33 && pace.ready(now)) {
            val jpeg = ByteArray((pace.budget * (0.9 + random.nextDouble() * 0.2)).toInt())
            val id = picture++; val start = maxOf(busyUntil, now.toDouble()); var at = start; var slept = 0.0
            val parts = VideoPackets.splitPayloads(id, jpeg, true, VideoPackets.CODEC_JPEG, 32)
            for ((i, p) in parts.withIndex()) {
                if (i % 12 == 0 && at - start < i / 12) { at += phone.sleepMs; slept += phone.sleepMs }
                val left = at
                leaving.addLast(Leaving(at, p.size + 80, VideoPackets.parseFrag(p)!!,
                    if (i < parts.lastIndex) null else ({ pace.sent(id, jpeg.size, start.toLong(), slept.toLong(), left.toLong()) })))
                at += phone.packetMs
            }
            busyUntil = at
            if (now >= 10_000) { bytes += jpeg.size; sizes++ }
        }
        while (leaving.isNotEmpty() && leaving.first().at <= now) leaving.removeFirst().let { it.last?.invoke(); transmit(now, it.size, it.frag) }
        credit = if (queue.isEmpty()) 0.0 else credit + way.mbit(now) * 1000 / 8
        while (queue.isNotEmpty() && credit >= queue.first().size) {
            val p = queue.removeFirst(); credit -= p.size; queued -= p.size
            if (p.frag == null && now >= 10_000) soundWaits.add(now - p.at)
            if (random.nextDouble() >= way.loss) under.add(Packet(now + way.delayMs, p.size, p.frag))
        }
        while (under.isNotEmpty() && under.peek().at <= now) {
            val f = under.poll().frag
            if (f == null) { if (now >= 10_000) soundGot++ }
            else if (pc.offer(f.header.frameId, f.header.fragIndex, f.header.fragCount, f.data, now) != null && now >= 10_000) {
                shown++; gap = maxOf(gap, now - lastShown); lastShown = now
            }
        }
        pc.expire(now)
        if (pc.done != told) { told = pc.done; if (random.nextDouble() >= way.loss) back.add(Answer(now + way.delayMs, told, pc.droppedFrames, pc.tookMs)) }
    }
    gap = maxOf(gap, 40_000 - lastShown)
    return Result(shown / 30.0, if (sizes == 0) 0 else (bytes / sizes).toInt(), soundWaits.average(), (soundSent - soundGot) * 100.0 / soundSent, gap)
}

fun main() {
    fun check(name: String, way: Way, fps: Double, soundLate: Double, gapMs: Long = 1500, least: Int = 0, phone: Phone = Phone()) {
        val before = run(way, false, phone); val now = run(way, true, phone)
        println("$name\n  up to 3.2.0: $before\n  paced:       $now")
        check(now.fps >= fps) { "$name: ${now.fps} pictures/s, wanted $fps" }
        check(now.soundLateMs <= soundLate) { "$name: the sound waits ${now.soundLateMs} ms" }
        check(now.longestGapMs <= gapMs) { "$name: the picture stood still for ${now.longestGapMs} ms" }
        check(now.bytes >= least) { "$name: pictures of only ${now.bytes} bytes" }
    }
    check("good Wi-Fi, 150 Mbit/s", Way(150.0, 1_000_000, 3.0, 0.0), 29.0, 5.0, least = 80_000)
    check("good Wi-Fi, a phone that cannot sleep for less than 10 ms", Way(150.0, 1_000_000, 3.0, 0.0), 29.0, 5.0, least = 80_000, phone = Phone(sleepMs = 10.0))
    check("good Wi-Fi, an old phone that needs 0.2 ms a packet", Way(150.0, 1_000_000, 3.0, 0.0), 28.0, 5.0, least = 60_000, phone = Phone(packetMs = 0.2))
    check("good Wi-Fi, a very slow phone that needs 1.2 ms a packet", Way(150.0, 1_000_000, 3.0, 0.0), 28.0, 5.0, least = 22_000, phone = Phone(packetMs = 1.2))
    check("one mesh hop, 20 Mbit/s", Way(20.0, 1_000_000, 8.0, 0.0), 24.0, 40.0, least = 30_000)
    check("one mesh hop, a phone that cannot sleep for less than 10 ms", Way(20.0, 1_000_000, 8.0, 0.0), 24.0, 40.0, least = 30_000, phone = Phone(sleepMs = 10.0))
    check("weak 2.4 GHz, 8 Mbit/s", Way(8.0, 500_000, 10.0, 0.002), 14.0, 60.0, least = 12_000)
    check("two mesh hops, 3 Mbit/s", Way(3.0, 500_000, 20.0, 0.005), 7.0, 80.0)
    check("a VPN, 10 Mbit/s and 60 ms away", Way(10.0, 250_000, 60.0, 0.002), 12.0, 60.0)
    check("lossy air, 2 % gone", Way(50.0, 1_000_000, 5.0, 0.02), 18.0, 10.0)
    check("a small queue, 15 Mbit/s", Way(15.0, 60_000, 5.0, 0.0), 18.0, 40.0)
    check("walking away and back, 100 to 4 Mbit/s", Way({ t -> if (t % 10_000 < 5000) 100.0 else 4.0 }, 1_000_000, 5.0, 0.001), 18.0, 60.0)
    check("a hole of half a second every 5 s", Way({ t -> if (t % 5000 < 4500) 40.0 else 0.05 }, 1_000_000, 5.0, 0.0), 18.0, 200.0, gapMs = 2500)

    // A PC up to 3.2.0 never answers: nothing is held back for it.
    val old = VideoPace().apply { reset(false) }
    repeat(100) { check(old.ready(it * 33L)); old.sent(it, 90_000, it * 33L, 0, it * 33L) }
    check(old.budget == 90_000)
    // Nobody answers although the PC can: go on, slowly and small, instead of filling the air.
    val mute = VideoPace().apply { reset(true) }
    var left = 0
    for (now in 0L until 10_000L step 33) if (mute.ready(now)) mute.sent(left++, mute.budget, now, 0, now)
    check(left in 10..40 && mute.budget == VideoPace.LEAST && !mute.arrived) { "$left pictures, ${mute.budget} bytes" }
    println("PASS camera pace")
}
