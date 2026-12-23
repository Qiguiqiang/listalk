package com.qi.phoneaudiobridge

import java.util.TreeMap

/** Small per-peer queue. A silent playout tick must not invent a sent sequence number. */
class AudioPlayoutQueue {
    private val frames = TreeMap<Int, ByteArray>()
    private var next: Int? = null
    private var primed = false

    @Synchronized fun reset() { frames.clear(); next = null; primed = false }

    @Synchronized fun offer(seq: Int, audio: ByteArray) {
        val cursor = next
        if (cursor == null || seq.toLong() < cursor.toLong() - 200) {
            // Retain existing sender-restart tolerance, without stale frames from the old stream.
            frames.clear()
            next = seq
            primed = false
        }
        if (seq < next!!) return
        frames[seq] = audio
        if (frames.size > 20) { frames.pollFirstEntry(); next = frames.firstKey() }
    }

    @Synchronized fun pop(targetFrames: Int): ByteArray? {
        if (frames.isEmpty()) { primed = false; return null }
        if (!primed) {
            if (frames.size < targetFrames.coerceIn(2, 6)) return null
            next = frames.firstKey()
            primed = true
        }
        val seq = next!!
        // Conceal a missing frame only when a later buffered packet proves a gap.
        next = seq + 1
        return frames.remove(seq)
    }
}
