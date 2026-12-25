package com.qi.phoneaudiobridge

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sin
import kotlin.math.sqrt

/**
 * The second half of the echo removal. A filter cannot predict the distortion of a small
 * loudspeaker, nor a reverberation longer than itself, so what it leaves over is estimated
 * here and taken away frequency by frequency:
 *  - a share of the echo in each band, plus a share that grows with the cube of the
 *    loudness (that is how distortion grows). Both are learned from how the remainder
 *    rises and falls with the echo; a voice in the room rises and falls on its own.
 *  - the reverberation after the end of the filter,
 *  - whatever the filter itself is not sure about yet.
 * The gaps are filled with the room's own noise, so the line never sounds dead.
 */
class EchoSuppressor(private val block: Int, rateHz: Int) {
    private val size = Integer.highestOneBit(2 * block - 1) * 2
    private val bins = size / 2 + 1
    private val fft = RealFft(size)
    private val window = FloatArray(2 * block) { sin(PI * (it + 0.5) / (2 * block)).toFloat() }
    private val hz = rateHz.toFloat() / size
    private val edges: IntArray = EDGES.map { (it / hz).toInt() }.filter { it < bins - 1 }.distinct().plus(bins).toIntArray()
    private val bands = edges.size - 1
    private val from = (300 / hz).toInt(); private val to = min(bins, (5000 / hz).toInt())
    private val x0 = FloatArray(block); private val y0 = FloatArray(block)
    private val t = FloatArray(size); private val carry = FloatArray(block)
    private val er = FloatArray(bins); private val ei = FloatArray(bins); private val e2 = FloatArray(bins)
    private val yr = FloatArray(bins); private val yi = FloatArray(bins); private val y2 = FloatArray(bins)
    private val near = FloatArray(bins)   // echo that remains at once
    private val tail = FloatArray(bins)   // and later, as reverberation
    private val left = FloatArray(bins)
    private val before = FloatArray(bins) // what was kept a block ago
    private val gain = FloatArray(bins)
    private val calm = FloatArray(bins); private val low = FloatArray(bins) { 1f }; private val noise = FloatArray(bins)
    private var lowAge = 0
    // Per band: means and (co)variances of the remainder, the echo and the cubed loudness.
    private val mE = DoubleArray(bands); private val m1 = DoubleArray(bands); private var m2 = 0.0
    private val s11 = DoubleArray(bands); private val s12 = DoubleArray(bands); private var s22 = 0.0
    private val r1 = DoubleArray(bands); private val r2 = DoubleArray(bands)
    private var primed = false; private var loudest = 1e-3
    private var kept = 0f; private var gone = 0f; private var hold = 0
    private var seed = 1

    /** Someone in the room is heard, not only the loudspeaker. */
    @Volatile var voice = false; private set
    /** An echo is there to be removed. */
    @Volatile var playing = false; private set
    /** The share of the energy in the strongest few frequencies: near 1 when it whistles. */
    var purity = 0f; private set

    fun reset() {
        for (a in arrayOf(x0, y0, carry, near, tail, left, before, calm, noise)) a.fill(0f)
        low.fill(1f); lowAge = 0; hold = 0; voice = false; playing = false; kept = 0f; gone = 0f
        for (a in arrayOf(mE, m1, s11, s12, r1, r2)) a.fill(0.0)
        m2 = 0.0; s22 = 0.0; primed = false; loudest = 1e-3
    }

    private fun load(prev: FloatArray, cur: FloatArray, re: FloatArray, im: FloatArray, power: FloatArray) {
        for (i in 0 until block) { t[i] = prev[i] * window[i]; t[block + i] = cur[i] * window[block + i] }
        java.util.Arrays.fill(t, 2 * block, size, 0f)
        fft.forward(t, re, im)
        for (k in 0 until bins) power[k] = re[k] * re[k] + im[k] * im[k]
        System.arraycopy(cur, 0, prev, 0, block)
    }

