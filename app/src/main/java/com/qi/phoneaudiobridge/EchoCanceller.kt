package com.qi.phoneaudiobridge

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sin
import kotlin.math.sqrt

// Pure Kotlin, no Android imports: tools/TestEcho.kt runs exactly what the phone runs.

/** FFT of real signals; [size] is a power of two. Owns its scratch space, so one per thread. */
class RealFft(val size: Int) {
    private val half = size / 2
    private val twR = FloatArray(half) { cos(2 * PI * it / half).toFloat() }
    private val twI = FloatArray(half) { -sin(2 * PI * it / half).toFloat() }
    private val unR = FloatArray(half) { cos(2 * PI * it / size).toFloat() }
    private val unI = FloatArray(half) { sin(2 * PI * it / size).toFloat() }
    private val rev = IntArray(half)
    private val zr = FloatArray(half)
    private val zi = FloatArray(half)

    init {
        require(size >= 8 && size and (size - 1) == 0)
        val bits = Integer.numberOfTrailingZeros(half)
        for (i in 0 until half) rev[i] = Integer.reverse(i) ushr (32 - bits)
    }

    private fun run() {
        val re = zr; val im = zi; val n = half
        var i = 0
        while (i < n) {
            val ar = re[i]; val ai = im[i]; val br = re[i + 1]; val bi = im[i + 1]
            re[i] = ar + br; im[i] = ai + bi; re[i + 1] = ar - br; im[i + 1] = ai - bi
            i += 2
        }
        var len = 4
        while (len <= n) {
            val h = len shr 1; val step = n / len
            var s = 0
            while (s < n) {
                var t = 0
                for (j in s until s + h) {
                    val wr = twR[t]; val wi = twI[t]; val k = j + h
                    val xr = re[k] * wr - im[k] * wi; val xi = re[k] * wi + im[k] * wr
                    re[k] = re[j] - xr; im[k] = im[j] - xi
                    re[j] += xr; im[j] += xi
                    t += step
                }
                s += len
            }
            len = len shl 1
        }
    }

    /** Bins 0..size/2 of [x] into [re], [im]. */
    fun forward(x: FloatArray, re: FloatArray, im: FloatArray) {
        for (i in 0 until half) { val r = rev[i]; zr[r] = x[2 * i]; zi[r] = x[2 * i + 1] }
        run()
        re[0] = zr[0] + zi[0]; im[0] = 0f
        re[half] = zr[0] - zi[0]; im[half] = 0f
        for (k in 1 until half) {
            val m = half - k
            val er = 0.5f * (zr[k] + zr[m]); val ei = 0.5f * (zi[k] - zi[m])
            val or = 0.5f * (zi[k] + zi[m]); val oi = 0.5f * (zr[m] - zr[k])
            val c = unR[k]; val s = unI[k]
            re[k] = er + or * c + oi * s
            im[k] = ei + oi * c - or * s
        }
    }

    /** The exact inverse of [forward]. */
    fun inverse(re: FloatArray, im: FloatArray, x: FloatArray) {
        for (k in 0 until half) {
            val m = half - k
            val er = 0.5f * (re[k] + re[m]); val ei = 0.5f * (im[k] - im[m])
            val dr = 0.5f * (re[k] - re[m]); val di = 0.5f * (im[k] + im[m])
            val c = unR[k]; val s = unI[k]
            val r = rev[k]
            zr[r] = er - (dr * s + di * c)
            zi[r] = -(ei + dr * c - di * s)
        }
        run()
        val g = 1f / half
        for (i in 0 until half) { x[2 * i] = zr[i] * g; x[2 * i + 1] = -zi[i] * g }
    }
}

/** The recent past of a sound, addressed by how many samples came before. Unknown samples read as 0. */
class Timeline(private val capacity: Int) {
    private val ring = FloatArray(capacity)
    @Volatile var total = 0L
        private set

    @Synchronized fun push(x: FloatArray, n: Int = x.size) {
        var p = (total % capacity).toInt()
        for (i in 0 until n) { ring[p] = x[i]; if (++p == capacity) p = 0 }
        total += n
    }

    /** [n] samples up to (not including) [end] into [out] from [at]. */
    @Synchronized fun read(end: Long, out: FloatArray, n: Int, at: Int = 0) {
        val oldest = max(0L, total - capacity)
        for (i in 0 until n) {
            val t = end - n + i
            out[at + i] = if (t < oldest || t >= total) 0f else ring[(t % capacity).toInt()]
        }
    }

    @Synchronized fun clear() { ring.fill(0f); total = 0 }
}

/**
 * Finds how long a sound takes from the player to the microphone: buffers, the
 * audio hardware and the air, anywhere from 20 to 500 ms and different on every phone.
 *
 * Both streams are counted in samples, so the answer does not depend on when a
 * thread happened to run. It is the peak of the whitened cross-correlation at 8 kHz,
 * averaged over about half a second, and it goes on being checked: a buffer that ran
 * dry moves it.
 */
