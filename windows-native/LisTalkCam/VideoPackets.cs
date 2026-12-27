using System.Buffers.Binary;

namespace LisTalkCam;

/// <summary>
/// Camera wire layer — the exact mirror of the
/// Kotlin VideoPackets.kt / VideoReassembler, which the JVM harness
/// (tools/TestVideo.kt) pins; this side is pinned to the same golden
/// subheader bytes and behaviour by the SmokeTest video stage.
///
/// A VIDEO_DATA payload is a 10-byte subheader + up to MaxFragData bytes
/// of one picture:
///   offset 0, 4 B: frameId (per stream, starts at 0, +1 per frame)
///   offset 4, 2 B: fragIndex (0-based)
///   offset 6, 2 B: fragCount
///   offset 8, 1 B: flags — bit0 keyframe, bit1 last frag of the frame
///   offset 9, 1 B: codec (1 = JPEG, the only one sent; the header's
///                  audio codec bits are NOT used for video types)
/// The whole datagram (16-byte header included) never exceeds
/// MaxDatagramBytes. The frame's capture timestamp rides the protocol
/// header's timestamp field.
/// </summary>
public static class VideoPackets
{
    public const int MaxDatagramBytes = 1200;
    public const int SubheaderSize = 10;
    public const int MaxFragData = MaxDatagramBytes - Protocol.HeaderSize - SubheaderSize; // 1174

    public const int FlagKeyframe = 0x01;
    public const int FlagFrameEnd = 0x02;

    /// <summary>fragCount sanity bound: 2048 frags x 1174 B ~ 2.4 MB per AU.</summary>
    public const int MaxFrags = 2048;

    public const int CodecH264 = 0;

    public readonly record struct FragHeader(
        int FrameId, int FragIndex, int FragCount, bool Keyframe, bool FrameEnd, int Codec);

    public static byte[] PackSubheader(int frameId, int fragIndex, int fragCount,
        bool keyframe, bool frameEnd, int codec = CodecH264)
    {
        var buf = new byte[SubheaderSize];
        PackSubheaderInto(buf, 0, frameId, fragIndex, fragCount, keyframe, frameEnd, codec);
        return buf;
    }

    public static void PackSubheaderInto(Span<byte> dst, int offset, int frameId, int fragIndex,
        int fragCount, bool keyframe, bool frameEnd, int codec = CodecH264)
    {
        BinaryPrimitives.WriteInt32BigEndian(dst.Slice(offset), frameId);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(offset + 4), (ushort)fragIndex);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(offset + 6), (ushort)fragCount);
        int flags = (keyframe ? FlagKeyframe : 0) | (frameEnd ? FlagFrameEnd : 0);
        dst[offset + 8] = (byte)flags;
        dst[offset + 9] = (byte)codec;
    }

    public static bool TryUnpackSubheader(ReadOnlySpan<byte> data, int offset, out FragHeader header)
    {
        header = default;
        if (data.Length - offset < SubheaderSize) return false;
        int flags = data[offset + 8];
        header = new FragHeader(
            BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset)),
            BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 4)),
            BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 6)),
            (flags & FlagKeyframe) != 0,
            (flags & FlagFrameEnd) != 0,
            data[offset + 9]);
        return true;
    }

    /// <summary>Parse one VIDEO_DATA payload (after the 16-byte protocol header).</summary>
    public static bool TryParseFrag(ReadOnlySpan<byte> payload, out FragHeader header, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (!TryUnpackSubheader(payload, 0, out header)) return false;
        data = payload.Slice(SubheaderSize).ToArray();
        return true;
    }

    /// <summary>
    /// Split one access unit into full protocol datagrams with consecutive
    /// header seqs starting at firstSeq; every packet of the frame carries
    /// the frame's capture timestampUs in the header.
    /// </summary>
    public static List<byte[]> Packetize(int frameId, byte[] au, bool keyframe, ulong timestampUs, uint firstSeq)
    {
        if (au.Length == 0) throw new ArgumentException("cannot packetize an empty access unit");
        int fragCount = (au.Length + MaxFragData - 1) / MaxFragData;
        if (fragCount > MaxFrags) throw new ArgumentException($"access unit too large: {au.Length} B");
        var outp = new List<byte[]>(fragCount);
        for (int i = 0; i < fragCount; i++)
        {
            int off = i * MaxFragData;
            int len = Math.Min(MaxFragData, au.Length - off);
            var payload = new byte[SubheaderSize + len];
            PackSubheaderInto(payload, 0, frameId, i, fragCount, keyframe, i == fragCount - 1);
            Array.Copy(au, off, payload, SubheaderSize, len);
            // Protocol.Pack writes MakeFlags(codec, rate) into the header flags
            // byte; for video types those audio bits are unused — Pack with the
            // defaults writes 0, which is exactly the video convention.
            outp.Add(Protocol.Pack(Protocol.TypeVideoData, firstSeq + (uint)i, timestampUs, payload));
        }
        return outp;
    }
}