    /**
     * [x], one block after the filter, becomes the cleaned sound one block (10 ms) late.
     * [echo] is what the [filter] took out of it. [quieter] also lowers the room's noise.
     */
    fun process(x: FloatArray, echo: FloatArray, filter: EchoCanceller?, quieter: Boolean) {
        load(x0, x, er, ei, e2); load(y0, echo, yr, yi, y2)
        var y = 0f; for (k in from until to) y += y2[k]
        playing = filter != null && y > 1e-6f
        learn(sqrt(y / (to - from)).toDouble())
        val unsureBy = if (voice) 0.3f else 1f
        val fade = filter?.fade ?: 0f
        var e = 0f; var l = 0f; var q = 0f; var peak = 0f; var all = 1e-12f
        for (k in 0 until bins) {
            if (filter != null) {
                tail[k] = fade * (tail[k] + filter.late[k])
                left[k] = near[k] + unsureBy * filter.unsure[k] + tail[k]
            } else left[k] = 0f
            calm[k] += 0.6f * (e2[k] - calm[k])
            if (calm[k] < low[k]) low[k] = calm[k]
            if (k in from until to) { e += e2[k]; l += left[k]; q += noise[k] }
            if (k in 2 until bins - 2) { all += e2[k]; peak = max(peak, e2[k - 1] + e2[k] + e2[k + 1]) }
        }
        purity = peak / all
        // The quietest each frequency has been for a second or so is the room itself.
        if (++lowAge >= 100) {
            for (k in 0 until bins) {
                noise[k] = if (noise[k] == 0f) 2 * low[k] else noise[k] + 0.5f * (2 * low[k] - noise[k])
                low[k] = calm[k]
            }
            lowAge = 0
        }
        kept += 0.35f * (e - kept); gone += 0.35f * (l - gone)
        hold = if (kept > 3 * gone + 3 * q) min(hold + 2, 20) else max(hold - 1, 0)
        voice = hold > 4

        val over = if (voice) 1.5f else 6f
        val floor = if (voice) 0.1f else 0.003f
        val hush = if (quieter) 0.22f else 1f
        for (b in 0 until bands) {
            var whole = 1f
            if (!voice) {
                var a = 0f; var c = 0f
                for (k in edges[b] until edges[b + 1]) { a += e2[k]; c += left[k] }
                whole = (1 - over * c / (a + 1e-12f)).coerceIn(0f, 1f)
            }
            for (k in edges[b] until edges[b + 1]) {
                val bad = over * left[k] + (if (quieter) 1.5f * noise[k] else 0f) + 1e-12f
                val prio = (0.7f * before[k] + 0.3f * max(e2[k] - bad, 0f)) / bad
                val g = max(min(prio / (1 + prio), whole), if (left[k] > 0.1f * noise[k]) min(floor, hush) else hush)
                gain[k] = g; before[k] = g * g * e2[k]
            }
        }
        for (k in 0 until bins) {
            val g = 0.5f * gain[k] + 0.25f * (gain[if (k > 0) k - 1 else 0] + gain[if (k < bins - 1) k + 1 else k])
            er[k] *= g; ei[k] *= g
            val gap = hush * hush - g * g
            if (playing && gap > 0) {
                seed = seed * 1664525 + 1013904223
                val r = seed ushr 22; val a = sqrt(gap * noise[k])
                er[k] += a * COS[r]; ei[k] += a * COS[(r + 256) and 1023]
            }
        }
        im0()
        fft.inverse(er, ei, t)
        for (i in 0 until block) { x[i] = carry[i] + t[i] * window[i]; carry[i] = t[block + i] * window[block + i] }
    }

    private fun im0() { ei[0] = 0f; ei[bins - 1] = 0f }

