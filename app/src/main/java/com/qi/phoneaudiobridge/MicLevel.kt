package com.qi.phoneaudiobridge

import kotlin.math.abs
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.tanh

/**
 * Brings the voice to an even level, whether the phone lies next to the keyboard or on
 * the far side of the desk. It comes after the echo removal: before it, a changing gain
 * would look like a changing room. It only moves while someone speaks, so the noise in
 * the pauses is not pulled up, and loud sounds are rounded off instead of clipped.
 */
class MicLevel {
    private var speech = START // how loud the voice has been lately, dBFS
    private var gainDb = 0f
    private var gain = 1f

    fun reset() { speech = START; gainDb = 0f; gain = 1f }

    /** One block of 10 ms, in place. [strong]: also lift someone who speaks quietly or far away. */
    fun apply(x: ShortArray, voice: Boolean, strong: Boolean) {
        var e = 0f
        for (v in x) { val f = v / 32768f; e += f * f }
        val now = 10 * log10(e / x.size + 1e-10f)
        if (voice && now > -58f) speech += (if (now > speech) 0.06f else 0.004f) * (now - speech)
        val want = ((if (strong) -17f else -21f) - speech).coerceIn(-6f, if (strong) 20f else 9f)
        gainDb += (want - gainDb).coerceIn(-0.3f, 0.06f)
        val to = 10f.pow(gainDb / 20)
        val step = (to - gain) / x.size
        for (i in x.indices) {
            gain += step
            val y = x[i] / 32768f * gain; val a = abs(y)
            val z = if (a <= KNEE) y else (KNEE + (1 - KNEE) * tanh((a - KNEE) / (1 - KNEE))) * (if (y < 0) -1 else 1)
            x[i] = (z * 32767f).toInt().toShort()
        }
        gain = to
    }

    private companion object { const val START = -24f; const val KNEE = 0.7f }
}