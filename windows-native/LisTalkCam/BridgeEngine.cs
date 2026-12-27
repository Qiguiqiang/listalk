using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LisTalkCam;

/// <summary>One phone camera stream's parameters, from VIDEO_CONFIG.
/// CsdBytes is the Annex-B SPS+PPS stream the decoder must see first;
/// Rotation/Mirrored/LensFacing describe the raw frames (the phone
/// bakes no transform in) — the stage-2 virtual camera applies them;
/// the stage-1 preview shows the frames as sent.</summary>
public sealed record VideoStreamConfig(
    int Width, int Height, int Fps, int Rotation, bool Mirrored, string LensFacing, byte[]? CsdBytes);

public sealed class NearbyDevice
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Os { get; set; } = "";
    public string Ip { get; set; } = "";
    public DateTime LastSeenUtc { get; set; } = DateTime.MinValue;
    public HashSet<string> Transports { get; } = new();
    public bool Paired { get; set; }
    // Presence window ~7 s, aligned with the phone (hardening §5.9, F16).
    public bool Online => (DateTime.UtcNow - LastSeenUtc).TotalSeconds <= 7;
    public string Key => !string.IsNullOrEmpty(DeviceId) ? DeviceId : Ip;
}

/// <summary>
/// UDP bridge engine — a faithful C# port of pc/phone_audio_pc.py Bridge:
/// beacon 1/s, DISCOVER→DISCOVER_RESP, HELLO auth (pair code / QR secret / TOFU 120 s /
/// already-paired), PING/PONG 1 s, adaptive rate, 5 s link-death, jitter buffer feed.
/// Extensions for the v2 PC-first flow (wire-compatible; one additive packet type,
/// TYPE_SET_VOLUME, added by the volume-stream fix — old phones ignore unknown types):
///  - nearby-device registry fed by UDP DISCOVER/HELLO and by mDNS (deduped by deviceId);
///  - scoped pair/connect windows opened when the user taps a phone in 「添加手机」.
/// </summary>
public sealed partial class BridgeEngine
{
    public readonly AppConfig Config;
    public readonly AppSettings Settings;
    public readonly LinkStats Stats = new();
    public readonly JitterBuffer Jb = new();
    /// <summary>Defect 5b runtime net: own-voice return detection on the speaker path.</summary>
    public readonly LoopDetector Loop = new();
    public bool LoopDetected => Loop.LoopDetected;

    public bool Running { get; private set; }
    public bool Connected { get; private set; }
    public bool Paused => Settings.Paused;
    public string PeerName { get; private set; } = "?";
    public string PeerDeviceId { get; private set; } = "";
    public IPEndPoint? Peer { get; private set; }
    public int RateCode { get; private set; } = Protocol.Rate48k;
    public DateTime StartedAtUtc { get; private set; }
    public string LastVerifyCode { get; private set; } = "";
    public string LastPairPhone { get; private set; } = "";
    public DateTime LastPairUtc { get; private set; }
    public string LastEvent { get; private set; } = "";
    /// <summary>Version fields parsed from the phone's HELLO (unified-versioning rule).</summary>
    public string PhoneAppVersion { get; private set; } = "";
    public int PhoneProtoVersion { get; private set; } = -1; // -1 = not reported
    /// <summary>The phone's per-device speaker gain for THIS PC (0..1), reported in
    /// HELLO — the value its device-card slider holds. The PC's 手机音量 slider
    /// initializes from this (single source of truth), never from a local guess.
    /// -1 = not reported yet (unpaired HELLO, or a pre-fix phone).</summary>
    public double PhoneSpeakerVolume { get; private set; } = -1;
    /// <summary>The connected phone is of another protocol or another x.y line than this PC. Sound
    /// still works; the window has to say so and name the end to update.</summary>
    public bool VersionMismatch => Connected &&
        (PhoneProtoVersion != Protocol.ProtoVersion || !Protocol.SameLine(PhoneAppVersion, Protocol.AppVersion));

    // ---- camera relay (wave 4) ----
    /// <summary>True when the connected phone advertised caps ["video1"] in HELLO.</summary>
    public bool PhoneVideoCapable { get; private set; }
    /// <summary>The phone reported (VIDEO_CTRL state) or implied (VIDEO_CONFIG) an active camera stream.</summary>
    public bool VideoStreaming { get; private set; }
    /// <summary>Latest VIDEO_CONFIG from the phone (null until the first stream starts).</summary>
    public VideoStreamConfig? CurrentVideoConfig { get; private set; }
    /// <summary>Passes the picture on to other apps. Assigned by MainWindow;
    /// null in checks, where the picture stays inside this process.</summary>
    public DesktopCamera? DesktopCamera { get; set; }
    public long VideoPacketsReceived => Interlocked.Read(ref _videoPacketsReceived);
    public long VideoAccessUnits { get; private set; }
    public long VideoFramesDropped { get; private set; }
    public long VideoFramesDecoded { get; private set; }
    /// <summary>Raised (on the decoder thread) when a new preview frame is available.</summary>
    public event Action? VideoFrameArrived;

    private long _videoPacketsReceived;
    private readonly object _frameLock = new();
    private byte[]? _latestFrame;
    private int _latestFrameW, _latestFrameH;
    private long _latestFrameIndex = -1;
    private long _videoFrameSeq;

    public event Action? StateChanged;
    public event Action<string>? Log;
    public event Action<int>? RateChanged; // new rate code

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private uint _txSeq, _pingSeq;
    private DateTime _lastRxUtc = DateTime.MinValue;
    private int _pendingRate = -1;
    private DateTime _pendingSinceUtc;
    private int _goodWindows;
    private readonly object _nearbyLock = new();
    private readonly Dictionary<string, NearbyDevice> _nearby = new(); // key = deviceId or ip
    private readonly Dictionary<string, DateTime> _pairWindows = new();    // deviceId -> expiry (PC-tap pairing)
    private readonly Dictionary<string, DateTime> _connectWindows = new(); // deviceId -> expiry (PC-tap connect)
    private readonly object _winLock = new();

    // ---- cross-subnet sweep (v2.2.3, FB-6) ----
    // Broadcast/mDNS cannot cross the routers between Gray's routed subnets
    // (192.168.23/88/99.0/24). The sweep unicasts the SAME beacon payload to every
    // host of the candidate /24s computed by SubnetSweep.cs (local
    // interfaces + paired phones' learned last-IP subnets + user extras);
    // a phone treats a unicast beacon exactly like a broadcast one
    // (presence), and answers with its own discovery/HELLO. Pure logic and
    // bounds live in SubnetSweep.cs / SweepPlan (mirror of the Android
    // SubnetSweep.kt, JVM-proven by tools/TestSweep.kt).
    private readonly SweepPlan _sweep = new();
    private string _sweepSig = "";
    private DateTime _sweepCycleDoneUtc = DateTime.MinValue;
    private DateTime _lastPairSaveUtc = DateTime.MinValue;
    /// <summary>Set by the UI: true while the window is up on the
    /// Device/Discover page. Since the hardening this is only a
    /// FULL-RATE hint: the sweep no longer stops when it is false —
    /// in the background (tray) it keeps running at a reduced rate
    /// whenever a paired phone is unconnected (§5.5, F10).</summary>
    public volatile bool DiscoveryActive;
    private const int SweepBatchPerTick = 10;   // per 250 ms tick ≈ 40 probes/s (foreground)
    private const int SweepBatchPerTickBg = 4;  // background ≈ 16 probes/s
    private const double SweepCyclePauseSec = 5.0;
    private const double SweepCyclePauseBgSec = 60.0;

    // ---- discovery hardening: diagnostics, firewall, paired poke ----
    /// <summary>Per-channel discovery counters (§5.4).</summary>
    public readonly DiscoveryDiag.Counters Diag = new();
    /// <summary>Firewall self-check + one-click elevated repair (§5.3).
    /// The check runs once at engine start; the UI reads the state and
    /// calls Firewall.RepairAsync() from the diagnostics repair entry.</summary>
    public readonly FirewallGuard Firewall = new();
    private long _startedMs;
    private long _lastPairedPokeMs;
    private DiscoveryDiag.Verdict _verdict = DiscoveryDiag.Verdict.None;
    private List<IPAddress> _directedBroadcasts = new();
    private DateTime _broadcastListUtc = DateTime.MinValue;
    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Engine log lines go to the UI event AND the persistent
    /// ring-buffer file (§5.4) — a "cannot discover" report must be
    /// diagnosable after a restart, not only while the window lives.</summary>
    private void EmitLog(string msg)
    {
        EngineLog.Write(msg);
        var handler = Log;
        handler?.Invoke(msg);
    }

