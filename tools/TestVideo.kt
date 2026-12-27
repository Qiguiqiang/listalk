import com.qi.phoneaudiobridge.Protocol
import com.qi.phoneaudiobridge.VideoPackets
import com.qi.phoneaudiobridge.VideoReassembler

/**
 * JVM tests for the camera wire layer: packet types
 * 12–15, the 10-byte VIDEO_DATA fragmentation subheader, packetize /
 * depacketize round-trip, and what the reassembler does with lost, late
 * and repeated parts. tools/camera-check feeds the C# twin
 * (VideoPackets.cs) with parts made here; the type numbers are pinned
 * across Kotlin / PC Python / C# by tools/check_protocol.py.
 */
fun main() {
    var checks = 0
    fun expect(cond: Boolean, label: String) {
        checks++
        check(cond) { "FAILED: $label" }
        println("VIDEO ok: $label")
    }

    // ---- packet type allocation (plan §B.2) ----
    expect(Protocol.TYPE_VIDEO_CONFIG == 12, "TYPE_VIDEO_CONFIG == 12")
    expect(Protocol.TYPE_VIDEO_DATA == 13, "TYPE_VIDEO_DATA == 13")
    expect(Protocol.TYPE_VIDEO_CTRL == 14, "TYPE_VIDEO_CTRL == 14")
    expect(Protocol.TYPE_VIDEO_KEYFRAME_REQ == 15, "TYPE_VIDEO_KEYFRAME_REQ == 15")
    val allTypes = listOf(
        Protocol.TYPE_AUDIO, Protocol.TYPE_DISCOVER, Protocol.TYPE_DISCOVER_RESP,
        Protocol.TYPE_HELLO, Protocol.TYPE_HELLO_ACK, Protocol.TYPE_PING, Protocol.TYPE_PONG,
        Protocol.TYPE_RATE_REQ, Protocol.TYPE_RATE_ACK, Protocol.TYPE_BYE,
        Protocol.TYPE_SET_VOLUME, Protocol.TYPE_BEACON,
        Protocol.TYPE_VIDEO_CONFIG, Protocol.TYPE_VIDEO_DATA,
        Protocol.TYPE_VIDEO_CTRL, Protocol.TYPE_VIDEO_KEYFRAME_REQ
    )
    expect(allTypes.distinct().size == allTypes.size, "all 16 packet type constants are distinct")
    expect(Protocol.PROTO_VERSION == 3, "PROTO_VERSION 3 (encrypted; video still negotiates via caps)")

    // ---- size budget (plan §B.2: datagram total <= 1200 B) ----
    expect(VideoPackets.MAX_DATAGRAM_BYTES == 1200, "MAX_DATAGRAM_BYTES == 1200")
    expect(VideoPackets.SUBHEADER_SIZE == 10, "SUBHEADER_SIZE == 10")
    expect(VideoPackets.MAX_FRAG_DATA == 1200 - 16 - 10, "MAX_FRAG_DATA == 1174 (1200 - header - subheader)")

    // ---- subheader golden bytes (C# mirror must produce identical bytes) ----
    val golden = VideoPackets.packSubheader(
        frameId = 0x01020304, fragIndex = 5, fragCount = 9,
        keyframe = true, frameEnd = true, codec = 0
    )
    expect(
        golden.contentEquals(byteArrayOf(0x01, 0x02, 0x03, 0x04, 0x00, 0x05, 0x00, 0x09, 0x03, 0x00)),
        "subheader golden bytes: frameId|fragIndex|fragCount|flags(key|end)=0x03|codec=0"
    )
    val gh = VideoPackets.unpackSubheader(golden)!!
    expect(
        gh.frameId == 0x01020304 && gh.fragIndex == 5 && gh.fragCount == 9 && gh.keyframe && gh.frameEnd && gh.codec == 0,
        "subheader round-trip"
    )
    expect(VideoPackets.unpackSubheader(ByteArray(9)) == null, "subheader shorter than 10 B rejected")
    val pflags = VideoPackets.packSubheader(7, 0, 1, keyframe = false, frameEnd = true, codec = 0)
    expect(pflags[8].toInt() == 0x02, "P-frame last frag: flags == 0x02 (end only)")

    // ---- packetize: sizes, headers, seq continuity ----
    fun au(size: Int, seed: Int) = ByteArray(size) { ((it * 31 + seed) and 0xFF).toByte() }
    val big = au(5000, 7)
    val pkts = VideoPackets.packetize(frameId = 42, au = big, keyframe = true, timestampUs = 987654321L, firstSeq = 1000)
    expect(pkts.size == 5, "5000 B AU -> 5 frags (4x1174 + 304)")
    expect(pkts.all { it.size <= 1200 }, "every datagram <= 1200 B total")
    expect(pkts.map { it.size }.sum() == 5000 + 5 * (16 + 10), "datagram bytes = AU + 5x(header+subheader)")
    var seqOk = true
    var hdrOk = true
    pkts.forEachIndexed { i, pkt ->
        val h = Protocol.unpack(pkt, pkt.size)!!
        if (h.type != Protocol.TYPE_VIDEO_DATA || h.seq != 1000 + i || h.timestampUs != 987654321L) seqOk = false
        val fh = VideoPackets.unpackSubheader(pkt, Protocol.HEADER_SIZE)!!
        if (fh.frameId != 42 || fh.fragIndex != i || fh.fragCount != 5 || !fh.keyframe) hdrOk = false
        if (fh.frameEnd != (i == 4)) hdrOk = false
    }
    expect(seqOk, "VIDEO_DATA headers: type 13, seq consecutive from firstSeq, capture ts preserved")
    expect(hdrOk, "frag subheaders: frameId/fragIndex/fragCount/keyframe/end flags correct")

    val small = au(100, 3)
    val one = VideoPackets.packetize(frameId = 1, au = small, keyframe = false, timestampUs = 5L, firstSeq = 0)
    expect(one.size == 1 && one[0].size == 16 + 10 + 100, "100 B AU -> single 126 B datagram")

    val threw = try {
        VideoPackets.packetize(1, ByteArray(0), false, 0L, 0); false
    } catch (_: IllegalArgumentException) { true }
    expect(threw, "empty AU rejected by packetize")

    // ---- reassembler helpers ----
    fun fragsOf(frameId: Int, data: ByteArray, keyframe: Boolean): List<VideoPackets.Frag> {
        val ps = VideoPackets.packetize(frameId, data, keyframe, 0L, 0)
        return ps.map { p ->
            val fh = VideoPackets.unpackSubheader(p, Protocol.HEADER_SIZE)!!
            VideoPackets.Frag(fh, p.copyOfRange(Protocol.HEADER_SIZE + 10, p.size))
        }
    }
    fun feed(r: VideoReassembler, f: VideoPackets.Frag, nowMs: Long): ByteArray? =
        r.offer(f.header.frameId, f.header.fragIndex, f.header.fragCount, f.data, nowMs)

    run {
        val r = VideoReassembler()
        val out = fragsOf(10, big, keyframe = true).mapIndexed { i, f -> feed(r, f, 1000L + i) }
        expect(out.dropLast(1).all { it == null } && out.last().contentEquals(big), "a picture comes out with its last part, byte for byte")
        expect(r.done == 10 && r.droppedFrames == 0 && r.tookMs == 4L, "and how long it took is known")
    }
    run {
        val r = VideoReassembler()
        val fs = fragsOf(3, big, keyframe = false)
        val out = listOf(fs[2], fs[0], fs[4], fs[0], fs[1], fs[3]).mapNotNull { feed(r, it, 2000L) }
        expect(out.size == 1 && out[0].contentEquals(big), "parts in any order, one of them twice")
        expect(fs.all { feed(r, it, 2001L) == null } && r.done == 3, "the whole picture again changes nothing")
    }
    // Every picture is a JPEG of its own: none waits for another.
    run {
        val r = VideoReassembler()
        val a = au(2500, 33); val b = au(300, 44)
        val fa = fragsOf(30, a, keyframe = true); val fb = fragsOf(31, b, keyframe = false)
        feed(r, fa[0], 4000L); feed(r, fa[2], 4000L) // one part is lost
        expect(feed(r, fb[0], 4001L).contentEquals(b) && r.droppedFrames == 1 && r.done == 31, "a complete picture does not wait for an incomplete older one")
        expect(feed(r, fa[1], 4002L) == null && r.done == 31, "and that one does not turn up afterwards")
        expect(feed(r, fragsOf(34, b, keyframe = false)[0], 4100L).contentEquals(b) && r.droppedFrames == 3, "two that never arrived at all count as lost")
    }
    run {
        val r = VideoReassembler()
        val fa = fragsOf(0, au(2500, 5), keyframe = true)
        feed(r, fa[0], 5000L)
        r.expire(5200L); expect(r.droppedFrames == 0 && r.done == -1, "nothing newer: an incomplete picture has 200 ms")
        r.expire(5201L); expect(r.droppedFrames == 1 && r.done == 0 && r.inFlightFrames == 0, "and is given up then")
        expect(feed(r, fa[1], 5202L) == null && r.inFlightFrames == 0, "its late parts are not kept")
    }
    run {
        val r = VideoReassembler()
        val a = au(2500, 66)
        val fa = fragsOf(50, a, keyframe = true)
        feed(r, fa[0], 6000L)
        expect(r.offer(50, 1, 99, ByteArray(100), 6001L) == null, "a part that does not fit the picture is ignored")
        feed(r, fa[1], 6002L)
        expect(feed(r, fa[2], 6003L).contentEquals(a), "and the picture still becomes complete")
        expect(r.offer(60, 0, 60000, ByteArray(10), 7000L) == null && r.inFlightFrames == 0, "an absurd number of parts is refused")
    }
    run {
        val r = VideoReassembler(maxInFlight = 2)
        val a = au(2500, 77)
        val f = (70..72).map { fragsOf(it, a, keyframe = true) }
        f.forEachIndexed { i, one -> feed(r, one[0], 8000L + i) }
        expect(r.droppedFrames == 1 && r.inFlightFrames == 2, "no more than a few incomplete pictures are kept")
        feed(r, f[1][1], 8003L)
        expect(feed(r, f[1][2], 8004L).contentEquals(a) && feed(r, f[2][1], 8005L) == null && feed(r, f[2][2], 8006L).contentEquals(a), "the newer ones still come out")
    }

    println("VIDEO ALL OK ($checks checks)")
}
