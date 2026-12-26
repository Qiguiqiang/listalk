using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LisTalkCam;

/// <summary>An encrypted session, see PROTOCOL.md "Secure channel". This PC uses the answering
/// side; the calling side is the phone's (SecureChannel.kt) and serves the checks here.</summary>
public sealed class SecureChannel : IDisposable
{
    public const int Kx2Size = 97, Window = 4096;
    private const int Tag = 16;
    private readonly object _lock = new();
    private readonly ECDiffieHellman _keys = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _point;
    private readonly bool _caller;
    private byte[] _commit;
    private byte[] _transcript = [];
    private AesGcm? _send, _receive;
    private ulong _sent, _newest;
    private readonly bool[] _seen = new bool[Window];

    public uint Sid { get; }
    public bool Ready { get; private set; }
    /// <summary>Six digits both screens show; worked out on each side, never sent.</summary>
    public string VerifyCode { get; private set; } = "";
    /// <summary>What the two devices remember of each other; never sent either.</summary>
    public string PairKey { get; private set; } = "";

    private SecureChannel(uint sid, byte[]? commit)
    {
        Sid = sid; _caller = commit is null;
        var q = _keys.ExportParameters(false).Q;
        _point = [4, .. q.X!, .. q.Y!];
        _commit = commit ?? Commit(_nonce, _point);
    }

    public static SecureChannel Call() => new(BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)), null);

    /// <summary>Null when the first packet is malformed.</summary>
    public static SecureChannel? Answer(uint sid, ReadOnlySpan<byte> first) =>
        first.Length == Kx2Size ? new(sid, first[..32].ToArray()) : null;

    public bool SameCaller(ReadOnlySpan<byte> first) => first.Length == Kx2Size && first[..32].SequenceEqual(_commit);

    public byte[] First()
    {
        var padded = new byte[Kx2Size]; _commit.CopyTo(padded, 0);
        return Protocol.Pack(Protocol.TypeKx1, Sid, 0, padded);
    }
    public byte[] Second() => Protocol.Pack(Protocol.TypeKx2, Sid, 0, [.. _nonce, .. _point]);
    public byte[] Third(byte[] packet) => Protocol.Pack(Protocol.TypeKx3, Sid, 0, [.. _nonce, .. _point, .. Seal(packet)]);

    public bool OnSecond(ReadOnlySpan<byte> payload) =>
        payload.Length == Kx2Size && Agree(payload[..32].ToArray(), payload[32..].ToArray());

    /// <summary>The caller's key must be the one it committed to. Repeats are fine: the phone sends
    /// this packet again until it is answered.</summary>
    public bool OnThird(ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> sealedPacket)
    {
        sealedPacket = default;
        if (payload.Length <= Kx2Size) return false;
        var nonce = payload[..32].ToArray(); var point = payload[32..Kx2Size].ToArray();
        if (!CryptographicOperations.FixedTimeEquals(Commit(nonce, point), _commit)) return false;
        sealedPacket = payload[Kx2Size..];
        return Agree(nonce, point);
    }

    private bool Agree(byte[] nonce, byte[] point)
    {
        lock (_lock)
        {
            if (Ready) return true;
            try
            {
                if (point[0] != 4) return false;
                using var theirs = ECDiffieHellman.Create(new ECParameters
                { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
                var sid = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(sid, Sid);
                _transcript = _caller
                    ? SHA256.HashData([.. "LisTalkCam channel 1"u8, .. sid, .. _commit, .. nonce, .. point, .. _nonce, .. _point])
                    : SHA256.HashData([.. "LisTalkCam channel 1"u8, .. sid, .. _commit, .. _nonce, .. _point, .. nonce, .. point]);
                var root = HMACSHA256.HashData(_transcript, _keys.DeriveRawSecretAgreement(theirs.PublicKey));
                byte[] Derive(string label) => HMACSHA256.HashData(root, (byte[])[.. Encoding.ASCII.GetBytes(label), 1]);
                byte[] up = Derive("phone to pc"), down = Derive("pc to phone");
                _send = new AesGcm(_caller ? up : down, Tag);
                _receive = new AesGcm(_caller ? down : up, Tag);
                PairKey = Convert.ToHexString(Derive("pair key")).ToLowerInvariant();
                VerifyCode = (BinaryPrimitives.ReadUInt64BigEndian(Derive("verify code")) % 900000 + 100000).ToString();
                return Ready = true;
            }
            catch (CryptographicException) { return false; }
        }
    }

    public byte[] Seal(byte[] packet)
    {
        lock (_lock)
        {
            var datagram = new byte[Protocol.HeaderSize + packet.Length + Tag];
            Protocol.Pack(Protocol.TypeSealed, Sid, ++_sent).CopyTo(datagram, 0);
            Span<byte> iv = stackalloc byte[12]; iv.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(iv[4..], _sent);
            _send!.Encrypt(iv, packet, datagram.AsSpan(Protocol.HeaderSize, packet.Length),
                datagram.AsSpan(Protocol.HeaderSize + packet.Length), datagram.AsSpan(0, Protocol.HeaderSize));
            return datagram;
        }
    }

    /// <summary>The packet inside, or null when it is forged, damaged or was here before.
    /// <paramref name="latest"/>: nothing sent later has arrived yet.</summary>
    public byte[]? Open(ReadOnlySpan<byte> datagram, out bool latest)
    {
        latest = false;
        lock (_lock)
        {
            if (!Ready || datagram.Length < Protocol.HeaderSize + Tag) return null;
            ulong count = BinaryPrimitives.ReadUInt64BigEndian(datagram[8..]);
            if (count == 0 || count + Window <= _newest) return null;
            int slot = (int)(count % Window);
            if (count <= _newest && _seen[slot]) return null;
            Span<byte> iv = stackalloc byte[12]; iv.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(iv[4..], count);
            var packet = new byte[datagram.Length - Protocol.HeaderSize - Tag];
            try { _receive!.Decrypt(iv, datagram.Slice(Protocol.HeaderSize, packet.Length), datagram[^Tag..], packet, datagram[..Protocol.HeaderSize]); }
            catch (CryptographicException) { return null; }
            if (count > _newest)
            {
                if (count - _newest >= Window) Array.Clear(_seen);
                else for (ulong c = _newest + 1; c < count; c++) _seen[c % Window] = false;
                _newest = count; latest = true;
            }
            _seen[slot] = true;
            return packet;
        }
    }

    /// <summary>Shows knowledge of a key in this very session; worthless in any other.</summary>
    public string Prove(string key, string side) => Convert.ToHexString(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(key), (byte[])[.. Encoding.ASCII.GetBytes($"LisTalkCam {side} "), .. _transcript])).ToLowerInvariant();

    public bool Proven(string key, string side, string given) => Ready && key.Length != 0 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Prove(key, side)), Encoding.UTF8.GetBytes(given));

    private static byte[] Commit(byte[] nonce, byte[] point) => SHA256.HashData([.. "LisTalkCam commit"u8, .. nonce, .. point]);

    public void Dispose() { lock (_lock) { Ready = false; _send?.Dispose(); _receive?.Dispose(); _keys.Dispose(); } }
}