class EchoDelay(rateHz: Int) {
    private val step = max(1, rateHz / 8000)
    private val size = 8192
    private val span = 4096 // microphone samples compared at once, and the range of delays searched
    private val ahead = 320 // 40 ms: the player may be ahead of the count
    private val ref = Timeline(1 shl 15)
    private val mic = Timeline(1 shl 14)
    private val fft = RealFft(size)
    private val bins = size / 2 + 1
    private val a = FloatArray(size); private val b = FloatArray(size)
    private val ar = FloatArray(bins); private val ai = FloatArray(bins)
    private val br = FloatArray(bins); private val bi = FloatArray(bins)
    private val sr = FloatArray(bins); private val si = FloatArray(bins)
    private var refCarry = FloatArray(480); private var micCarry = FloatArray(480)
    private var base = Long.MIN_VALUE
    private var candidate = 0L; private var seen = 0; private var misses = 0

    /** A sample played as number n is heard as microphone sample n + [offset]. */
    @Volatile var offset = 0L; private set
    @Volatile var known = false; private set
    /** Measured, not just assumed. */
    @Volatile var sure = false; private set
    /** How far the peak stands out of the noise; about 4 when there is nothing to find. */
    @Volatile var clarity = 0f; private set

    private fun thin(x: FloatArray, out: FloatArray): Int {
        val n = x.size / step
        for (i in 0 until n) { var s = 0f; for (j in 0 until step) s += x[i * step + j]; out[i] = s / step }
        return n
    }
    fun played(x: FloatArray) { if (refCarry.size < x.size) refCarry = FloatArray(x.size); ref.push(refCarry, thin(x, refCarry)) }
    fun heard(x: FloatArray) { if (micCarry.size < x.size) micCarry = FloatArray(x.size); mic.push(micCarry, thin(x, micCarry)) }

    fun reset() { ref.clear(); mic.clear(); forget(); known = false; offset = 0 }
    /** Until it is measured, take it to be this. */
    fun assume(offset: Long) { this.offset = offset; known = true; sure = false }
    /** Start over. The last answer stands until there is a better one. */
    fun forget() { sure = false; base = Long.MIN_VALUE; sr.fill(0f); si.fill(0f); seen = 0; misses = 0; clarity = 0f }

    /**
     * Look again. Returns by how much [offset] moved, 0 if it did not.
     * [fit]: how well the filter does with the present answer, in dB.
     */
    fun update(fit: Float): Long {
        val now = mic.total - ref.total
        if (base == Long.MIN_VALUE || abs(base + ahead - now) > 800) { forget(); base = now - ahead }
        mic.read(mic.total, a, span, size - span)
        java.util.Arrays.fill(a, 0, size - span, 0f)
        ref.read(mic.total - base, b, size)
        var ea = 0f; for (i in size - span until size) ea += a[i] * a[i]
        var eb = 0f; for (i in size - span - 1200 until size) eb += b[i] * b[i]
        if (eb / span < 1e-7f || ea / span < 1e-9f) return 0 // -70 dBFS: nothing plays, or a dead microphone
        fft.forward(a, ar, ai); fft.forward(b, br, bi)
        val lo = 200 * size / 8000; val hi = 3600 * size / 8000
        for (k in lo until hi) {
            val cr = ar[k] * br[k] + ai[k] * bi[k]; val ci = ai[k] * br[k] - ar[k] * bi[k]
            val g = 0.25f / (sqrt(cr * cr + ci * ci) + 1e-9f)
            sr[k] = 0.75f * sr[k] + cr * g; si[k] = 0.75f * si[k] + ci * g
        }
        fft.inverse(sr, si, b)
        var best = 0; var top = 0f; var sum = 0f
        for (i in 0 until span) { val v = abs(b[i]); sum += v * v; if (v > top) { top = v; best = i } }
        clarity = top / (sqrt(sum / span) + 1e-12f)
        val found = (base + best) * step
        val near = 24 * step // 3 ms: the filter covers that much by itself
        if (clarity < (if (sure) 7.5f else 10f)) {
            seen = 0
            if (++misses > 50 && !sure) forget()
            return 0
        }
        misses = 0
        if (sure) {
            // Music repeats itself, so another peak alone proves nothing: the present one has to be gone.
            if (abs(found - offset) <= near) { seen = 0; return 0 }
            val at = (offset / step - base).toInt(); var here = 0f
            for (i in max(0, at - 24)..min(span - 1, at + 24)) here = max(here, abs(b[i]))
            if (top < here * (if (fit > 6f) 2f else 1.5f)) { seen = 0; return 0 }
        }
        if (abs(found - candidate) <= 2 * step) seen++ else { candidate = found; seen = 1 }
        if (seen < (if (!sure) 3 else if (fit > 6f) 8 else 4)) return 0
        val moved = if (known) found - offset else 0
        offset = found; known = true; sure = true; seen = 0
        return moved
    }
}
/**
 * Takes what the phone plays out of what its microphone hears.
 *
 * The way from the loudspeaker to the microphone, room included, is modelled by a
 * filter of [partitions] blocks that learns all the time (a frequency-domain Kalman
 * filter: Enzner and Vary 2006). It keeps an uncertainty for every frequency, and
 * takes whatever it cannot explain for the voice in the room. So it learns quickly
 * while only the loudspeaker is heard, and holds still while someone speaks; no
 * separate double-talk detector has to guess.
 */