    /** How much remains of an echo this loud, from how it went so far. */
    private fun learn(loud: Double) {
        loudest = max(loud, loudest * 0.9995)
        val r = loud / loudest; val cube = loudest * r * r * r
        val start = !primed && loud > 0.03
        m2 += 0.02 * (cube - m2); val d2 = cube - m2
        if (start) { primed = true; s22 = cube * cube } else s22 += 0.008 * (d2 * d2 - s22)
        for (b in 0 until bands) {
            var a = 0f; var c = 0f
            for (k in edges[b] until edges[b + 1]) { a += e2[k]; c += y2[k] }
            val n = edges[b + 1] - edges[b]; val e = sqrt((a / n).toDouble()); val y = sqrt((c / n).toDouble())
            mE[b] += 0.02 * (e - mE[b]); m1[b] += 0.02 * (y - m1[b])
            val de = e - mE[b]; val d1 = y - m1[b]
            if (start) { // until there is something to go by: half of it
                val v = max(y, 0.1 * loud); s11[b] = v * v; s12[b] = 0.0; r1[b] = 0.5 * s11[b]; r2[b] = 0.5 * s22
            } else {
                s11[b] += 0.008 * (d1 * d1 - s11[b]); s12[b] += 0.008 * (d1 * d2 - s12[b])
                r1[b] += 0.008 * (de * d1 - r1[b]); r2[b] += 0.008 * (de * d2 - r2[b])
            }
            var p = 0.5; var w = 0.0
            if (s22 > 1e-7) { // least squares with both shares at least zero
                val det = s11[b] * s22 - s12[b] * s12[b]
                p = r1[b] / (s11[b] + 1e-9)
                if (det > 0.02 * s11[b] * s22 + 1e-15) {
                    val p2 = (r1[b] * s22 - r2[b] * s12[b]) / det; val w2 = (r2[b] * s11[b] - r1[b] * s12[b]) / det
                    if (w2 > 0) { p = p2; w = w2; if (p2 < 0) { p = 0.0; w = r2[b] / s22 } }
                }
            }
            val share = p.coerceIn(0.02, 5.0).toFloat(); val rest = (w.coerceIn(0.0, 5.0) * cube).toFloat()
            for (k in edges[b] until edges[b + 1]) {
                val v = share * sqrt(y2[k]) + rest
                near[k] = max(v * v, 0.6f * near[k])
            }
        }
    }

    private companion object {
        val COS = FloatArray(1024) { cos(2 * PI * it / 1024).toFloat() }
        val EDGES = floatArrayOf(0f, 100f, 200f, 300f, 400f, 510f, 630f, 770f, 920f, 1080f, 1270f, 1480f, 1720f, 2000f, 2320f, 2700f,
            3150f, 3700f, 4400f, 5300f, 6400f, 7700f, 9500f, 12000f, 15500f)
    }
}

/**
 * What the microphone of this phone goes through: table rumble out, the phone's own
 * loudspeaker out, on request the noise of the room down, and a guard against howling.
 *
 * [pushPlayback] belongs to the player's thread, [processCapture] to the recorder's.
 * Both are given blocks of 10 ms. The result is 10 ms late.
 */
class EchoProcessor(private val rateHz: Int = 48000) {
    val block = rateHz / 100
    private val played = Timeline(rateHz * 2)
    private val delay = EchoDelay(rateHz)
    private val filter = EchoCanceller(block, TAIL_BLOCKS)
    private val rest = EchoSuppressor(block, rateHz)
    private val lead = rateHz / 125 // the filter starts 8 ms before the loudest arrival
    private val ref = FloatArray(block); private val mic = FloatArray(block)
    private val x = FloatArray(block); private val echo = FloatArray(block)
    private val micCut = LowCut(rateHz); private val refCut = LowCut(rateHz)
    private var heard = 0L; private var turn = 0
    private var micAt = 0L
    @Volatile private var playedAt = 0L
    @Volatile private var restarted = false // the player had stopped: the counts no longer match
    private var usual = Double.NaN          // samples between "handed to the player" and "heard here"
    private var inAvg = 0f; private var outAvg = 0f
    private var whistle = 0; private var whistleAt = 0L; private var guardAt = 0L; private var guard = 1f

    /** For the screen. */
    class Status(
        /** Something is playing and being taken out of the microphone right now. */
        @JvmField val active: Boolean,
        /** How much quieter the loudspeaker is in what is sent, dB. */
        @JvmField val removedDb: Float,
        /** From the player to the microphone, ms; -1 while unknown. */
        @JvmField val delayMs: Int,
        /** Someone in the room speaks. */
        @JvmField val voice: Boolean,
        /** What the howling guard takes off, dB (0 or less). */
        @JvmField val guardDb: Float,
        /** The part the filter alone removes, dB. */
        @JvmField val filterDb: Float
    )
    @Volatile var status = Status(false, 0f, -1, false, 0f, 0f); private set
    /** Someone in the room speaks, as of the last block. */
    val voice: Boolean get() = rest.voice
    private var removedDb = 0f

    /** Two first-order high-passes at 70 Hz: thumps on the table go, a voice does not notice. */
    private class LowCut(rate: Int) {
        private val a = (1 / (1 + 2 * PI * 70 / rate)).toFloat()
        private var x1 = 0f; private var y1 = 0f; private var y2 = 0f
        fun run(s: ShortArray, o: FloatArray) {
            for (i in o.indices) {
                val x = s[i] / 32768f
                val h = a * (y1 + x - x1); y2 = a * (y2 + h - y1)
                x1 = x; y1 = h; o[i] = y2
            }
        }
        fun clear() { x1 = 0f; y1 = 0f; y2 = 0f }
    }

