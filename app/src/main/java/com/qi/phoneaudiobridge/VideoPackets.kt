package com.qi.phoneaudiobridge

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Camera wire layer: VIDEO_DATA fragmentation and reassembly. Pure logic — no Android imports — so the JVM harness
 * (tools/TestVideo.kt) pins the exact byte layout and loss behaviour;
 * VideoPackets.cs mirrors this file semantics-for-semantics.
 *
 * A VIDEO_DATA payload is a 10-byte subheader + up to [MAX_FRAG_DATA]
 * bytes of one picture:
 *
 *   offset 0, 4 B: frameId (per stream, starts at 0, +1 per frame)
 *   offset 4, 2 B: fragIndex (0-based)
 *   offset 6, 2 B: fragCount
 *   offset 8, 1 B: flags — bit0 keyframe, bit1 last frag of the frame
 *   offset 9, 1 B: codec (1 = JPEG, the only one sent; the protocol
 *                  header's audio codec bits are NOT used for video types)
 *
 * The whole datagram (16-byte protocol header included) never exceeds
 * [MAX_DATAGRAM_BYTES], staying clear of path-MTU fragmentation and far
 * inside the existing 4096-byte receive buffer. The frame's capture
 * timestamp rides the protocol header's timestamp field.
 */
object VideoPackets {
    const val MAX_DATAGRAM_BYTES = 1200
    const val SUBHEADER_SIZE = 10
    const val MAX_FRAG_DATA = MAX_DATAGRAM_BYTES - Protocol.HEADER_SIZE - SUBHEADER_SIZE // 1174

    const val FLAG_KEYFRAME = 0x01
    const val FLAG_FRAME_END = 0x02

    /** fragCount sanity bound: 2048 frags x 1174 B ~ 2.4 MB per AU. */
    const val MAX_FRAGS = 2048

    const val CODEC_H264 = 0
    const val CODEC_JPEG = 1

    data class FragHeader(
        val frameId: Int,
        val fragIndex: Int,
        val fragCount: Int,
        val keyframe: Boolean,
        val frameEnd: Boolean,
        val codec: Int
    )

    /** A parsed fragment: subheader + the AU bytes it carries. */
    data class Frag(val header: FragHeader, val data: ByteArray) {
        override fun equals(other: Any?): Boolean =
            other is Frag && header == other.header && data.contentEquals(other.data)
        override fun hashCode(): Int = 31 * header.hashCode() + data.contentHashCode()
    }

    fun packSubheader(
        frameId: Int, fragIndex: Int, fragCount: Int,
        keyframe: Boolean, frameEnd: Boolean, codec: Int = CODEC_H264
    ): ByteArray {
        val out = ByteArray(SUBHEADER_SIZE)
        packSubheaderInto(out, 0, frameId, fragIndex, fragCount, keyframe, frameEnd, codec)
        return out
    }

    fun packSubheaderInto(
        out: ByteArray, offset: Int,
        frameId: Int, fragIndex: Int, fragCount: Int,
        keyframe: Boolean, frameEnd: Boolean, codec: Int = CODEC_H264
    ) {
        val bb = ByteBuffer.wrap(out, offset, SUBHEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        bb.putInt(frameId)
        bb.putShort(fragIndex.toShort())
        bb.putShort(fragCount.toShort())
        var flags = 0
        if (keyframe) flags = flags or FLAG_KEYFRAME
        if (frameEnd) flags = flags or FLAG_FRAME_END
        bb.put(flags.toByte())
        bb.put(codec.toByte())
    }

    fun unpackSubheader(data: ByteArray, offset: Int = 0): FragHeader? {
        if (data.size - offset < SUBHEADER_SIZE) return null
        val bb = ByteBuffer.wrap(data, offset, SUBHEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        val frameId = bb.int
        val fragIndex = bb.short.toInt() and 0xFFFF
        val fragCount = bb.short.toInt() and 0xFFFF
        val flags = bb.get().toInt() and 0xFF
        val codec = bb.get().toInt() and 0xFF
        return FragHeader(
            frameId, fragIndex, fragCount,
            keyframe = flags and FLAG_KEYFRAME != 0,
            frameEnd = flags and FLAG_FRAME_END != 0,
            codec = codec
        )
    }

    /** Parse one VIDEO_DATA payload (after the 16-byte protocol header). */
    fun parseFrag(payload: ByteArray): Frag? {
        val h = unpackSubheader(payload) ?: return null
        return Frag(h, payload.copyOfRange(SUBHEADER_SIZE, payload.size))
    }

    /**
     * Split one access unit into VIDEO_DATA payloads (10-byte subheader
     * + chunk), WITHOUT the 16-byte protocol header — the form a sender
     * that packs its own headers (AudioEngine.sendTo) needs.
     */
    fun splitPayloads(frameId: Int, au: ByteArray, keyframe: Boolean, codec: Int=CODEC_H264, envelopeBytes: Int=0): List<ByteArray> {
        require(envelopeBytes in 0..64); val chunkSize = MAX_FRAG_DATA - envelopeBytes
        require(au.isNotEmpty()) { "cannot packetize an empty access unit" }
        val fragCount = (au.size + chunkSize - 1) / chunkSize
        require(fragCount <= MAX_FRAGS) { "access unit too large: ${au.size} B" }
        return (0 until fragCount).map { i ->
            val off = i * chunkSize
            val len = minOf(chunkSize, au.size - off)
            val payload = ByteArray(SUBHEADER_SIZE + len)
            packSubheaderInto(payload, 0, frameId, i, fragCount, keyframe, i == fragCount - 1, codec)
            System.arraycopy(au, off, payload, SUBHEADER_SIZE, len)
            payload
        }
    }

    /**
     * Split one access unit into full protocol datagrams with consecutive
     * header seqs starting at [firstSeq]; every packet of the frame
     * carries the frame's capture [timestampUs] in the header.
     */
    fun packetize(frameId: Int, au: ByteArray, keyframe: Boolean, timestampUs: Long, firstSeq: Int): List<ByteArray> {
        return splitPayloads(frameId, au, keyframe).mapIndexed { i, payload ->
            Protocol.pack(Protocol.TYPE_VIDEO_DATA, 0, firstSeq + i, timestampUs, payload)
        }
    }
}

/**
 * Puts pictures together again. Each one stands on its own (JPEG), so a complete picture is given out
 * at once, and older ones that still miss a part are given up: a lost packet costs one picture and
 * holds up none. The app itself only sends; this is the PC's half (VideoPackets.cs), kept here so
 * that the tests can run both.
 *
 * Not thread-safe. The clock is injected ([nowMs]) so tests drive time.
 */
class VideoReassembler(
    private val deadlineMs: Long = 200,
    private val maxInFlight: Int = 4,
    private val maxBytes: Int = 2_000_000
) {
    private class Partial(fragCount: Int, val firstSeenMs: Long) {
        val frags = arrayOfNulls<ByteArray>(fragCount)
        var received = 0
        var bytes = 0
    }

    private val partials = java.util.TreeMap<Int, Partial>()
    private var next: Int? = null // the oldest picture that may still come

    /** Pictures that never became complete. */
    var droppedFrames = 0
        private set
    /** The last picture given out or given up; -1 before the first. */
    val done: Int get() = (next ?: 0) - 1
    /** From the first to the last part of the newest complete picture: how fast the way here is. */
    var tookMs = 0L
        private set
    val inFlightFrames: Int get() = partials.size

    fun reset() { partials.clear(); next = null; droppedFrames = 0; tookMs = 0 }

    /** The picture this part completes, or null. */
    fun offer(frameId: Int, fragIndex: Int, fragCount: Int, data: ByteArray, nowMs: Long): ByteArray? {
        expire(nowMs)
        if (fragCount !in 1..VideoPackets.MAX_FRAGS || fragIndex !in 0 until fragCount) return null
        if (frameId < (next ?: frameId.also { next = it })) return null // too late, or here before
        val p = partials.getOrPut(frameId) { Partial(fragCount, nowMs) }
        if (p.frags.size != fragCount || p.frags[fragIndex] != null || p.bytes + data.size > maxBytes) return null
        p.frags[fragIndex] = data
        p.bytes += data.size
        if (++p.received < fragCount) {
            while (partials.size > maxInFlight) giveUp(partials.firstKey())
            return null
        }
        tookMs = nowMs - p.firstSeenMs
        partials.remove(frameId)
        giveUp(frameId - 1)
        next = frameId + 1
        val picture = ByteArray(p.bytes)
        var off = 0
        for (f in p.frags) { f!!.copyInto(picture, off); off += f.size }
        return picture
    }

    /** Give up what is still incomplete after the deadline. */
    fun expire(nowMs: Long) {
        partials.entries.lastOrNull { nowMs - it.value.firstSeenMs > deadlineMs }?.let { giveUp(it.key) }
    }

    private fun giveUp(last: Int) {
        val from = next ?: return
        if (last < from) return
        droppedFrames += last - from + 1
        partials.headMap(last, true).clear()
        next = last + 1
    }
}
