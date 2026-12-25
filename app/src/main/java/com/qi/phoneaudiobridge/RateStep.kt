package com.qi.phoneaudiobridge

import kotlin.math.PI
import kotlin.math.cos
import kotlin.math.sin

/**
 * Between the rate of the phone's audio hardware (48 kHz) and the rate on the network,
 * which is [factor] times lower on a poor link. One per direction: it remembers the end
 * of the last block, so blocks join without a click. Adds less than 1 ms.
 */
class RateStep(private val factor: Int) {
    private val taps = 24 * factor + 1
    private val h = FloatArray(taps).also {
        val mid = (taps - 1) / 2.0; var sum = 0.0; val w = DoubleArray(taps)
        for (i in 0 until taps) {
            val x = (i - mid) / factor * 0.9; val s = if (x == 0.0) 1.0 else sin(PI * x) / (PI * x)
            w[i] = s * (0.54 - 0.46 * cos(2 * PI * i / (taps - 1))); sum += w[i]
        }
        for (i in 0 until taps) it[i] = (w[i] / sum).toFloat()
    }
    private val past = FloatArray(taps - 1)
    private var line = FloatArray(0)

    private fun join(n: Int, at: (Int) -> Float) {
        if (line.size < past.size + n) line = FloatArray(past.size + n)
        System.arraycopy(past, 0, line, 0, past.size)
        for (i in 0 until n) line[past.size + i] = at(i)
        System.arraycopy(line, n, past, 0, past.size)
    }
    private fun pcm(v: Float) = v.toInt().coerceIn(-32768, 32767).toShort()

    /** Every [factor] samples of [x] become one. */
    fun down(x: ShortArray): ShortArray {
        if (factor == 1) return x
        join(x.size) { x[it].toFloat() }
        return ShortArray(x.size / factor) { n ->
            var s = 0f; val o = n * factor + factor - 1
            for (i in 0 until taps) s += h[i] * line[o + i]
            pcm(s)
        }
    }

    /** Every sample of [x] becomes [factor]. */
    fun up(x: ShortArray): ShortArray {
        if (factor == 1) return x
        join(x.size * factor) { if (it % factor == 0) x[it / factor].toFloat() * factor else 0f }
        return ShortArray(x.size * factor) { n ->
            // only one tap in [factor] meets a sample, the rest meet the zeros between them
            var s = 0f; var i = (past.size - n - past.size % factor).mod(factor)
            while (i < taps) { s += h[i] * line[n + i]; i += factor }
            pcm(s)
        }
    }
}