/// <summary>
/// Puts pictures together again. Each one stands on its own (JPEG), so a complete picture is given out
/// at once, and older ones that still miss a part are given up: a lost packet costs one picture and
/// holds up none. The Kotlin twin in VideoPackets.kt is what the tests measure over simulated networks.
/// Not thread-safe: it belongs to the video thread. The clock is injected (monotonic milliseconds).
/// </summary>
public sealed class VideoReassembler(long deadlineMs = 200, int maxInFlight = 4, int maxBytes = 2_000_000)
{
    private sealed class Partial(int fragCount, long firstSeenMs)
    {
        public readonly long FirstSeenMs = firstSeenMs;
        public readonly byte[]?[] Frags = new byte[]?[fragCount];
        public int Received, Bytes;
    }

    private readonly SortedDictionary<int, Partial> _partials = new();
    private int? _next; // the oldest picture that may still come

    /// <summary>Pictures that never became complete.</summary>
    public int DroppedFrames { get; private set; }
    /// <summary>The last picture given out or given up; -1 before the first.</summary>
    public int Done => (_next ?? 0) - 1;
    /// <summary>From the first to the last part of the newest complete picture: how fast the way here is.</summary>
    public long TookMs { get; private set; }
    public int InFlightFrames => _partials.Count;

    public void Reset() { _partials.Clear(); _next = null; DroppedFrames = 0; TookMs = 0; }

    /// <returns>The picture this part completes, or null.</returns>
    public byte[]? Offer(int frameId, int fragIndex, int fragCount, byte[] data, long nowMs)
    {
        Expire(nowMs);
        if (fragCount is < 1 or > VideoPackets.MaxFrags || fragIndex < 0 || fragIndex >= fragCount) return null;
        if (frameId < (_next ??= frameId)) return null; // too late, or here before
        if (!_partials.TryGetValue(frameId, out var p)) _partials[frameId] = p = new Partial(fragCount, nowMs);
        if (p.Frags.Length != fragCount || p.Frags[fragIndex] is not null || p.Bytes + data.Length > maxBytes) return null;
        p.Frags[fragIndex] = data;
        p.Bytes += data.Length;
        if (++p.Received < fragCount)
        {
            while (_partials.Count > maxInFlight) GiveUp(_partials.Keys.First());
            return null;
        }
        TookMs = nowMs - p.FirstSeenMs;
        _partials.Remove(frameId);
        GiveUp(frameId - 1);
        _next = frameId + 1;
        var picture = new byte[p.Bytes];
        int off = 0;
        foreach (var f in p.Frags) { f!.CopyTo(picture, off); off += f.Length; }
        return picture;
    }

    /// <summary>Give up what is still incomplete after the deadline.</summary>
    public void Expire(long nowMs)
    {
        int? late = null;
        foreach (var (id, p) in _partials) if (nowMs - p.FirstSeenMs > deadlineMs) late = id;
        if (late is { } last) GiveUp(last);
    }

    private void GiveUp(int last)
    {
        if (_next is not { } from || last < from) return;
        DroppedFrames += last - from + 1;
        foreach (int id in _partials.Keys.TakeWhile(k => k <= last).ToList()) _partials.Remove(id);
        _next = last + 1;
    }
}