class EchoCanceller(val block: Int, val partitions: Int) {
    val size = Integer.highestOneBit(2 * block - 1) * 2
    val bins = size / 2 + 1
    private val fft = RealFft(size)
    private val xr = Array(partitions) { FloatArray(bins) }; private val xi = Array(partitions) { FloatArray(bins) }
    private val wr = Array(partitions) { FloatArray(bins) }; private val wi = Array(partitions) { FloatArray(bins) }
    // A room answers less and less, so the later blocks start with less to expect.
    private val prior = FloatArray(partitions) { Math.pow(10.0, -0.2 * it).toFloat() }
    private val doubt = Array(partitions) { p -> FloatArray(bins) { prior[p] } }
    private var head = 0
    private var last = Long.MIN_VALUE
    private var tidy = 0; private var age = 0
    private val t = FloatArray(size)
    private val sr = FloatArray(bins); private val si = FloatArray(bins)
    private val power = FloatArray(bins); private val other = FloatArray(bins); private val near = FloatArray(bins)
    private var micAvg = 0f; private var errAvg = 0f; private var bad = 0

    /** Echo the filter may have missed because it has not heard these frequencies long enough, power per bin. */
    val unsure = FloatArray(bins)
    /** What the last blocks of the filter still contribute: the start of the reverberation it does not reach. */
    val late = FloatArray(bins)
    /** How the reverberation fades from one block to the next (power). */
    @Volatile var fade = 0.6f; private set

    /** How much of the echo the filter removes, in dB, measured while something plays. */
    @Volatile var gainDb = 0f; private set
    /** Times the filter had to start over. */
    @Volatile var restarts = 0; private set

    fun reset() {
        for (p in 0 until partitions) { wr[p].fill(0f); wi[p].fill(0f); xr[p].fill(0f); xi[p].fill(0f); doubt[p].fill(prior[p]) }
        other.fill(0f); last = Long.MIN_VALUE; micAvg = 0f; errAvg = 0f; gainDb = 0f; bad = 0
    }

    /** The loudspeaker got louder or quieter by this factor: so did its echo. */
    fun scale(by: Float) {
        for (p in 0 until partitions) for (k in 0 until bins) { wr[p][k] *= by; wi[p][k] *= by; doubt[p][k] *= by * by }
    }

    /** The filter begins [by] samples later from now on, and what it has learned moves with it. */
    fun slide(by: Int) {
        val h = FloatArray(partitions * block)
        for (p in 0 until partitions) { fft.inverse(wr[p], wi[p], t); System.arraycopy(t, 0, h, p * block, block) }
        for (p in 0 until partitions) {
            t.fill(0f)
            for (i in 0 until block) { val k = p * block + i + by; if (k >= 0 && k < h.size) t[i] = h[k] }
            fft.forward(t, wr[p], wi[p])
        }
    }

