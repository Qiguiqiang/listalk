import com.qi.phoneaudiobridge.EchoProcessor
import com.qi.phoneaudiobridge.MicLevel
import com.qi.phoneaudiobridge.RateStep
import com.qi.phoneaudiobridge.RealFft
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.sin
import kotlin.math.sqrt
import kotlin.math.tanh

/*
 * The microphone path of the phone, measured on the shipped classes: a phone that plays
 * one voice while it listens to another. The loudspeaker has no bass and distorts, the
 * room reverberates, the threads run early and late, and buffers run dry.
 */

private const val FS = 48000
private const val B = 480

private class Rnd(seed: Long) {
    private val r = java.util.Random(seed)
    fun g() = r.nextGaussian()
    fun u(a: Double, b: Double) = a + (b - a) * r.nextDouble()
    fun n(k: Int) = r.nextInt(k)
}

/** Second-order resonance / band-pass. */
private class Band(f: Double, q: Double) {
    private val w = 2 * PI * f / FS; private val al = sin(w) / (2 * q); private val a0 = 1 + al
    private val b0 = al / a0; private val a1 = -2 * cos(w) / a0; private val a2 = (1 - al) / a0
    private var x1 = 0.0; private var x2 = 0.0; private var y1 = 0.0; private var y2 = 0.0
    fun run(x: Double): Double { val y = b0 * (x - x2) - a1 * y1 - a2 * y2; x2 = x1; x1 = x; y2 = y1; y1 = y; return y }
}

/** Something that behaves like speech: syllables with pitch and formants, hisses, and pauses. */
private fun speech(n: Int, pitch: Double, rms: Double, seed: Long): DoubleArray {
    val r = Rnd(seed); val out = DoubleArray(n); var i = 0; var phase = 0.0
    while (i < n) {
        if (r.n(7) == 0) { i += (FS * r.u(0.15, 0.5)).toInt(); continue }
        val len = (FS * r.u(0.09, 0.26)).toInt(); val hiss = r.n(4) == 0
        val f = if (hiss) listOf(Band(r.u(3500.0, 7000.0), 0.9)) else listOf(Band(r.u(280.0, 800.0), 4.0), Band(r.u(900.0, 2300.0), 6.0), Band(r.u(2400.0, 3400.0), 8.0))
        val p = pitch * r.u(0.85, 1.25); val loud = r.u(0.4, 1.2) * if (hiss) 0.35 else 1.0
        for (k in 0 until minOf(len, n - i)) {
            phase += p / FS; val pulse = if (phase >= 1) { phase -= 1.0; 8.0 } else 0.0
            val s = if (hiss) r.g() else pulse + 0.03 * r.g()
            var y = 0.0; for ((m, b) in f.withIndex()) y += b.run(s) / (m + 1)
            out[i + k] = y * loud * sin(PI * k / len).pow(0.6)
        }
        i += len
    }
    var e = 0.0; var c = 0; for (v in out) if (abs(v) > 1e-3) { e += v * v; c++ }
    val g = rms / sqrt(e / c); for (k in out.indices) out[k] *= g
    return out
}

/** From the loudspeaker to the microphone, room included. */
private class Way(seed: Long, rt: Double = 0.35, private val drive: Double = 0.7) {
    private val hp = Band(2200.0, 0.32); private val body = Band(1100.0, 1.2)
    private val taps = 64; private val at = IntArray(taps); private val amp = DoubleArray(taps)
    private val ring = DoubleArray(FS); private var p = 0
    init {
        val r = Rnd(seed); at[0] = 14; amp[0] = 1.0
        for (k in 1 until taps) { at[k] = 80 + (r.u(0.0, 1.0).pow(1.4) * rt * 0.7 * FS).toInt(); amp[k] = r.g() * 0.09 * 10.0.pow(-3.0 * at[k] / FS / rt) }
    }
    fun run(x: Double): Double {
        val y0 = hp.run(x) + 0.5 * body.run(x); val y = if (drive > 0) tanh(3 * drive * y0) / (3 * drive) else y0
        ring[p] = y; var s = 0.0
        for (k in 0 until taps) s += amp[k] * ring[(p - at[k] + FS) % FS]
        p = (p + 1) % FS; return s
    }
}

