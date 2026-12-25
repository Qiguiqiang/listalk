import com.qi.phoneaudiobridge.LoopGuard
import com.qi.phoneaudiobridge.PlayoutWatchdog
import com.qi.phoneaudiobridge.Protocol
import java.security.MessageDigest

/** JVM harness: (1) Protocol header pack/unpack round-trip mirroring the PC
 *  Python struct "!HBBIQ"; (2) verify-code derivation mirroring
 *  pc verify_code_for(); (3) the loop guard and the playout watchdog. Prints
 *  machine-readable lines that tools/check_protocol_consistency.py compares
 *  against the PC side. The echo removal has its own test, TestEcho.kt. */

fun verifyCodeKotlin(token: String, phoneId: String): String = Protocol.verifyCodeFor(token, phoneId)

fun tokenHashKotlin(token: String): String =
    MessageDigest.getInstance("SHA-256").digest(token.toByteArray(Charsets.UTF_8))
        .joinToString("") { "%02x".format(it) }

class Lcg(seed: Long) {
    private var s = seed
    fun next(): Double {
        s = s * 6364136223846793005L + 1442695040888963407L
        return ((s ushr 33) % 20000 - 10000) / 10000.0 // -1..1
    }
}

fun main() {
    // ---- header round-trip ----
    val payload = ByteArray(960) { (it % 251).toByte() }
    val packed = Protocol.pack(Protocol.TYPE_AUDIO, Protocol.flags(Protocol.CODEC_PCM16, Protocol.RATE_24K), 123456, 9876543210L, payload)
    check(packed.size == 976) { "packed size ${packed.size}" }
    check(packed[0] == 0x50.toByte() && packed[1] == 0x41.toByte()) { "magic bytes" }
    val h = Protocol.unpack(packed, packed.size)!!
    check(h.type == 0 && h.seq == 123456 && h.timestampUs == 9876543210L && h.codec == 0 && h.rateCode == 1) { "header fields" }
    check(Protocol.unpack(byteArrayOf(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), 16) == null) { "bad magic rejected" }
    println("JVM header: OK size=976 magic=5041 rateCode(24k)=1")

    // ---- pairing derivations (vectors compared with PC by the checker) ----
    val token = "0123456789abcdeffedcba9876543210"
    println("JVM tokenHash: ${tokenHashKotlin(token)}")
    println("JVM verifyCode(phoneXYZ): ${verifyCodeKotlin(token, "phoneXYZ")}")
    println("JVM verifyCode(phone123): ${verifyCodeKotlin(token, "phone123")}")

    // Something like speech for the loop guard: noise, smoothed.
    val rate = 48000
    val frame = rate / 100 // 480 samples = 10 ms
    val frames = 400 // 4 s
    val spGen = Lcg(0x11223344L)
    val total = frame * frames
    val speechRaw = DoubleArray(total) { spGen.next() * 9000.0 }
    val speech = DoubleArray(total) { i ->
        val a = speechRaw[maxOf(0, i - 1)]; val b = speechRaw[i]; val c = speechRaw[minOf(total - 1, i + 1)]
        (a + 2 * b + c) / 4.0
    }

    // ---- LOOP GUARD test (defect 5c): own mic voice returned at +350 ms
    // must be detected and blocked; unrelated audio must pass. ----
    val guard = LoopGuard()
    var lgBlocked = 0
    var lgTotal = 0
    for (f in 0 until 300) {
        val sent = ShortArray(frame) { speech[f * frame + it].toInt().toShort() }
        guard.pushSentMic(sent)
        // incoming = the same voice 35 frames (350 ms) later, attenuated
        val incoming = if (f >= 35) ShortArray(frame) { (speech[(f - 35) * frame + it] * 0.8).toInt().toShort() }
            else ShortArray(frame)
        val dropped = guard.checkIncoming(incoming)
        if (f >= 80) { lgTotal++; if (dropped) lgBlocked++ }
    }
    println("JVM loopguard: returned-voice blocked $lgBlocked/$lgTotal frames (detections=${guard.detectionCount}, lastCorr=${"%.2f".format(guard.lastCorrelation)})")
    check(lgBlocked > lgTotal * 0.8) { "loop guard failed to block returned own-voice: $lgBlocked/$lgTotal" }
    val guard2 = LoopGuard()
    var lgFalse = 0
    var lgFalseN = 0
    var seed2 = 987654321L
    fun nextRand2(): Double { seed2 = (seed2 * 1103515245L + 12345L) and 0x7fffffffL; return seed2 / 1073741824.0 - 1.0 }
    var sm2 = 0.0
    for (f in 0 until 300) {
        val sent = ShortArray(frame) { speech[f * frame + it].toInt().toShort() }
        guard2.pushSentMic(sent)
        val incoming = ShortArray(frame) { sm2 = sm2 * 0.82 + nextRand2() * 0.18 * 0.9; (sm2 * 32767.0 * 0.5).toInt().toShort() }
        val dropped = guard2.checkIncoming(incoming)
        if (f >= 80) { lgFalseN++; if (dropped) lgFalse++ }
    }
    println("JVM loopguard: unrelated audio falsely blocked $lgFalse/$lgFalseN frames")
    check(lgFalse == 0) { "loop guard blocked unrelated audio: $lgFalse frames" }

    // ---- LOOP GUARD FUSE test (v2.2): a true loop running for 12 s must
    // NOT mute playback the whole time — the hard cap force-releases and
    // cools down, so even a permanently-looping PC leaves audible gaps.
    // (The guard is a safety net, never a permanent mute.) ----
    val guard3 = LoopGuard()
    var lgLateBlocked = 0
    for (f in 0 until 1200) {
        val sent = ShortArray(frame) { speech[(f % frames) * frame + it].toInt().toShort() }
        guard3.pushSentMic(sent)
        val incoming = if (f >= 35) ShortArray(frame) { (speech[((f - 35) % frames) * frame + it] * 0.8).toInt().toShort() }
            else ShortArray(frame)
        val dropped = guard3.checkIncoming(incoming)
        if (f >= 900 && dropped) lgLateBlocked++
    }
    println("JVM loopguard-fuse: blocked in final 300 frames=$lgLateBlocked/300 cappedReleases=${guard3.cappedReleaseCount} detections=${guard3.detectionCount}")
    check(guard3.detectionCount >= 1) { "fuse test never detected the loop" }
    check(guard3.cappedReleaseCount >= 1) { "loop guard fuse never fired over 12 s of loop" }
    check(lgLateBlocked < 300) { "loop guard muted playback permanently: $lgLateBlocked/300 late frames blocked" }

    // ---- LOOP GUARD ACOUSTIC test (v2.2): the PC plays strongly periodic
    // programme material; the phone mic hears it only ACOUSTICALLY, and
    // what reaches pushSentMic is the post-echo-chain residual (echo
    // ~26 dB down) plus independent room noise. There is NO electric
    // loop, so nothing may be blocked. ----
    val guard4 = LoopGuard()
    val acGen = Lcg(0x5EED1234L)
    var acSm = 0.0
    fun progAt(p: Int): Double {
        val t = p / rate.toDouble()
        return (kotlin.math.sin(2.0 * Math.PI * 196.0 * t) +
            0.7 * kotlin.math.sin(2.0 * Math.PI * 262.0 * t) +
            0.5 * kotlin.math.sin(2.0 * Math.PI * 392.0 * t)) / 2.2 * 16000.0
    }
    var lgAcBlocked = 0
    for (f in 0 until 600) {
        val micFrame = ShortArray(frame) { i ->
            val p = f * frame + i
            acSm = acSm * 0.8 + acGen.next() * 0.2
            (progAt(p - 12 * frame) * 0.05 + acSm * 2600.0).coerceIn(-32768.0, 32767.0).toInt().toShort()
        }
        guard4.pushSentMic(micFrame)
        val incoming = ShortArray(frame) { progAt(f * frame + it).toInt().toShort() }
        if (f >= 100 && guard4.checkIncoming(incoming)) lgAcBlocked++
    }
    println("JVM loopguard-acoustic: blocked $lgAcBlocked/500 frames (detections=${guard4.detectionCount}, lastCorr=${"%.2f".format(guard4.lastCorrelation)})")
    check(lgAcBlocked == 0) { "loop guard blocked acoustic-only programme material: $lgAcBlocked frames" }

    // ---- PLAYOUT WATCHDOG tests (v2.2 speaker-no-sound fix): the head
    // position is the only trustworthy liveness signal of an AudioTrack.
    // (a) healthy: head tracks writes -> never stalls.
    // (b) dead track: head frozen while writes continue -> exactly one
    //     stall report per episode.
    // (c) 32-bit head wraparound must not look like a stall.
    // (d) grace period: no verdict in the first GRACE_MS after start. ----
    val wd = PlayoutWatchdog()
    wd.onTrackStarted(0)
    var wdStall = false
    var simWritten = 0L
    for (tMs in 0..5000 step 10) {
        wd.onWrite(480); simWritten += 480
        if (tMs % 250 == 0) {
            val head = (simWritten - 960).toInt()
            if (wd.onHeadSample(head, tMs.toLong())) wdStall = true
        }
    }
    check(!wdStall && wd.stallCount == 0) { "watchdog fired on a healthy track" }
    // (b) head freezes at its current value; writes continue
    var wdReports = 0
    val frozenHead = (simWritten - 960).toInt()
    for (tMs in 5010..10000 step 10) {
        wd.onWrite(480)
        if (tMs % 250 == 0 && wd.onHeadSample(frozenHead, tMs.toLong())) wdReports++
    }
    println("JVM watchdog: healthyStall=$wdStall deadTrackReports=$wdReports stallCount=${wd.stallCount}")
    check(wdReports == 1 && wd.stallCount == 1) { "watchdog should report a dead track exactly once, got $wdReports" }
    // (c) wraparound: head starts just below 2^32 and advances across it
    val wd2 = PlayoutWatchdog()
    wd2.onTrackStarted(0)
    var wd2Stall = false
    var headRaw = -4800 // 0xFFFFED40 as a signed Int
    for (tMs in 0..5000 step 10) {
        wd2.onWrite(480)
        if (tMs % 250 == 0) {
            if (wd2.onHeadSample(headRaw, tMs.toLong())) wd2Stall = true
            headRaw += 480 * 25 // advance 250 ms worth, crossing the wrap
        }
    }
    check(!wd2Stall) { "watchdog mistook head wraparound for a stall" }
    // (d) grace: frozen head, but too early to judge
    val wd3 = PlayoutWatchdog()
    wd3.onTrackStarted(0)
    var wd3Early = false
    for (tMs in 0..1000 step 10) {
        wd3.onWrite(480)
        if (tMs % 250 == 0 && wd3.onHeadSample(0, tMs.toLong())) wd3Early = true
    }
    check(!wd3Early) { "watchdog fired inside the grace period" }
    println("JVM watchdog: wraparoundOK=true graceOK=true")
    println("JVM ALL OK")
}