    public BridgeEngine(AppConfig config, AppSettings settings)
    {
        Config = config; Settings = settings;
        Loop.Log += msg => EmitLog(msg);
        if (settings.SampleRatePreference != "auto" &&
            int.TryParse(settings.SampleRatePreference, out var hz))
            RateCode = Protocol.RateCodeForHz(hz);
    }

    public IReadOnlyList<NearbyDevice> NearbySnapshot()
    {
        lock (_nearbyLock)
        {
            SweepNearbyLocked();
            // paired pinned first, then online, then last-seen desc
            return _nearby.Values
                .OrderByDescending(d => d.Paired)
                .ThenByDescending(d => d.Online)
                .ThenByDescending(d => d.LastSeenUtc)
                .ToList();
        }
    }

    private void SweepNearbyLocked()
    {
        var now = DateTime.UtcNow;
        foreach (var key in _nearby.Keys.ToList())
        {
            var d = _nearby[key];
            d.Paired = Config.PairedPhones.ContainsKey(d.DeviceId);
            if (!d.Paired && (now - d.LastSeenUtc).TotalSeconds > 7)
                _nearby.Remove(key); // presence rule: expire ~7 s without beacon (aligned window)
        }
    }

    public void NoteNearby(string deviceId, string name, string os, string ip, string transport)
    {
        lock (_nearbyLock)
        {
            string key = !string.IsNullOrEmpty(deviceId) ? deviceId : ip;
            if (!_nearby.TryGetValue(key, out var d))
            {
                // merge an ip-keyed placeholder into the deviceId entry when identity arrives
                if (!string.IsNullOrEmpty(deviceId) && _nearby.TryGetValue(ip, out var byIp))
                { d = byIp; _nearby.Remove(ip); _nearby[key] = d; }
                else { d = new NearbyDevice(); _nearby[key] = d; }
            }
            if (!string.IsNullOrEmpty(deviceId)) d.DeviceId = deviceId;
            if (!string.IsNullOrEmpty(name)) d.Name = name;
            if (!string.IsNullOrEmpty(os)) d.Os = os;
            if (!string.IsNullOrEmpty(ip)) d.Ip = ip;
            d.LastSeenUtc = DateTime.UtcNow;
            d.Transports.Add(transport);
            if (transport == "mdns") Diag.Inc(DiscoveryDiag.Channel.Mdns, DiscoveryDiag.Dir.Received);
            d.Paired = Config.PairedPhones.ContainsKey(d.DeviceId);
        }
        LearnPairedIp(deviceId, ip); // v2.2.3 FB-6: persist paired phones' IPs for the sweep
        StateChanged?.Invoke();
    }

    // ---- a phone that waits for an answer here ----
    /// <param name="Compare">The phone shows its code already, so the question here is about the codes.</param>
    /// <param name="Agreed">Someone at the phone has confirmed that code.</param>
    /// <param name="ByCode">It came with the right 6-digit pairing code.</param>
    private sealed record Knock(string Id, string Name, bool Pairing, byte[] Hello, IPEndPoint From, Link Link, long AtMs,
        bool Compare = false, bool Agreed = false, bool ByCode = false);
    private volatile Knock? _knock;
    private Knock? _letIn; // handed to the receive loop, the only thread that handles a HELLO
    private const long KnockMs = 20_000;
    /// <summary>The phone that asks to connect or to pair; empty when there is none. A phone
    /// repeats its request every 15 s at the slowest.</summary>
    public string KnockingPhoneId => _knock is { } k && NowMs() - k.AtMs < KnockMs ? k.Id : "";
    public string KnockingPhoneName => _knock?.Name ?? "";
    /// <summary>It is not paired with this PC and wants to be.</summary>
    public bool KnockIsPairing => _knock is { Pairing: true };
    /// <summary>The question is whether both screens show the same code (Comparing), not whether to let it in.</summary>
    public bool KnockCompares => _knock is { Compare: true };
    /// <summary>The phone itself ended the session, as opposed to a link that broke.</summary>
    public bool EndedByPhone { get; private set; }

    public void AcceptKnock()
    {
        if (_knock is not { Compare: false } k) return; // the codes have to be compared: AnswerCodes
        _knock = null;
        lock (_winLock) (k.Pairing ? _pairWindows : _connectWindows)[k.Id] = DateTime.UtcNow.AddSeconds(60);
        Interlocked.Exchange(ref _letIn, k);
    }

    /// <summary>Turn it away: it stops asking until someone there taps connect again.</summary>
    public void DeclineKnock()
    {
        if (_knock is not { } k) return;
        _knock = null;
        if (k.ByCode) Config.PairCodeExpires = 0; // whoever it was may have learned the code
        Bye(k.From, "declined", k.Link);
    }

    // ---- the same six digits on both screens ----
    /// <summary>A phone that wants to pair, and the code it has to show. Agreed: confirmed here, and
    /// waiting for the same at the phone.</summary>
    public sealed record CodeQuestion(string Phone, string Code, bool Agreed);
    public CodeQuestion? Comparing =>
        KnockingPhoneId.Length != 0 && _knock is { Compare: true } k ? new(k.Name, k.Link.Channel.VerifyCode, k.Link.Agreed)
        : AwaitingVerify ? new(PeerName, LastVerifyCode, false) : null;

    /// <param name="code">The one that was on the screen: another attempt may have taken its place.</param>
    public void AnswerCodes(string code, bool same)
    {
        if (Comparing is not { } asked || asked.Code != code) return;
        lock (_winLock)
        {
            if (_knock is { Compare: true } k && k.Link.Channel.VerifyCode == code)
            {
                if (!same) DeclineKnock();
                else
                {
                    k.Link.Agreed = true;
                    // Confirmed there already: in it comes. Otherwise its next HELLO will say so.
                    if (k.Agreed) { _knock = null; Interlocked.Exchange(ref _letIn, k); }
                }
            }
            else if (same) ConfirmVerify();
            else RejectVerify();
        }
        StateChanged?.Invoke();
    }

    /// <summary>A goodbye the phone can explain to its user. After "user", "declined" and "manual" it
    /// stays away until it is asked for again; after "asking" it goes on waiting.</summary>
    /// <param name="compare">The phone is to show its code now.</param>
    private void Bye(IPEndPoint phone, string reason, Link? link = null, bool compare = false) =>
        Send(Protocol.TypeBye, compare ? JsonBytes(new { reason, compare }) : JsonBytes(new { reason }), 0, 0, RateCode, phone, link);

    // ---- encrypted sessions ----
    /// <summary>One phone's channel. Whoever finds this PC may open one; a HELLO inside decides what it is worth.</summary>
    private sealed class Link(SecureChannel channel)
    {
        public readonly SecureChannel Channel = channel;
        public volatile IPEndPoint? Addr;
        public long LastMs = NowMs();
        /// <summary>The answer that let it in, for a phone that missed it and greets again.</summary>
        public volatile byte[]? Ack;
        /// <summary>Someone here has said that the phone shows the same code.</summary>
        public volatile bool Agreed;
        /// <summary>A 3.2.0 phone shows its code only once it is in: set until someone here has compared them.</summary>
        public volatile Unverified? Unverified;
    }
    private readonly Dictionary<uint, Link> _links = new();
    private volatile Link? _peerLink;

    private Link? LinkBySid(uint sid) { lock (_links) return _links.GetValueOrDefault(sid); }
    private Link? LinkTo(IPEndPoint addr)
    {
        if (_peerLink is { } peer && addr.Equals(Peer)) return peer;
        lock (_links) return _links.Values.Where(l => addr.Equals(l.Addr)).MaxBy(l => l.LastMs);
    }

    private void AnswerCall(uint sid, byte[] first, IPEndPoint addr)
    {
        Link? link;
        lock (_links)
        {
            long now = NowMs();
            foreach (var (id, l) in _links.ToList())
                if (l != _peerLink && now - l.LastMs > (l.Addr is null ? 15_000 : 60_000)) _links.Remove(id);
            if (_links.TryGetValue(sid, out link)) { if (!link.Channel.SameCaller(first)) return; }
            else
            {
                if (SecureChannel.Answer(sid, first) is not { } channel) return;
                if (_links.Count >= 64 && _links.Where(l => l.Value != _peerLink).MinBy(l => l.Value.LastMs) is { Value: not null } oldest)
                    _links.Remove(oldest.Key);
                _links[sid] = link = new Link(channel);
            }
        }
        var second = link.Channel.Second();
        try { _udp?.Send(second, second.Length, addr); } catch { }
    }