private fun db(e: Double, n: Int) = 10 * log10(e / maxOf(1, n) + 1e-12)

private class Outcome(val echoIn: Double, val echoOut: Double, val nearIn: Double, val nearOut: Double, val likeness: Double, val p: EchoProcessor)

/**
 * Runs a scene of [sec] seconds: the far voice all the time, the near one in [nearFrom, nearTo).
 * Echo figures are taken from [from] to [nearFrom], voice figures while both speak.
 */
private fun scene(sec: Int, delayMs: Int, echoDb: Double, nearDb: Double, nearFrom: Int, nearTo: Int, from: Double,
                  far: (Int) -> DoubleArray = { speech(it, 190.0, 0.1, 5) }, rt: Double = 0.35, drive: Double = 0.7,
                  jumps: Map<Int, Int> = emptyMap(), louderAt: Int = -1, cancel: Boolean = true, silentFar: Boolean = false): Outcome {
    val n = sec * FS; val ref = if (silentFar) DoubleArray(n) else far(n); val way = Way(11, rt, drive)
    val near = speech(n, 115.0, 10.0.pow(nearDb / 20), 77); val r = Rnd(3)
    for (i in 0 until n) if (i < nearFrom * FS || i >= nearTo * FS) near[i] = 0.0
    val echo0 = DoubleArray(n) { way.run(ref[it]) }
    var e = 0.0; var c = 0; for (v in echo0) if (abs(v) > 2e-3) { e += v * v; c++ }
    val g = if (c == 0) 0.0 else 10.0.pow(echoDb / 20) / sqrt(e / c)
    var shift = delayMs * FS / 1000; val mic = DoubleArray(n); val echo = DoubleArray(n)
    for (i in 0 until n) {
        jumps[i / FS]?.let { if (i % FS == 0) shift += it }
        val k = i - shift; val v = if (k in 0 until n) echo0[k] * g * (if (louderAt in 0..(i / FS)) 2.5 else 1.0) else 0.0
        echo[i] = v; mic[i] = v + near[i] + r.g() * 7e-4
    }
    val p = EchoProcessor(); var pushed = 0; val jitter = Rnd(9)
    var ei = 0.0; var eo = 0.0; var en = 0; var ni = 0.0; var no = 0.0; var nn = 0; var cross = 0.0
    // The path itself takes the rumble out; compare the near voice with what that would make of it.
    val a = 1 / (1 + 2 * PI * 70 / FS); var x1 = 0.0; var y1 = 0.0; var y2 = 0.0
    val want = DoubleArray(n) { i -> val h = a * (y1 + near[i] - x1); y2 = a * (y2 + h - y1); x1 = near[i]; y1 = h; y2 }
    for (f in 0 until n / B) {
        val now = 1000L + f * 10; val until = minOf(n / B, f + 1 + jitter.n(4))
        while (pushed < until) { val o = pushed * B; p.pushPlayback(ShortArray(B) { (ref[o + it] * 32767).toInt().toShort() }, now); pushed++ }
        val m = ShortArray(B) { (mic[f * B + it] * 32767).toInt().coerceIn(-32768, 32767).toShort() }
        p.processCapture(m, cancel, false, now)
        if (f == 0) continue
        for (i in 0 until B) {
            val t = (f - 1) * B + i; val o = m[i] / 32768.0 // 10 ms late
            if (t >= from * FS && t < nearFrom * FS) { ei += echo[t] * echo[t]; eo += o * o; en++ }
            if (t >= (nearFrom + 0.2) * FS && t < nearTo * FS) { ni += want[t] * want[t]; no += o * o; cross += want[t] * o; nn++ }
        }
    }
    return Outcome(db(ei, en), db(eo, en), db(ni, nn), db(no, nn), cross / sqrt(ni * no + 1e-12), p)
}

private fun report(name: String, o: Outcome, least: Double, like: Double) {
    val removed = o.echoIn - o.echoOut
    println("JVM echo %-22s removed=%5.1f dB  voice kept=%5.1f dB likeness=%.2f  %s".format(name, removed, o.nearOut - o.nearIn, o.likeness,
        o.p.status.let { "delay=${it.delayMs} ms filter=${"%.0f".format(it.filterDb)} dB" }))
    check(removed >= least) { "$name: only $removed dB of the echo removed" }
    check(o.likeness >= like) { "$name: the near voice came through badly (${o.likeness})" }
}