    /**
     * [mic] minus its echo goes to [out], the echo itself to [echo].
     * [end]: the played sample that is heard, by the shortest way, right after this block.
     */
    fun process(mic: FloatArray, played: Timeline, end: Long, out: FloatArray, echo: FloatArray, learn: Boolean = true) {
        if (end == last + block) {
            head = (head + partitions - 1) % partitions
            played.read(end, t, size); fft.forward(t, xr[head], xi[head])
        } else for (p in 0 until partitions) { // the delay moved: line the past up again
            played.read(end - p.toLong() * block, t, size)
            val s = (head + p) % partitions; fft.forward(t, xr[s], xi[s])
        }
        last = if (end > played.total) Long.MIN_VALUE else end // the player is late: read that part again next time
        sr.fill(0f); si.fill(0f)
        for (p in 0 until partitions) {
            val s = (head + p) % partitions; val a = xr[s]; val b = xi[s]; val c = wr[p]; val d = wi[p]
            for (k in 0 until bins) { sr[k] += a[k] * c[k] - b[k] * d[k]; si[k] += a[k] * d[k] + b[k] * c[k] }
        }
        fft.inverse(sr, si, t)
        val skip = size - block
        var em = 0f; var ee = 0f; var ey = 0f
        for (i in 0 until block) {
            val y = t[skip + i]; val e = mic[i] - y
            echo[i] = y; out[i] = e
            em += mic[i] * mic[i]; ee += e * e; ey += y * y
        }
        micAvg += 0.05f * (em - micAvg); errAvg += 0.05f * (ee - errAvg)
        if (ey > 0.1f * em && ey > 1e-7f * block) gainDb += 0.02f * ((10 * kotlin.math.log10((em + 1e-9f) / (ee + 1e-9f))).coerceIn(-10f, 60f) - gainDb)
        // It may only ever take sound away. Adding some means the way changed a lot.
        if (errAvg > 1.5f * micAvg && ey > 1e-7f * block) {
            if (++bad > 8) { for (p in 0 until partitions) { wr[p].fill(0f); wi[p].fill(0f); doubt[p].fill(prior[p]) }; restarts++; bad = 0; errAvg = micAvg }
        } else bad = 0
        if (ee > em) for (i in 0 until block) { out[i] = mic[i] }
        if (!learn) return

        java.util.Arrays.fill(t, 0, skip, 0f)
        for (i in 0 until block) t[skip + i] = mic[i] - echo[i]
        fft.forward(t, sr, si)
        power.fill(0f)
        for (p in 0 until partitions) {
            val s = (head + p) % partitions; val a = xr[s]; val b = xi[s]; val d = doubt[p]
            for (k in 0 until bins) power[k] += d[k] * (a[k] * a[k] + b[k] * b[k])
        }
        val part = block.toFloat() / size
        for (k in 0 until bins) unsure[k] = part * power[k]
        late.fill(0f)
        for (p in partitions - 2 until partitions) {
            val s = (head + p) % partitions; val a = xr[s]; val b = xi[s]; val c = wr[p]; val d = wi[p]
            for (k in 0 until bins) late[k] += 0.5f * part * (a[k] * a[k] + b[k] * b[k]) * (c[k] * c[k] + d[k] * d[k])
        }
        if (++age % 50 == 0) measureFade()
        // What the filter did not explain, averaged over a few neighbouring frequencies.
        var run = 0f
        for (k in 0 until bins + NEAR) {
            if (k < bins) run += sr[k] * sr[k] + si[k] * si[k]
            if (k > 2 * NEAR) { val o = k - 2 * NEAR - 1; run -= sr[o] * sr[o] + si[o] * si[o] }
            if (k >= NEAR) near[k - NEAR] = max(run, 0f) / (2 * NEAR + 1)
        }
        for (k in 0 until bins) {
            val e = near[k]
            other[k] = if (e > other[k]) e else other[k] + 0.3f * (e - other[k])
            val g = 1f / (part * power[k] + other[k] + FLOOR)
            power[k] = g; sr[k] *= g; si[k] *= g
        }
        for (p in 0 until partitions) {
            val s = (head + p) % partitions; val a = xr[s]; val b = xi[s]; val c = wr[p]; val d = wi[p]; val q = doubt[p]
            for (k in 0 until bins) {
                val v = q[k]
                c[k] += v * (a[k] * sr[k] + b[k] * si[k])
                d[k] += v * (a[k] * si[k] - b[k] * sr[k])
                val known = 1f - part * v * power[k] * (a[k] * a[k] + b[k] * b[k])
                q[k] = KEEP * max(known, 0f) * v + (1f - KEEP) * (c[k] * c[k] + d[k] * d[k])
            }
        }
        // Each block of the filter is [block] long; what leaks beyond is cleared, a few blocks at a time.
        repeat(4) {
            val c = wr[tidy]; val d = wi[tidy]
            fft.inverse(c, d, t); java.util.Arrays.fill(t, block, size, 0f); fft.forward(t, c, d)
            tidy = (tidy + 1) % partitions
        }
    }

    /** The later half of the filter fades like the room does. */
    private fun measureFade() {
        var n = 0; var sx = 0f; var sy = 0f; var sxx = 0f; var sxy = 0f
        val lo = 300 * size / RATE; val hi = 4000 * size / RATE
        for (p in partitions / 4 until partitions) {
            var e = 1e-12f; val c = wr[p]; val d = wi[p]
            for (k in lo until hi) e += c[k] * c[k] + d[k] * d[k]
            val y = kotlin.math.ln(e); n++; sx += p; sy += y; sxx += p * p; sxy += p * y
        }
        val slope = (n * sxy - sx * sy) / (n * sxx - sx * sx)
        fade += 0.2f * (kotlin.math.exp(slope).coerceIn(0.4f, 0.9f) - fade)
    }

    private companion object {
        const val RATE = 48000
        const val NEAR = 4
        const val KEEP = 0.9995f
        const val FLOOR = 1e-6f
    }
}