    // ---- a pairing nobody here has confirmed yet ----
    private sealed record Unverified(string Id, AppConfig.PairedPhone Phone, long AtMs);
    /// <summary>The codes have to be compared here too: until then this phone gets no sound, no
    /// camera and no key. A scanned QR code already settles who is who. Only for phones with 3.2.0:
    /// a newer one stays outside until both ends have confirmed (see Knock.Compare).</summary>
    public bool AwaitingVerify => Connected && _peerLink?.Unverified is not null;

    public void ConfirmVerify()
    {
        if (!Connected || _peerLink is not { Unverified: { } u } link) return;
        Config.SetPaired(u.Id, u.Phone);
        link.Unverified = null;
        EmitLog(Loc.T($"[配对] 验证码已核对，{u.Phone.Name} 配对完成", $"[Pairing] Code confirmed, {u.Phone.Name} is paired"));
        StateChanged?.Invoke();
    }

    /// <summary>The codes differ, or nobody looked: somebody else may be on the line.</summary>
    public void RejectVerify()
    {
        if (!AwaitingVerify) return;
        LastVerifyCode = "";
        Config.PairCodeExpires = 0; // whoever it was may have learned the code
        EmitLog(Loc.T("[配对] 验证码未通过核对，已断开", "[Pairing] The codes were not confirmed, disconnected"));
        EndSession("declined");
    }
    private readonly HashSet<string> _wrongCodes = new();

    /// <summary>Unpair. The phone still holds the key, so it has to scan again or ask here.</summary>
    public void RemovePhone(string deviceId)
    {
        if (Connected && PeerDeviceId == deviceId) DisconnectSession();
        lock (_winLock) { _pairWindows.Remove(deviceId); _connectWindows.Remove(deviceId); }
        Config.SetPaired(deviceId, null);
        _tofuClosed = true;
        StateChanged?.Invoke();
    }
    private bool _tofuClosed; // someone sorts out who may connect here: no more free first pairing

    /// <summary>The user wants this phone connected: answer the request it is already making,
    /// or ask it to make one. What happens then is up to the phone's own reconnect setting.</summary>
    private void Invite(string deviceId, IPEndPoint ep)
    {
        if (KnockingPhoneId == deviceId) { AcceptKnock(); return; }
        lock (_winLock) _connectWindows[deviceId] = DateTime.UtcNow.AddSeconds(60);
        SendDiscoverResp(ep, "connect");
    }

    // ---- PC-tap actions from 「添加手机」 ----
    /// <summary>One-tap pairing: let the phone in that is already asking, or open a 120 s pair
    /// window for exactly this phone and have it ask its user. Its HELLO then pairs
    /// (both screens then show the same code) — no typing anywhere.</summary>
    public void TapPair(NearbyDevice d)
    {
        if (KnockingPhoneId == d.DeviceId) AcceptKnock();
        else
        {
            lock (_winLock) _pairWindows[d.DeviceId] = DateTime.UtcNow.AddSeconds(120);
            if (IPAddress.TryParse(d.Ip, out var ip)) SendDiscoverResp(new IPEndPoint(ip, Protocol.Port), "pair");
        }
        LastEvent = Loc.F("已向 {0} 发起配对，等待手机确认…", "Pairing requested from {0} — waiting for confirmation on the phone…", d.Name);
        EmitLog(LastEvent);
        StateChanged?.Invoke();
    }

    /// <summary>One-tap connect for an already-paired phone.</summary>
    public void TapConnect(NearbyDevice d)
    {
        if (IPAddress.TryParse(d.Ip, out var ip)) Invite(d.DeviceId, new IPEndPoint(ip, Protocol.Port));
        LastEvent = Loc.F("已请求 {0} 连接…", "Connect requested from {0}…", d.Name);
        StateChanged?.Invoke();
    }

    /// <summary>Paired fast reconnect for a phone that is NOT currently visible
    /// (v2.2.3 FB-6): unicast the DISCOVER_RESP + beacon straight to its stored
    /// last IP — across subnet boundaries broadcast could never reach.</summary>
    public void TapConnectStored(string deviceId)
    {
        if (!Config.PairedPhones.TryGetValue(deviceId, out var pp)) return;
        if (string.IsNullOrEmpty(pp.LastIp) || !IPAddress.TryParse(pp.LastIp, out var ip)) return;
        Invite(deviceId, new IPEndPoint(ip, Protocol.Port));
        LastEvent = Loc.F("已向 {0} 的上次地址 {1} 发起连接…", "Connecting to {0} at its last address {1}…", pp.Name, pp.LastIp);
        EmitLog(LastEvent);
        StateChanged?.Invoke();
    }

    private bool InWindow(Dictionary<string, DateTime> map, string id)
    {
        lock (_winLock)
            return !string.IsNullOrEmpty(id) && map.TryGetValue(id, out var exp) && DateTime.UtcNow < exp;
    }

    /// <summary>Periodic paired poke (hardening §5.1): every ~15 s while
    /// unconnected, unicast DISCOVER_RESP + BEACON to every paired phone's
    /// stored last IP — the automatic form of the manual TapConnectStored,
    /// with ONE deliberate difference: it does NOT open a connect window.
    /// The window is the PC user's tap-consent for the
    /// AllowPairedAutoReconnect=false case; opening it automatically
    /// would silently override that setting. The poke only delivers
    /// presence across subnet boundaries; the phone's own consent
    /// machinery still decides whether to HELLO back, and the pairing
    /// policy still judges that HELLO exactly as before.</summary>
    private void PokePairedStored()
    {
        foreach (var (_, pp) in Config.PairedPhones)
        {
            if (string.IsNullOrEmpty(pp.LastIp) || !IPAddress.TryParse(pp.LastIp, out var ip)) continue;
            var ep = new IPEndPoint(ip, Protocol.Port);
            SendDiscoverResp(ep);
            Send(Protocol.TypeBeacon, BeaconPayload(), 0, 0, RateCode, ep);
            Diag.Inc(DiscoveryDiag.Channel.Direct, DiscoveryDiag.Dir.Sent, 2);
        }
    }

    /// <summary>The latest discovery verdict (§5.4), recomputed every
    /// adapt tick from the channel counters.</summary>
    public DiscoveryDiag.Verdict CurrentVerdict => _verdict;

    /// <summary>Discovery health snapshot for the diagnostics UI (§5.4):
    /// counters, verdict, firewall state, sweep state — everything the
    /// "why is nothing found" question needs, in one object.</summary>
    public sealed record DiscoveryHealth(
        DiscoveryDiag.Snapshot Counters,
        DiscoveryDiag.Verdict Verdict,
        FirewallGuard.State FirewallState,
        string FirewallDetail,
        bool? ActiveProfileIsPublic,
        bool SweepForeground,
        int SweepSubnets,
        int SweepRemaining);

    public DiscoveryHealth GetDiscoveryHealth() => new(
        Diag.TakeSnapshot(),
        _verdict,
        Firewall.CurrentState,
        Firewall.Detail,
        Firewall.ActiveProfileIsPublic,
        DiscoveryActive,
        _sweep.SubnetCount,
        _sweep.RemainingCount);

    /// <summary>One-line plain-language discovery health (diagnostics row).</summary>
    public string DiscoveryHealthText
    {
        get
        {
            var h = GetDiscoveryHealth();
            string Ch(DiscoveryDiag.Channel c) => $"{h.Counters.Sent(c)}/{h.Counters.Received(c)}";
            string verdictText = h.Verdict switch
            {
                DiscoveryDiag.Verdict.SendNoReceive => Loc.T(
                    "已发出信标但从未收到任何数据包——很可能被 Windows 防火墙拦截",
                    "Beacons are being sent but no packet has ever been received — the Windows Firewall is the likely cause"),
                _ => Loc.T("暂无异常结论", "No verdict"),
            };
            string fwText = h.FirewallState switch
            {
                FirewallGuard.State.Ok => Loc.T("防火墙规则已就绪", "firewall rule OK"),
                FirewallGuard.State.RuleMissing => Loc.T("防火墙规则缺失（可一键修复）", "firewall rule missing (one-click repair available)"),
                _ => Loc.T("防火墙状态未知", "firewall state unknown"),
            };
            return Loc.F(
                "发现 发/收 — 广播 {0} · mDNS {1} · 扫描 {2} · 直连 {3} · {4} · 判定：{5}",
                "Discovery sent/received — broadcast {0} · mDNS {1} · sweep {2} · direct {3} · {4} · verdict: {5}",
                Ch(DiscoveryDiag.Channel.Broadcast), Ch(DiscoveryDiag.Channel.Mdns),
                Ch(DiscoveryDiag.Channel.Sweep), Ch(DiscoveryDiag.Channel.Direct),
                fwText, verdictText);
        }
    }

