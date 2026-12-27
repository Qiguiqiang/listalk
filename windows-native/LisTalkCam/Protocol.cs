using System.Buffers.Binary;

namespace LisTalkCam;

/// <summary>
/// Wire protocol — exact port of PROTOCOL.md / pc/phone_audio_pc.py / Android Protocol.kt.
/// 16-byte big-endian header: magic 0x5041, type, flags, seq (u32), timestamp_us (u64).
/// flags: bits0-1 codec, bits2-4 sample-rate code.
/// </summary>
public static class Protocol
{
    public const int Port = 47731;
    /// <summary>One release carries one version on both ends: the VERSION file, by way of the assembly.</summary>
    public static readonly string AppVersion = typeof(Protocol).Assembly.GetName().Version!.ToString(3);
    /// <summary>Both ends fit together when these two numbers agree; the third one only counts fixes.</summary>
    public static bool SameLine(string a, string b) =>
        Version.TryParse(a, out var x) && Version.TryParse(b, out var y) && x.Major == y.Major && x.Minor == y.Minor;
    /// <summary>3: everything but finding each other is encrypted (SecureChannel).</summary>
    public const int ProtoVersion = 3;
    public const ushort Magic = 0x5041;
    public const int HeaderSize = 16;

    public const byte TypeAudio = 0;
    public const byte TypeDiscover = 1;
    public const byte TypeDiscoverResp = 2;
    public const byte TypeHello = 3;
    public const byte TypeHelloAck = 4;
    public const byte TypePing = 5;
    public const byte TypePong = 6;
    public const byte TypeRateReq = 7;
    public const byte TypeRateAck = 8;
    public const byte TypeBye = 9;
    /// <summary>PC → phone remote volume: JSON {"speakerVolume":0.0..1.0} sets this PC's
    /// per-device speaker gain on the phone (the value its device-card slider edits).</summary>
    public const byte TypeSetVolume = 10;
    public const byte TypeBeacon = 11;

    // ---- camera: same port, same header, agreed on by "caps" in HELLO / HELLO_ACK ----
    /// <summary>Phone → PC, JSON {request,streamId,codec,width,height,fps,rotation,mirrored,lensFacing}; sent x3.</summary>
    public const byte TypeVideoConfig = 12;
    /// <summary>Phone → PC, binary: request ID, 10-byte fragment header, part of a JPEG (see VideoPackets).</summary>
    public const byte TypeVideoData = 13;
    /// <summary>Both ways, JSON {action,request,…}: PC "request" / "stop", phone "offer" / "state".</summary>
    public const byte TypeVideoCtrl = 14;
    /// <summary>Not used: it asked a video codec for a whole picture, and every JPEG is one.</summary>
    public const byte TypeVideoKeyframeReq = 15;
    // The three packets that open an encrypted session, and the envelope of everything after them.
    public const byte TypeKx1 = 16, TypeKx2 = 17, TypeKx3 = 18, TypeSealed = 19;
    /// <summary>JPEG frames, opened only by a tap on the phone.</summary>
    public const string CapCamera = "camera-consent-jpeg1";
    /// <summary>PC only: it answers VIDEO_CTRL {action:"offer"}, so sharing can start on the phone.</summary>
    public const string CapCameraOffer = "camera-offer1";
    /// <summary>PC only: it tells the phone which pictures have arrived (VIDEO_CTRL {action:"got"}).</summary>
    public const string CapCameraGot = "camera-got1";

    public const int CodecPcm16 = 0;
    public const int Rate48k = 0;
    public const int Rate24k = 1;
    public const int Rate16k = 2;

    public static int RateHz(int code) => code switch { Rate24k => 24000, Rate16k => 16000, _ => 48000 };
    public static int RateCodeForHz(int hz) => hz switch { 24000 => Rate24k, 16000 => Rate16k, _ => Rate48k };
    public static int FrameSamples(int code) => RateHz(code) / 100; // 10 ms
    public static int FrameBytes(int code) => FrameSamples(code) * 2;

    /// <summary>The single volume mapping every surface converts through: PC UI sliders
    /// speak percent (0–100), the phone's per-device gain is 0–1. Mirrors Android
    /// Protocol.kt gainForPercent/percentForGain exactly (AwayFromZero == Kotlin
    /// roundToInt for the non-negative range); pinned by tools/TestVolume.kt.</summary>
    public static double GainForPercent(int percent) => Math.Clamp(percent, 0, 100) / 100.0;
    public static int PercentForGain(double gain) =>
        (int)Math.Round(Math.Clamp(gain, 0.0, 1.0) * 100.0, MidpointRounding.AwayFromZero);
    public static byte MakeFlags(int codec, int rateCode) => (byte)((codec & 0x03) | ((rateCode & 0x07) << 2));

    public static long NowUs() => Environment.TickCount64 * 1000L; // monotonic-ish; Stopwatch-based below is authoritative
    private static readonly System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew();
    public static long MonotonicUs() => Sw.ElapsedTicks * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;

    public readonly record struct Header(byte Type, byte Flags, uint Seq, ulong TimestampUs)
    {
        public int Codec => Flags & 0x03;
        public int RateCode => (Flags >> 2) & 0x07;
    }

    public static byte[] Pack(byte type, uint seq = 0, ulong ts = 0, ReadOnlySpan<byte> payload = default, int codec = CodecPcm16, int rateCode = Rate48k)
    {
        var buf = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0), Magic);
        buf[2] = type;
        buf[3] = MakeFlags(codec, rateCode);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8), ts);
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> data, out Header header, out ReadOnlySpan<byte> payload)
    {
        header = default; payload = default;
        if (data.Length < HeaderSize) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(data) != Magic) return false;
        header = new Header(
            data[2], data[3],
            BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4)),
            BinaryPrimitives.ReadUInt64BigEndian(data.Slice(8)));
        payload = data.Slice(HeaderSize);
        return true;
    }
}