fun main() {
    // ---- the transform ----
    for (size in intArrayOf(8, 512, 1024, 8192)) {
        val r = Rnd(1); val x = FloatArray(size) { r.g().toFloat() }; val re = FloatArray(size / 2 + 1); val im = FloatArray(size / 2 + 1); val y = FloatArray(size)
        val t = RealFft(size); t.forward(x, re, im)
        for (k in intArrayOf(0, 1, size / 4, size / 2)) {
            var a = 0.0; var b = 0.0; for (i in 0 until size) { a += x[i] * cos(2 * PI * k * i / size); b -= x[i] * sin(2 * PI * k * i / size) }
            check(abs(a - re[k]) < 1e-2 && abs(b - im[k]) < 1e-2) { "fft $size bin $k: ${re[k]},${im[k]} instead of $a,$b" }
        }
        t.inverse(re, im, y); check((0 until size).all { abs(x[it] - y[it]) < 1e-4 }) { "fft $size does not come back" }
    }
    println("JVM fft: OK")

    // ---- echo ----
    report("speech", scene(16, 120, -24.0, -30.0, 8, 15, 3.0), 28.0, 0.90)
    report("speech, slow phone", scene(16, 310, -24.0, -30.0, 8, 15, 3.0), 28.0, 0.90)
    report("reverberant room", scene(16, 90, -26.0, -30.0, 8, 15, 3.0, rt = 0.7), 24.0, 0.88)
    report("loud and distorted", scene(16, 120, -16.0, -26.0, 8, 15, 3.0, drive = 1.6), 18.0, 0.60)
    report("buffer ran dry", scene(16, 120, -24.0, -30.0, 13, 15, 7.5, jumps = mapOf(4 to 480, 6 to -960)), 28.0, 0.88)
    report("phone turned up", scene(16, 120, -30.0, -30.0, 9, 15, 6.0, louderAt = 5), 26.0, 0.85)
    fun beat(n: Int) = DoubleArray(n) { i -> // repeats itself exactly, the worst case for finding the delay
        val t = i % (FS / 4); val bar = i / (FS / 4) % 8; val env = exp(-9.0 * t / FS)
        var s = 0.0; for (h in 1..9) s += sin(2 * PI * (220 * 2.0.pow(intArrayOf(0, 3, 7, 12, 7, 3, 5, 8)[bar] / 12.0)) * h * t / FS + h) / h
        0.07 * env * s + 0.05 * exp(-40.0 * t / FS) * sin(t * t * 0.7)
    }
    // A filter learns little from a few pure tones that never change; real songs do better.
    report("music that only repeats", scene(20, 140, -22.0, -28.0, 12, 19, 6.0, far = ::beat), 8.0, 0.60)

    // ---- nothing to remove: the voice must pass as it is ----
    for ((name, o) in listOf(
        "headset" to scene(10, 120, -120.0, -26.0, 2, 9, 1.0),
        "nothing plays" to scene(10, 120, -120.0, -26.0, 2, 9, 1.0, silentFar = true),
        "switched off" to scene(10, 120, -120.0, -26.0, 2, 9, 1.0, cancel = false))) {
        println("JVM echo %-22s voice kept=%5.2f dB likeness=%.3f".format(name, o.nearOut - o.nearIn, o.likeness))
        check(abs(o.nearOut - o.nearIn) < 0.5 && o.likeness > 0.99) { "$name: the voice was changed" }
    }

    // ---- playback pauses, then goes on: the counts no longer match, the echo must stay away ----
    run {
        val n = 14 * FS; val ref = speech(n, 190.0, 0.1, 5); val way = Way(11); val e0 = DoubleArray(n) { way.run(ref[it]) * 0.6 }; val r = Rnd(3)
        val p = EchoProcessor(); var i2 = 0.0; var o2 = 0.0; var c = 0; val d = 120 * FS / 1000
        for (f in 0 until n / B) {
            val gap = f in 600 until 900; val now = 1000L + f * 10
            if (!gap) p.pushPlayback(ShortArray(B) { (ref[f * B + it] * 32767).toInt().toShort() }, now)
            val m = ShortArray(B) { val k = f * B + it - d; val heard = k >= 0 && k / B !in 600 until 900; (((if (heard) e0[k] else 0.0) + r.g() * 7e-4) * 32767).toInt().toShort() }
            val e = if (f >= 1000) m.sumOf { (it / 32768.0).pow(2) } else 0.0
            p.processCapture(m, true, false, now)
            if (f >= 1000) { i2 += e; o2 += m.sumOf { (it / 32768.0).pow(2) }; c += B }
        }
        val removed = db(i2, c) - db(o2, c); println("JVM echo after a pause          removed=%5.1f dB".format(removed)); check(removed > 24) { "after a pause: $removed dB" }
    }

    // ---- rumble ----
    fun tone(f: Double): Double {
        val p = EchoProcessor(); var a = 0.0; var b = 0.0
        for (k in 0 until 100) { val m = ShortArray(B) { (sin(2 * PI * f * (k * B + it) / FS) * 12000).toInt().toShort() }
            if (k > 20) a += m.sumOf { it.toDouble() * it }; p.processCapture(m, true, false, k * 10L); if (k > 20) b += m.sumOf { it.toDouble() * it } }
        return 10 * log10(b / a)
    }
    val thump = tone(30.0); val voice = tone(200.0); println("JVM rumble: 30 Hz %.1f dB, 200 Hz %.2f dB".format(thump, voice)); check(thump < -15 && voice > -1.5)

    // ---- howling is turned down, and comes back afterwards ----
    run {
        val p = EchoProcessor(); val r = Rnd(2); var low = 0f
        for (k in 0 until 900) {
            p.pushPlayback(ShortArray(B) { (r.g() * 300).toInt().toShort() }, 1000L + k * 10)
            val m = ShortArray(B) { if (k < 400) (sin(2 * PI * 2600.0 * (k * B + it) / FS) * 20000).toInt().toShort() else (r.g() * 60).toInt().toShort() }
            p.processCapture(m, true, false, 1000L + k * 10); low = minOf(low, p.status.guardDb)
        }
        println("JVM howling: down to %.0f dB, afterwards %.0f dB".format(low, p.status.guardDb)); check(low < -9 && p.status.guardDb > low + 3)
    }

    // ---- the level: a quiet voice is lifted, a loud one tamed, the pauses are left alone ----
    fun level(rms: Double, strong: Boolean): Double {
        val v = speech(12 * FS, 120.0, rms, 4); val l = MicLevel(); var e = 0.0; var c = 0
        for (f in 0 until v.size / B) { val x = ShortArray(B) { (v[f * B + it] * 32767).toInt().coerceIn(-32768, 32767).toShort() }; val on = x.any { abs(it.toInt()) > 40 }
            l.apply(x, on, strong); if (f > 800) for (s in x) if (abs(s.toInt()) > 60) { e += (s / 32768.0).pow(2); c++ } }
        return db(e, c)
    }
    val q = level(0.01, false); val qs = level(0.01, true); val loud = level(0.35, false)
    println("JVM level: a voice at -40 dBFS becomes %.0f, with high sensitivity %.0f; one at -9 becomes %.0f".format(q, qs, loud))
    check(q > -36 && qs > q + 5 && qs < -14 && loud < -10)

    // ---- 48 kHz to the network's rate and back ----
    for (k in intArrayOf(2, 3)) {
        fun pass(f: Double): Double { val d = RateStep(k); val u = RateStep(k); var a = 0.0; var b = 0.0
            for (m in 0 until 60) { val x = ShortArray(B) { (sin(2 * PI * f * (m * B + it) / FS) * 9000).toInt().toShort() }; val y = u.up(d.down(x)); check(y.size == B)
                if (m > 5) { a += x.sumOf { it.toDouble() * it }; b += y.sumOf { it.toDouble() * it } } }
            return 10 * log10(b / a + 1e-9) }
        val keep = pass(1000.0); val gone = pass(FS / k * 0.78); println("JVM rate /$k: 1 kHz %.2f dB, above the limit %.0f dB".format(keep, gone)); check(abs(keep) < 0.3 && gone < -28)
    }
    println("ECHO OK")
}