    // ---- lifecycle ----
    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        _udp = new UdpClient();
        try
        {
            // One owner per receive port: silently sharing with an old helper
            // can route unicast HELLOs to the other process on Windows.
            _udp.ExclusiveAddressUse = true;
            _udp.EnableBroadcast = true;
            // A camera frame is a burst of about a hundred packets; the default 64 KB
            // cannot hold one, and a single lost packet costs the whole frame.
            _udp.Client.ReceiveBufferSize = 4 << 20;
            _udp.Client.Bind(new IPEndPoint(AppConfig.IsTestProfile ? IPAddress.Loopback : IPAddress.Any, Config.Port));
        }
        catch (Exception ex)
        {
            _udp.Dispose(); _udp = null; _cts.Dispose();
            EmitLog($"[UDP] BIND_FAILED port={Config.Port} error={(ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name)}");
            throw;
        }
        Running = true;
        StartedAtUtc = DateTime.UtcNow;
        _startedMs = NowMs();
        var ct = _cts.Token;
        Task.Run(() => RecvLoop(ct), ct);
        Task.Run(() => BeaconLoop(ct), ct);
        Task.Run(() => AdaptLoop(ct), ct);
        Task.Run(() => SweepLoop(ct), ct);
        Task.Run(() => VideoLoop(ct), ct);
        EmitLog(Loc.T($"[监听] UDP {Config.Port}，等待手机连接…", $"[Listening] UDP {Config.Port}, waiting for the phone…"));
        StateChanged?.Invoke();
        // Firewall self-check (§5.3): read-only, background, fail-safe.
        // A missing rule is the #1 cause of "PC sends but never receives"
        // — it must be a logged, UI-visible state, not a silent void.
        _ = Task.Run(async () =>
        {
            var st = await Firewall.CheckAsync();
            EmitLog(st == FirewallGuard.State.Ok
                ? Loc.T("[防火墙] 入站规则已就绪（UDP 47731）", "[Firewall] Inbound rule in place (UDP 47731)")
                : (st == FirewallGuard.State.RuleMissing
                      ? Loc.T("[防火墙] 入站规则缺失或被禁用", "[Firewall] Inbound rule missing or disabled")
                      : Loc.T("[防火墙] 入站规则状态未知", "[Firewall] State of the inbound rule unknown")) + Loc.T($"（{Firewall.Detail}）", $" ({Firewall.Detail})") +
                  (Firewall.ActiveProfileIsPublic == true ? Loc.T("；当前是公用网络", "; this is a public network") : "") +
                  Loc.T("。手机可能能看到电脑但连不上，可在诊断里一键修复", ". The phone may see this PC but fail to connect; Diagnostics can repair it"));
            StateChanged?.Invoke();
        });
    }

    public void Stop()
    {
        if (!Running) return;
        StopVideo(); _confirmedCameraPeer=null;
        Running = false;
        try { if (Peer is not null) Send(Protocol.TypeBye, ReadOnlySpan<byte>.Empty, 0, 0, RateCode, Peer); } catch { }
        _cts?.Cancel();
        try { _udp?.Close(); } catch { }
        Connected = false;
        VideoStreaming = false;
        StateChanged?.Invoke();
    }

    /// <summary>Per-session disconnect (B-08): end ONLY the current phone
    /// session — BYE to the peer, session state cleared — while the engine,
    /// discovery and beacons keep running, so this PC stays discoverable
    /// and a phone can connect again without restarting anything. Distinct
    /// from Stop(), which tears the whole service down: this BYE names its
    /// reason, so the phone stays away until someone asks for it again. After
    /// Stop() it comes back by itself, as its reconnect setting says.</summary>
    public void DisconnectSession() => EndSession("user");
    private void EndSession(string reason)
    {
        if (Peer is null && !Connected) return;
        StopVideo(); _confirmedCameraPeer=null;
        lock (_winLock) _connectWindows.Clear();
        if (Peer is not null) Bye(Peer, reason);
        EmitLog(Loc.T($"[断开] 已断开与 {PeerName} 的会话（服务与发现继续运行）", $"[Disconnected] Session with {PeerName} ended (the service keeps running)"));
        Connected = false;
        Peer = null;
        Jb.Reset();
        StateChanged?.Invoke();
    }

    // ---- packet helpers ----
    /// <summary>Only what is needed to find each other leaves this PC readable.</summary>
    private bool Send(byte type, ReadOnlySpan<byte> payload, uint seq, ulong ts, int rateCode, IPEndPoint addr, Link? link = null)
    {
        var udp = _udp; if (udp is null) return false;
        var pkt = Protocol.Pack(type, seq, ts == 0 ? (ulong)Protocol.MonotonicUs() : ts, payload, Protocol.CodecPcm16, rateCode);
        if (type is not (Protocol.TypeBeacon or Protocol.TypeDiscoverResp))
        {
            if ((link ?? LinkTo(addr)) is not { Channel.Ready: true } way) return false;
            pkt = way.Channel.Seal(pkt);
        }
        try { return udp.Send(pkt, pkt.Length, addr) == pkt.Length; }
        catch (Exception ex)
        {
            if (type == Protocol.TypeHelloAck)
                EmitLog($"[UDP] ACK_SEND_FAILED target={addr} error={(ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name)}");
            return false;
        }
    }
    private void SendToPeer(byte type, ReadOnlySpan<byte> payload = default, uint seq = 0, ulong ts = 0, int? rateCode = null)
    { if (Peer is not null) Send(type, payload, seq, ts, rateCode ?? RateCode, Peer); }

    /// <returns>Whether it left this PC: the level shown here must not move for sound that goes nowhere.</returns>
    public bool SendAudioFrame(byte[] pcmFrame)
    {
        if (!Connected || Peer is null || Paused || !Settings.PcToPhone || AwaitingVerify) return false;
        // Loop net (5b): always feed the detector; while a return loop is
        // detected the contaminated speaker stream is NOT sent on.
        Loop.FeedSpeakerFrame(pcmFrame);
        if (Loop.LoopDetected) return false;
        _txSeq++; Stats.Tx++;
        SendToPeer(Protocol.TypeAudio, pcmFrame, _txSeq);
        return true;
    }

    // ---- why a channel is silent, told to the other end once a second with PING ----
    /// <summary>What the phone says about its microphone and speaker for this PC: "" when they take
    /// part, else "off", "muted", "paused" (another app plays), "call" or "taken".</summary>
    public string PhoneMic { get; private set; } = "";
    public string PhoneSpeaker { get; private set; } = "";
    /// <summary>Set by the audio side while there is no device to play to, or to record from.</summary>
    public volatile bool NoPlayback, NoCapture;

    private byte[] PingPayload()
    {
        string mic = !Settings.MicToPc ? "off" : Paused ? "paused" : NoPlayback ? "no_device" : "";
        string speaker = !Settings.PcToPhone ? "off" : Paused ? "paused" : Loop.LoopDetected ? "loop" : NoCapture ? "no_device" : "";
        if (mic.Length + speaker.Length == 0) return [];
        var state = new Dictionary<string, string>();
        if (mic.Length != 0) state["mic"] = mic;
        if (speaker.Length != 0) state["speaker"] = speaker;
        return JsonBytes(state);
    }

    private static byte[] JsonBytes(object o) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o));

    /// <summary>Remote per-device volume (TYPE_SET_VOLUME): drives the phone's speaker
    /// gain for THIS PC — the same registry value the phone's device-card slider edits,
    /// applied at the same mix point. The UI throttles drag events (~100 ms) and calls
    /// this with its 0–100 percent scale; conversion goes through the one shared
    /// mapping (Protocol.GainForPercent). No-op while disconnected.</summary>
    public void SendPhoneVolume(int percent)
    {
        if (!Connected || Peer is null) return;
        var payload = JsonBytes(new Dictionary<string, object?>
        { ["speakerVolume"] = Protocol.GainForPercent(percent) });
        SendToPeer(Protocol.TypeSetVolume, payload);
    }

    /// <param name="pressed">What someone just pressed for this phone here: "connect" or "pair".</param>
    private void SendDiscoverResp(IPEndPoint addr, string? pressed = null)
    {
        var resp = new Dictionary<string, object?>
        {
            ["app"] = "PhoneAudioBridge", ["kind"] = "discover_resp",
            ["name"] = Environment.MachineName, ["os"] = "Windows",
            ["deviceId"] = Config.DeviceId,
            ["appVersion"] = Protocol.AppVersion,
            ["protoVersion"] = Protocol.ProtoVersion,
        };
        resp["ips"] = LocalIps();
        if (pressed is not null) resp[pressed] = true;
        Send(Protocol.TypeDiscoverResp, JsonBytes(resp), 0, 0, RateCode, addr);
    }

    private byte[] BeaconPayload() => JsonBytes(new Dictionary<string, object?>
    {
        ["app"] = "PhoneAudioBridge", ["kind"] = "beacon",
        ["name"] = Environment.MachineName, ["os"] = "Windows",
        ["deviceId"] = Config.DeviceId,
        ["appVersion"] = Protocol.AppVersion,
        ["protoVersion"] = Protocol.ProtoVersion,
        ["ips"] = LocalIps(),
    });

    private void BeaconLoop(CancellationToken ct)
    {
        var broadcast = new IPEndPoint(IPAddress.Broadcast, Config.Port);
        while (!ct.IsCancellationRequested && Running)
        {
            try
            {
                if (!string.IsNullOrEmpty(Config.DeviceId))
                {
                    var payload = BeaconPayload();
                    Send(Protocol.TypeBeacon, payload, 0, 0, RateCode, broadcast);
                    Diag.Inc(DiscoveryDiag.Channel.Broadcast, DiscoveryDiag.Dir.Sent);
                    // F2 (hardening §5.3): the limited broadcast egresses
                    // only via the default-route interface. On a
                    // multi-homed PC, ALSO send each interface's directed
                    // broadcast (x.x.x.255) — the OS routes those out of
                    // the owning interface, so phones on the PC's other
                    // subnets hear us too.
                    foreach (var db in DirectedBroadcasts())
                    {
                        Send(Protocol.TypeBeacon, payload, 0, 0, RateCode, new IPEndPoint(db, Config.Port));
                        Diag.Inc(DiscoveryDiag.Channel.Broadcast, DiscoveryDiag.Dir.Sent);
                    }
                }
            }
            catch { }
            try { Task.Delay(1000, ct).Wait(ct); } catch { break; }
        }
    }

    /// <summary>Directed broadcast address of every Up IPv4 interface
    /// (ip | ~mask; /24 assumed when the mask is unavailable), deduped,
    /// refreshed at most every 10 s.</summary>
    private List<IPAddress> DirectedBroadcasts()
    {
        if ((DateTime.UtcNow - _broadcastListUtc).TotalSeconds < 10) return _directedBroadcasts;
        _broadcastListUtc = DateTime.UtcNow;
        var outp = new List<IPAddress>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    if (!SubnetSweep.TryParseIpv4(ua.Address.ToString(), out int ip)) continue;
                    int mask = unchecked((int)0xFFFFFF00);
                    if (ua.IPv4Mask != null && SubnetSweep.TryParseIpv4(ua.IPv4Mask.ToString(), out int m) && m != 0)
                        mask = m;
                    var bc = IPAddress.Parse(SubnetSweep.FormatIpv4(ip | ~mask));
                    if (!outp.Contains(bc)) outp.Add(bc);
                }
            }
        }
        catch { }
        _directedBroadcasts = outp;
        return outp;
    }

    // ---- cross-subnet sweep driver (v2.2.3 FB-6) ----
    private void SweepLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Running)
        {
            try { Task.Delay(250, ct).Wait(ct); } catch { break; }
            if (!Running) break;
            try { DriveSweep(); } catch { /* a bad interface enumeration must not kill the loop */ }
        }
    }

    private void DriveSweep()
    {
        // candidate inputs: local interface IPs (split physical/virtual —
        // the ordering ranks paired subnets first, then physical, then
        // virtual, F9), paired phones' learned IPs, the user's
        // extra-subnet setting. Rebuild the plan when they change.
        var localPhysical = new List<int>();
        var localVirtual = new List<int>();
        var ownIps = new HashSet<int>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                bool isVirtual = SubnetSweep.IsVirtualInterface(ni.Name, ni.Description, ni.NetworkInterfaceType);
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    if (SubnetSweep.TryParseIpv4(ua.Address.ToString(), out int v))
                    { (isVirtual ? localVirtual : localPhysical).Add(v); ownIps.Add(v); }
                }
            }
        }
        catch { }
        var pairedIps = new List<int>();
        foreach (var pp in Config.PairedPhones.Values)
            if (!string.IsNullOrEmpty(pp.LastIp) && SubnetSweep.TryParseIpv4(pp.LastIp, out int pv))
                pairedIps.Add(pv);
        var extras = SubnetSweep.SplitSpecs(Settings.ExtraSubnets ?? "");
        var localIps = localPhysical.Concat(localVirtual).ToList();
        string sig = string.Join(",", localIps) + "|" + string.Join(",", pairedIps) + "|" + string.Join(",", extras);
        if (sig != _sweepSig)
        {
            _sweepSig = sig;
            _sweep.Reset(SubnetSweep.CandidateSubnets(localPhysical, localVirtual, pairedIps, extras),
                pairedIps.Concat(SubnetSweep.HostSpecs(extras)).ToList(), ownIps);
            _sweepCycleDoneUtc = DateTime.MinValue;
        }
        // Sweep modes (hardening §5.5, F10): the tray is this product's
        // NORMAL state, so the old UI gate (DiscoveryActive) no longer
        // turns the sweep off — it only selects the rate. Background =
        // engine running, window not in discovery mode, at least one
        // paired phone unconnected: reduced rate (small batches, ~60 s
        // between cycles; priority hosts — paired last IPs — are always
        // probed first in every cycle). Idle only when there is nothing
        // paired to look for and the UI is not asking.
        bool foreground = DiscoveryActive;
        bool background = !foreground && !Connected && Config.PairedPhones.Count > 0;
        if ((!foreground && !background) || string.IsNullOrEmpty(Config.DeviceId)) return;
        double pauseSec = foreground ? SweepCyclePauseSec : SweepCyclePauseBgSec;
        if (_sweep.IsCycleComplete)
        {
            if (_sweepCycleDoneUtc == DateTime.MinValue) _sweepCycleDoneUtc = DateTime.UtcNow;
            if ((DateTime.UtcNow - _sweepCycleDoneUtc).TotalSeconds >= pauseSec)
            { _sweep.BeginCycle(); _sweepCycleDoneUtc = DateTime.MinValue; }
            else return;
        }
        var batch = _sweep.NextBatch(foreground ? SweepBatchPerTick : SweepBatchPerTickBg);
        if (batch.Count == 0) return;
        var payload = BeaconPayload();
        foreach (int target in batch)
        {
            var ep = new IPEndPoint(IPAddress.Parse(SubnetSweep.FormatIpv4(target)), Config.Port);
            Send(Protocol.TypeBeacon, payload, 0, 0, RateCode, ep);
            Diag.Inc(DiscoveryDiag.Channel.Sweep, DiscoveryDiag.Dir.Sent);
        }
    }

    /// <summary>A packet from [addr] answers the sweep: don't re-probe that
    /// host until the next cycle. Called for discovery/session packets only
    /// (not the audio hot path).</summary>
    private void NoteSweepResponse(IPAddress addr)
    {
        Diag.Inc(DiscoveryDiag.Channel.Sweep, DiscoveryDiag.Dir.Received);
        if (SubnetSweep.TryParseIpv4(addr.ToString(), out int v)) _sweep.NoteResponse(v);
    }

    /// <summary>Learn + persist a paired phone's current IP (throttled save),
    /// feeding candidate source (b) of the cross-subnet sweep.</summary>
    private void LearnPairedIp(string deviceId, string ip)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(ip)) return;
        if (!Config.PairedPhones.TryGetValue(deviceId, out var pp)) return;
        if (pp.LastIp == ip) return;
        pp.LastIp = ip;
        if ((DateTime.UtcNow - _lastPairSaveUtc).TotalSeconds >= 15)
        {
            _lastPairSaveUtc = DateTime.UtcNow;
            Config.Save();
        }
    }

    private void RecvLoop(CancellationToken ct)
    {
        var udp = _udp!;
        udp.Client.ReceiveTimeout = 500;
        var remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested && Running)
        {
            // The user just said yes to a request that is already here.
            if (Interlocked.Exchange(ref _letIn, null) is { } guest) HandleHello(guest.Hello, guest.From, guest.Link);
            byte[] buffer;
            IPEndPoint addr;
            try
            {
                EndPoint ep = remote;
                buffer = new byte[65536]; int n = udp.Client.ReceiveFrom(buffer, ref ep); Array.Resize(ref buffer, n);
                addr = (IPEndPoint)ep;
            }
            catch (SocketException) { continue; }
            catch { break; }
            if (!Protocol.TryUnpack(buffer, out var h, out var payloadSpan)) continue;
            var payload = payloadSpan.ToArray();
            Link? link = null; bool latest = false;
            switch (h.Type)
            {
                case Protocol.TypeDiscover: break;
                case Protocol.TypeKx1: AnswerCall(h.Seq, payload, addr); continue;
                case Protocol.TypeKx3:
                case Protocol.TypeSealed:
                    link = LinkBySid(h.Seq);
                    if (link is null) continue;
                    ReadOnlySpan<byte> closed = buffer;
                    if (h.Type == Protocol.TypeKx3 && !link.Channel.OnThird(payload, out closed)) continue;
                    if (!Protocol.TryUnpack(closed, out var outer, out _) || outer.Type != Protocol.TypeSealed || outer.Seq != h.Seq) continue;
                    if (link.Channel.Open(closed, out latest) is not { } inside || !Protocol.TryUnpack(inside, out h, out payloadSpan)) continue;
                    if (h.Type is Protocol.TypeDiscover or >= Protocol.TypeKx1) continue;
                    payload = payloadSpan.ToArray();
                    link.LastMs = NowMs();
                    if (latest || link.Addr is null) link.Addr = addr;
                    break;
                case Protocol.TypeHello: NoteOldPhone(payload, addr); continue;
                default: continue; // nobody vouches for it
            }
            bool fromPeer = link is not null && link == _peerLink && Connected;
            var type = h.Type; var seq = h.Seq; var ts = h.TimestampUs; var rateCode = h.RateCode;
            switch (type)
            {
                case Protocol.TypeDiscover:
                {
                    Diag.Inc(DiscoveryDiag.Channel.Broadcast, DiscoveryDiag.Dir.Received);
                    NoteSweepResponse(addr.Address);
                    var info = ParseJson(payload);
                    NoteNearby(Str(info, "deviceId"), Str(info, "name"), Str(info, "os"), addr.Address.ToString(), "udp");
                    SendDiscoverResp(addr);
                    break;
                }
                case Protocol.TypeHello:
                    Diag.Inc(DiscoveryDiag.Channel.Direct, DiscoveryDiag.Dir.Received);
                    NoteSweepResponse(addr.Address);
                    HandleHello(payload, addr, link!);
                    break;
                case Protocol.TypeAudio:
                    if (!FromPeer(addr, fromPeer, latest) || AwaitingVerify) break;
                    Stats.OnAudioRx(seq, ts);
                    Jb.Push(seq, payload);
                    Loop.FeedMicFrame(payload);
                    break;
                case Protocol.TypePing:
                    NoteSweepResponse(addr.Address);
                    // Without a session (this app was restarted, or the link was given up) stay
                    // silent, so that the phone notices within seconds and says HELLO again.
                    if (!FromPeer(addr, fromPeer, latest)) break;
                    Send(Protocol.TypePong, ReadOnlySpan<byte>.Empty, seq, ts, RateCode, addr);
                    if (latest)
                    {
                        var state = payload.Length == 0 ? [] : ParseJson(payload);
                        PhoneMic = Str(state, "mic"); PhoneSpeaker = Str(state, "speaker");
                    }
                    break;
                case Protocol.TypePong:
                    NoteSweepResponse(addr.Address);
                    if (FromPeer(addr, fromPeer, latest)) Stats.OnPong(ts);
                    break;
                case Protocol.TypeRateReq:
                    if (!FromPeer(addr, fromPeer, latest)) break;
                    if (rateCode != RateCode) ApplyRate(rateCode);
                    Send(Protocol.TypeRateAck, ReadOnlySpan<byte>.Empty, 0, 0, RateCode, addr);
                    break;
                case Protocol.TypeRateAck:
                    if (fromPeer && _pendingRate >= 0 && rateCode == _pendingRate) { ApplyRate(_pendingRate); _pendingRate = -1; }
                    break;
                case Protocol.TypeBye:
                    if (_knock?.Link == link) _knock = null; // changed its mind
                    if (!fromPeer) break;
                    StopVideo(); _confirmedCameraPeer=null;
                    EmitLog(Loc.T("[断开] 手机端已停止，等待重新连接…", "[Disconnected] The phone stopped, waiting for it to come back…"));
                    // The codes did not match, or nobody confirmed them: the phone kept no key.
                    if (Str(ParseJson(payload), "reason") == "cancelled")
                    {
                        if (!AwaitingVerify) Config.SetPaired(PeerDeviceId, null); // else nothing was stored yet
                        LastVerifyCode = "";
                    }
                    EndedByPhone = true;
                    Connected = false;
                    VideoStreaming = false;
                    StateChanged?.Invoke();
                    break;
                case Protocol.TypeVideoConfig:
                    if(fromPeer && CameraPeerMatches(addr)) AcceptCameraConfig(payload);
                    break;
                case Protocol.TypeVideoData:
                    if(fromPeer && CameraPeerMatches(addr)) AcceptCameraPacket(payload);
                    break;
                case Protocol.TypeVideoCtrl:
                    if (fromPeer) HandleCameraControl(payload, addr);
                    break;
            }
        }
    }

    /// <summary>
    /// Mesh-roaming return path (v2.2 defect A): when the phone roams to
    /// another mesh node its source address changes mid-session. The PC
    /// must follow the phone's CURRENT address — learned from the packets
    /// the phone is actually sending (AUDIO/PING), not just from HELLO —
    /// otherwise speaker audio keeps going to the phone's dead old IP
    /// while discovery still "sees" it. (Same trust model as the rest of
    /// the audio path: pairing is authenticated at HELLO; audio frames
    /// were already accepted from the live peer address.)
    /// The PC's own IP changing needs no handling here: the socket binds
    /// IPAddress.Any, beacons broadcast every 1 s carry this PC's
    /// deviceId, and the phone re-resolves its session from the beacon's
    /// source address (never from a stored IP) — see phone PeerDirectory.
    ///
    /// Only the phone itself can seal a packet, so its newest one tells where it is.
    /// </summary>
    /// <returns>False when the packet does not belong to a session. Only a HELLO opens one:
    /// sound still in flight after a disconnect must not.</returns>
    private bool FromPeer(IPEndPoint addr, bool fromPeer, bool latest)
    {
        if (!fromPeer || Peer is null) return false;
        if (latest && !addr.Equals(Peer))
        {
            EmitLog(Loc.T($"[漫游] 手机地址已变更 {Peer.Address} → {addr.Address}，发送目标已跟随", $"[Roaming] The phone moved from {Peer.Address} to {addr.Address}, following it"));
            if (Peer.Equals(_confirmedCameraPeer)) _confirmedCameraPeer = addr;
            if (Peer.Equals(_cameraEndpoint)) _cameraEndpoint = addr;
            Peer = addr;
            StateChanged?.Invoke();
        }
        _lastRxUtc = DateTime.UtcNow;
        return true;
    }

    private long _oldPhoneMs;
    /// <summary>Up to 3.1 a phone greets in the clear. It cannot be let in, but someone should learn why.</summary>
    private void NoteOldPhone(byte[] payload, IPEndPoint addr)
    {
        if (NowMs() - _oldPhoneMs < 10_000) return;
        _oldPhoneMs = NowMs();
        string name = Str(ParseJson(payload), "name");
        LastEvent = Loc.F("{0} 上的听说看版本太旧，请先更新手机端", "LisTalkCam on {0} is too old. Update it first", name.Length != 0 ? name : addr.Address.ToString());
        EmitLog(Loc.T("[版本] ", "[Version] ") + LastEvent);
        StateChanged?.Invoke();
    }

    private void HandleHello(byte[] payload, IPEndPoint addr, Link link)
    {
        if (link == _peerLink && Connected && link.Ack is { } again)
        {
            Send(Protocol.TypeHelloAck, again, 0, 0, RateCode, addr, link);
            return;
        }
        var info = ParseJson(payload);
        string phoneId = Str(info, "deviceId");
        string phoneName = Str(info, "name");
        NoteNearby(phoneId, phoneName, Str(info, "os"), addr.Address.ToString(), "udp");
        Config.EnsurePairCode();
        bool tofuOpen = !_tofuClosed && (DateTime.UtcNow - StartedAtUtc).TotalSeconds < 120;
        bool known = Config.PairedPhones.TryGetValue(phoneId, out var own) && link.Channel.Proven(own.Key, "phone", Str(info, "proof"));
        bool scanned = link.Channel.Proven(Config.Token, "phone", Str(info, "qrProof"));
        string code = Str(info, "pairCode");
        bool codeFits = code.Length != 0 && Config.PairCodeValid && code == Config.PairCode;
        // Ten different wrong codes are not a typing mistake any more.
        if (codeFits) _wrongCodes.Clear();
        else if (code.Length != 0 && _wrongCodes.Add(code) && _wrongCodes.Count >= 10)
        {
            _wrongCodes.Clear(); Config.PairCodeExpires = 0; Config.EnsurePairCode();
            EmitLog(Loc.T("[配对] 错误的配对码太多，已更换配对码", "[Pairing] Too many wrong codes, a new one was made"));
        }
        bool renew = Connected && phoneId == PeerDeviceId && (known || scanned); // its app restarted within our timeout
        bool busy = Connected && !renew;                   // one phone at a time: this one has to ask first
        var action = PairingPolicy.DecideHelloAuth(phoneId, known, scanned, codeFits,
            Config.PairedPhones.Count > 0, tofuOpen && !busy,
            InWindow(_pairWindows, phoneId),
            InWindow(_connectWindows, phoneId) || renew,
            Settings.AllowPairedAutoReconnect && !busy);
        // It can show the code before it is in, and says whether its user has confirmed it. So there is
        // one question at each end and nothing in between: once both have agreed, it is in and paired.
        bool compares = info.TryGetValue("compare", out var compareEl) && compareEl.ValueKind is JsonValueKind.True or JsonValueKind.False;
        bool byCodes = compares && !scanned && !known && phoneId.Length != 0 && (action == PairingPolicy.Action.Pair || code.Length == 0);
        if (byCodes)
        {
            bool agreed = compareEl.ValueKind == JsonValueKind.True, open;
            lock (_winLock)
            {
                open = agreed && link.Agreed;
                // While someone compares one code, another phone must not swap it for its own.
                bool free = _knock is not { Compare: true } now || now.Id == phoneId || NowMs() - now.AtMs >= KnockMs || InWindow(_pairWindows, phoneId);
                if (!open && free)
                {
                    if (_knock?.Link != link) EmitLog($"[{Loc.T("配对", "Pairing")}] COMPARE_CODES source={addr}");
                    _knock = new Knock(phoneId, phoneName.Length != 0 ? phoneName : Loc.Tr("未知手机"), true, payload, addr, link, NowMs(), Compare: true, agreed, codeFits);
                }
            }
            if (!open)
            {
                Bye(addr, "asking", link, compare: true);
                StateChanged?.Invoke();
                return;
            }
            action = PairingPolicy.Action.Pair;
        }
        if (action == PairingPolicy.Action.Reject)
        {
            EmitLog($"[{Loc.T("配对", "Pairing")}] HELLO_REJECTED source={addr} hint={(known ? "check_manual_connect_window_or_pairing" : "check_pairing_credentials_or_window")}");
            // A 6-digit code that does not fit is no request to this PC: the phone sends it to every PC around.
            if (phoneId.Length == 0 || code.Length != 0) return;
            // "从不自动" shows no question for a paired phone: it waits for 连接 here.
            bool ask = !known || Settings.AllowPairedAutoReconnect || Settings.ReconnectMode == "ask";
            if (ask)
                _knock = new Knock(phoneId, phoneName.Length != 0 ? phoneName : known ? Config.PairedPhones[phoneId].Name : Loc.Tr("未知手机"),
                    !known, payload, addr, link, NowMs());
            Bye(addr, ask ? "asking" : "manual", link);
            StateChanged?.Invoke();
            return;
        }
        if (busy && Peer is { } before && !before.Equals(addr))
        {
            EmitLog(Loc.T($"[连接] 换成 {phoneName}，断开 {PeerName}", $"[Connection] Switching to {phoneName}, disconnecting {PeerName}"));
            Bye(before, "user");
        }
        if (!renew) { Jb.Reset(); Stats.ResetSequence(); }
        lock (_winLock) { _pairWindows.Remove(phoneId); _connectWindows.Clear(); }
        if (_knock is not { Compare: true } other || other.Id == phoneId) _knock = null; // someone may be comparing another one's code
        EndedByPhone = false; PhoneMic = PhoneSpeaker = "";
        // unified versioning: parse the phone's reported versions from HELLO
        PhoneAppVersion = Str(info, "appVersion");
        PhoneProtoVersion = info.TryGetValue("protoVersion", out var pvEl) &&
            pvEl.ValueKind == JsonValueKind.Number && pvEl.TryGetInt32(out var pv) ? pv : -1;
        if (_cameraEndpoint != null && (!_cameraEndpoint.Equals(addr) || _cameraPhoneId != phoneId)) StopVideo();
        _confirmedCameraPeer = addr; _confirmedCameraPhoneId = phoneId;
        _lastRxUtc = DateTime.UtcNow;
        PeerName = string.IsNullOrEmpty(phoneName) ? "?" : phoneName;
        var paired = new AppConfig.PairedPhone
        { Name = PeerName, Key = link.Channel.PairKey, LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
          AppVersion = PhoneAppVersion, ProtoVersion = Math.Max(0, PhoneProtoVersion),
          LastIp = addr.Address.ToString() };
        if (action == PairingPolicy.Action.Pair && !scanned && !byCodes) link.Unverified = new Unverified(phoneId, paired, NowMs());
        _peerLink = link; Peer = addr; PeerDeviceId = phoneId; Connected = true;
        // Phone-reported per-device speaker gain (see PhoneSpeakerVolume).
        PhoneSpeakerVolume = info.TryGetValue("speakerVolume", out var svEl) && svEl.ValueKind == JsonValueKind.Number &&
            svEl.TryGetDouble(out var sv) ? Math.Clamp(sv, 0.0, 1.0) : -1;
        // Camera-relay capability (wave 4): the phone advertises caps in
        // HELLO; video is enabled only when both ends list "video1".
        PhoneVideoCapable = false;
        if (info.TryGetValue("caps", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in capsEl.EnumerateArray())
                if (c.ValueKind == JsonValueKind.String && c.GetString() == Protocol.CapCamera)
                    PhoneVideoCapable = true;
        }
        if (info.TryGetValue("rate", out var rateEl) && rateEl.ValueKind == JsonValueKind.Number &&
            rateEl.TryGetInt32(out var wantHz))
        {
            int want = Protocol.RateCodeForHz(wantHz);
            if (Settings.SampleRatePreference == "auto" && want != RateCode) ApplyRate(want);
        }
        var ack = new Dictionary<string, object?>
        {
            ["app"] = "PhoneAudioBridge", ["kind"] = "hello_ack",
            ["rate"] = Protocol.RateHz(RateCode), ["codec"] = "pcm16",
            ["deviceId"] = Config.DeviceId, ["name"] = Environment.MachineName, ["os"] = "Windows",
            ["appVersion"] = Protocol.AppVersion, ["protoVersion"] = Protocol.ProtoVersion,
            ["caps"] = new[] { Protocol.CapCamera, Protocol.CapCameraOffer, Protocol.CapCameraGot },
        };
        if (action == PairingPolicy.Action.Pair)
        {
            if (scanned || byCodes) Config.SetPaired(phoneId, paired);
            if (scanned) ack["proof"] = link.Channel.Prove(Config.Token, "pc");
            ack["pair"] = true;
            // A phone with 3.2.0 asks its user about the code only now.
            LastVerifyCode = compares ? "" : link.Channel.VerifyCode; LastPairUtc = DateTime.UtcNow;
            LastPairPhone = PeerName;
            LastEvent = Loc.F("已和 {0} 配对", "Paired with {0}", PeerName);
            EmitLog(Loc.T($"[配对] PAIR_ACCEPTED source={addr}", $"[Pairing] PAIR_ACCEPTED source={addr}")
                + (compares ? "" : Loc.T("，请核对手机和电脑上的验证码", ", compare the codes on the phone and this PC")));
        }
        else if (Config.PairedPhones.TryGetValue(phoneId, out var pp))
        {
            pp.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            pp.LastIp = addr.Address.ToString(); // v2.2.3 FB-6: learned for the sweep
            if (PhoneAppVersion.Length > 0) pp.AppVersion = PhoneAppVersion;
            if (PhoneProtoVersion >= 0) pp.ProtoVersion = PhoneProtoVersion;
            Config.Save();
            ack["proof"] = link.Channel.Prove(pp.Key, "pc");
        }
        if (VersionMismatch)
            EmitLog(Loc.T("[版本] 版本不一致：", "[Version] Versions differ: ") + Loc.F("手机端 {0}（协议 {1}），本机 {2}（协议 {3}）", "phone {0} (protocol {1}), this PC {2} (protocol {3})",
                PhoneAppVersion.Length > 0 ? PhoneAppVersion : Loc.Tr("未知"), PhoneProtoVersion, Protocol.AppVersion, Protocol.ProtoVersion));
        link.Ack = JsonBytes(ack);
        if (!Send(Protocol.TypeHelloAck, link.Ack, 0, 0, RateCode, addr, link))
        {
            // The receive path may still be fine; do not claim we replied.
            Connected = false;
            StateChanged?.Invoke();
            return;
        }
        EmitLog($"[{Loc.T("连接", "Connection")}] HELLO_ACK_SENT target={addr}");
        EmitLog(Loc.T($"[连接] 手机 {PeerName} ({addr.Address}) 已连接，{Protocol.RateHz(RateCode)} Hz", $"[Connection] {PeerName} ({addr.Address}) connected, {Protocol.RateHz(RateCode)} Hz"));
        StateChanged?.Invoke();
    }

    // ---- camera relay (wave 4): receive path + control ----

    /// <summary>The newest decoded preview frame (BGRA, Width*Height*4),
    /// when one newer than [afterIndex] exists. The array is the decoder's
    /// own buffer — copy it if it must outlive the call.</summary>
    public bool TryGetLatestVideoFrame(long afterIndex, out byte[]? bgra, out int width, out int height, out long index)
    {
        lock (_frameLock)
        {
            bgra = _latestFrame; width = _latestFrameW; height = _latestFrameH; index = _latestFrameIndex;
            return bgra is not null && index != afterIndex;
        }
    }

    private void AdaptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Running)
        {
            try { Task.Delay(1000, ct).Wait(ct); } catch { break; }
            if (!Running) break;
            var s = Stats;
            // Periodic paired poke (§5.1): stored-IP attempts are no
            // longer only a manual button — a paired phone that comes
            // online later is retried every ~15 s.
            if (!Connected && Config.PairedPhones.Count > 0 &&
                DiscoveryDiag.ProbeSchedule.IsDue(_lastPairedPokeMs, NowMs()))
            {
                _lastPairedPokeMs = NowMs();
                PokePairedStored();
            }
            // Discovery verdict (§5.4): rule-based over the counters,
            // logged when it changes (the ring-buffer file keeps it).
            // sweepGatedOff is false by construction now (§5.5 removed
            // the gate); the PC has no HELLO-ack/presence asymmetry, so
            // visibleUnreachable/anyAutoPaused do not apply here.
            var snap = Diag.TakeSnapshot();
            var v = DiscoveryDiag.VerdictPolicy.Select(
                NowMs(), _startedMs, snap.TotalSent, snap.TotalReceived,
                Config.PairedPhones.Count > 0,
                visibleUnreachable: false, anyAutoPaused: false,
                onLanNetwork: null, sweepGatedOff: false);
            if (v != _verdict)
            {
                _verdict = v;
                if (v == DiscoveryDiag.Verdict.SendNoReceive)
                    EmitLog(Loc.T("[发现] 已持续发出信标/探测但从未收到任何数据包——入站很可能被 Windows 防火墙拦截（见诊断中的防火墙状态）", "[Discovery] Beacons go out but nothing ever comes in. Windows Firewall is the likely cause (see Diagnostics)"));
                StateChanged?.Invoke();
            }
            Loop.Evaluate();
            TickCamera();
            if (Connected && _peerLink?.Unverified is { } late && NowMs() - late.AtMs > 120_000) RejectVerify();
            Jb.TargetMs = s.JitterMs > 0 ? (int)Math.Clamp(s.JitterMs * 2.5, 20, 60) : 30;
            bool fresh = s.RollWindow();
            if (Connected && Peer is not null)
            {
                _pingSeq++;
                SendToPeer(Protocol.TypePing, PingPayload(), _pingSeq);
                if (_lastRxUtc != DateTime.MinValue && (DateTime.UtcNow - _lastRxUtc).TotalSeconds > 5.0)
                {
                    EmitLog(Loc.T("[重连] 5 秒无手机数据，标记断开，等待手机自动重连…", "[Reconnecting] Nothing from the phone for 5 seconds, waiting for it to reconnect…"));
                    StopVideo(); _confirmedCameraPeer=null; Connected = false; Jb.Reset();
                    // A short dropout resumes by itself, whatever the reconnect setting says.
                    lock (_winLock) _connectWindows[PeerDeviceId] = DateTime.UtcNow.AddSeconds(60);
                }
                if (Settings.SampleRatePreference == "auto")
                {
                    if (fresh && _pendingRate < 0)
                    {
                        var (act, newCode, good) = RatePolicy.DecideRate(RateCode, s.LossPct, s.JitterMs, _goodWindows);
                        _goodWindows = good;
                        if (act != "none")
                        {
                            _pendingRate = newCode; _pendingSinceUtc = DateTime.UtcNow;
                            SendToPeer(Protocol.TypeRateReq, ReadOnlySpan<byte>.Empty, 0, 0, newCode);
                            EmitLog(Loc.T($"[自适应] loss={s.LossPct:F1}% jitter={s.JitterMs:F1}ms → 申请采样率 {Protocol.RateHz(newCode)} Hz", $"[Adaptive] loss={s.LossPct:F1}% jitter={s.JitterMs:F1}ms → asking for {Protocol.RateHz(newCode)} Hz"));
                        }
                    }
                    if (_pendingRate >= 0 && (DateTime.UtcNow - _pendingSinceUtc).TotalSeconds > 1.5)
                    { ApplyRate(_pendingRate); _pendingRate = -1; }
                }
            }
            StateChanged?.Invoke();
        }
    }

    private void ApplyRate(int code)
    {
        if (code == RateCode) return;
        RateCode = code;
        Loop.Reset(); // detector history is rate-domain samples
        Stats.ResetSequence(); Jb.Reset();
        EmitLog(Loc.T($"[自适应] 采样率切换为 {Protocol.RateHz(code)} Hz", $"[Adaptive] Now at {Protocol.RateHz(code)} Hz"));
        RateChanged?.Invoke(code);
        StateChanged?.Invoke();
    }

    /// <summary>Called when the user changes the sample-rate preference in Settings.</summary>
    public void ApplyRatePreference()
    {
        if (Settings.SampleRatePreference != "auto" &&
            int.TryParse(Settings.SampleRatePreference, out var hz))
            ApplyRate(Protocol.RateCodeForHz(hz));
    }

    private static Dictionary<string, JsonElement> ParseJson(byte[] payload)
    {
        var dict = new Dictionary<string, JsonElement>();
        try
        {
            using var doc = JsonDocument.Parse(payload);
            foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
        }
        catch { }
        return dict;
    }
    private static string Str(Dictionary<string, JsonElement> d, string key) =>
        d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string _localIp = "127.0.0.1";
    private static string[] _localIps = [];
    private static long _localIpUntilMs;
    /// <summary>Where a phone on the same network reaches this PC. The default route cannot tell:
    /// with a VPN or proxy adapter it leads to an address that exists only inside this PC, and
    /// the pairing QR code would send the phone there.</summary>
    public static string LocalIp() { ReadLocalIps(); return _localIp; }

    /// <summary>Every address a phone may reach this PC at, the likeliest first: at home, in a VPN,
    /// in a mesh. Networks that exist only inside this PC are left out.</summary>
    public static string[] LocalIps() { ReadLocalIps(); return _localIps; }

    private static readonly string[] InsideOnly = ["hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "wsl", "docker", "loopback", "bluetooth"];

    private static void ReadLocalIps()
    {
        if (NowMs() < _localIpUntilMs) return; // the UI asks twice a second
        try
        {
            var all = (from ni in NetworkInterface.GetAllNetworkInterfaces()
                        where ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        let ip = ni.GetIPProperties()
                        from own in ip.UnicastAddresses
                        where own.Address.AddressFamily == AddressFamily.InterNetwork
                        let real = !SubnetSweep.IsVirtualInterface(ni.Name, ni.Description, ni.NetworkInterfaceType)
                        let routed = ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                        orderby real && routed descending, real descending, routed descending
                        select (Ip: own.Address.ToString(), Name: (ni.Name + " " + ni.Description).ToLowerInvariant())).ToList();
            _localIp = all.Count > 0 ? all[0].Ip : "127.0.0.1";
            // 169.254: no network at all. 198.18: made up by proxy programs.
            _localIps = all.Where(a => !InsideOnly.Any(a.Name.Contains) && !a.Ip.StartsWith("169.254.") && !a.Ip.StartsWith("198.18."))
                           .Select(a => a.Ip).Distinct().Take(6).ToArray();
        }
        catch { /* keep the last known one */ }
        _localIpUntilMs = NowMs() + 5000;
    }

    /// <summary>Exact QR payload string per PROTOCOL.md.</summary>
    public string PairingQrPayload()
    {
        var code = new Dictionary<string, object?>
        {
            ["app"] = "AirBridge", ["v"] = 1, ["deviceId"] = Config.DeviceId,
            ["name"] = Environment.MachineName, ["os"] = "Windows",
            ["ip"] = LocalIp(), ["port"] = Config.Port, ["token"] = Config.Token,
        };
        // Only the others, and only a few: every character makes the code harder to scan.
        var others = LocalIps().Where(ip => ip != LocalIp()).Take(3).ToArray();
        if (others.Length > 0) code["ips"] = others;
        return JsonSerializer.Serialize(code);
    }
}