    fun reset() {
        played.clear(); delay.reset(); filter.reset(); rest.reset(); micCut.clear(); refCut.clear()
        heard = 0; micAt = 0; playedAt = 0; restarted = false; usual = Double.NaN; inAvg = 0f; outAvg = 0f
        whistle = 0; guard = 1f; removedDb = 0f; status = Status(false, 0f, -1, false, 0f, 0f)
    }

    /** The media volume of the phone changed, and the echo with it. */
    fun volumeChanged(db: Float) { pendingDb = db }
    @Volatile private var pendingDb = 0f

    /** Exactly what is handed to the player, in order. */
    fun pushPlayback(frame: ShortArray, nowMs: Long = System.nanoTime() / 1_000_000) {
        refCut.run(frame, ref)
        if (playedAt != 0L && nowMs - playedAt > 250) restarted = true
        playedAt = nowMs
        played.push(ref); delay.played(ref)
    }

    /** One block from the microphone, cleaned in place. */
    fun processCapture(frame: ShortArray, cancel: Boolean = true, quieter: Boolean = false, nowMs: Long = System.nanoTime() / 1_000_000) {
        micCut.run(frame, mic)
        heard += block; delay.heard(mic)
        if (micAt != 0L && nowMs - micAt > 400) restarted = true
        micAt = nowMs
        val on = playedAt != 0L && nowMs - playedAt < 1000
        val sounding = cancel && on
        if (sounding) align()
        if (sounding && delay.known) filter.process(mic, played, heard - delay.offset + lead, x, echo)
        else { System.arraycopy(mic, 0, x, 0, block); echo.fill(0f) }
        rest.process(x, echo, if (sounding && delay.known) filter else null, quieter)
        measure(nowMs, on)
        for (i in 0 until block) frame[i] = (x[i] * guard * 32768f).toInt().coerceIn(-32768, 32767).toShort()
    }

    private fun align() {
        val behind = heard - played.total
        val db = pendingDb
        if (db != 0f) { pendingDb = 0f; filter.scale(Math.pow(10.0, db / 20.0).toFloat()) }
        if (restarted) { // go on with the usual delay until the exact one is found again
            restarted = false; turn = -8
            delay.forget()
        }
        if (++turn == 0 && !usual.isNaN()) delay.assume(behind + usual.toLong())
        if (turn > 0 && turn % (if (delay.sure) 10 else 5) == 0) {
            val fit = filter.gainDb; val moved = delay.update(fit)
            // Two clocks that drift apart: the filter has followed, so only its window moves.
            if (moved != 0L && abs(moved) < rateHz / 50 && fit > 4f) filter.slide(moved.toInt())
        }
        if (delay.sure) {
            val u = (delay.offset - behind).toDouble()
            usual = if (usual.isNaN()) u else usual + 0.02 * (u - usual)
        }
    }

    private fun measure(nowMs: Long, on: Boolean) {
        var i = 0f; var o = 0f
        for (n in 0 until block) { i += mic[n] * mic[n]; o += x[n] * x[n] }
        if (rest.playing && !rest.voice && i > 0.2f * inAvg) { // not in the pauses, where only the room is left
            inAvg += 0.02f * (i - inAvg); outAvg += 0.02f * (o - outAvg)
            removedDb = (10 * log10((inAvg + 1e-9f) / (outAvg + 1e-9f))).coerceIn(0f, 60f)
        } else inAvg *= 0.998f
        // Howling: one loud, pure tone that stays while something plays.
        whistle = if (o > 0.04f * block && rest.purity > 0.7f && on) whistle + 1 else 0
        if (whistle > 0) whistleAt = nowMs
        if (whistle >= 40 && nowMs - guardAt > 400) { guard = max(guard * 0.7f, 0.125f); guardAt = nowMs }
        else if (guard < 1f && nowMs - whistleAt > 1500 && nowMs - guardAt > 400) { guard = min(1f, guard * 1.12f); guardAt = nowMs }
        if (turn % 10 == 0 || !rest.playing) status = Status(
            rest.playing, removedDb, if (usual.isNaN()) -1 else (usual * 1000 / rateHz).toInt(),
            rest.voice, 20 * log10(guard), filter.gainDb)
    }

    private companion object { const val TAIL_BLOCKS = 16 }
}
