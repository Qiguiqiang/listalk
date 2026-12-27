using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LisTalkCam;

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
/// UDP bridge engine — grown out of a C# port of pc/phone_audio_pc.py Bridge:
/// beacon 1/s, DISCOVER→DISCOVER_RESP, HELLO auth (pair code / QR secret / TOFU 120 s /
/// already-paired). It finds phones, decides who gets in and hands every packet to the
/// phone it came from. What happens between this PC and one phone is in PhoneSession.
///  - nearby-device registry fed by UDP DISCOVER/HELLO and by mDNS (deduped by deviceId);
///  - scoped pair/connect windows opened when the user taps a phone in 「添加手机」.
/// </summary>
public sealed partial class BridgeEngine
{
    /// <summary>So many phones at once. Each can have a virtual camera of its own.</summary>
    public const int MaxPhones = 4;

    public readonly AppConfig Config;
    public readonly AppSettings Settings;

    public bool Running { get; private set; }
    public bool Paused => Settings.Paused;
    public DateTime StartedAtUtc { get; private set; }
    public string LastVerifyCode { get; private set; } = "";
    public string LastPairPhone { get; private set; } = "";
    public DateTime LastPairUtc { get; private set; }
    public string LastEvent { get; private set; } = "";

    // ---- the phones ----
    private volatile PhoneSession[] _phones = [];
    private readonly object _phonesLock = new();
    /// <summary>Those that are connected, and those whose link broke a moment ago, in the order they came.</summary>
    public IReadOnlyList<PhoneSession> Phones => _phones;
    public PhoneSession? Phone(string deviceId) => Array.Find(_phones, p => p.Id == deviceId);
    /// <summary>At least one phone is.</summary>
    public bool Connected => Array.Exists(_phones, p => p.Connected);
    /// <summary>A phone has come, gone or lost its link.</summary>
    public event Action? PhonesChanged;
    /// <summary>A camera was switched on at its phone.</summary>
    public event Action<PhoneSession>? CameraOffered;
    internal void Offered(PhoneSession phone) { CameraOffered?.Invoke(phone); Changed(); }
    internal void Changed() => StateChanged?.Invoke();

    // ---- virtual cameras ----
    /// <summary>Passes the pictures on to other apps. Assigned by MainWindow;
    /// null in checks, where they stay inside this process.</summary>
    public DesktopCamera? DesktopCamera { get; set; }

    /// <summary>Which virtual camera a phone would get now. Those that are here share out the first ones in the order of
    /// their places, whoever is switched on first. So an app that shows two of them finds them where they were yesterday,
    /// and a phone on its own is always the first camera, the one people have chosen in their meeting. A camera that is
    /// on does not change.</summary>
    internal int CameraFor(PhoneSession phone)
    {
        lock (_phonesLock)
        {
            var here = _phones.Where(p => p == phone || p is { Connected: true, CameraCapable: true }).ToList();
            if (!here.Contains(phone)) here.Add(phone);
            var left = Enumerable.Range(1, MaxPhones).Except(here.Where(p => p.CameraRequested).Select(p => p.CameraNumber));
            return here.Where(p => !p.CameraRequested)
                .OrderBy(p => Config.PairedPhones.GetValueOrDefault(p.Id)?.Camera is > 0 and var place ? place : int.MaxValue)
                .Zip(left).FirstOrDefault(x => x.First == phone).Second;
        }
    }
    internal void TakeCamera(PhoneSession phone, Action<int> take) { lock (_phonesLock) take(CameraFor(phone)); }

    private static void GiveCamera(AppConfig.PairedPhone phone, IEnumerable<AppConfig.PairedPhone> all)
    {
        if (phone.Camera == 0) phone.Camera = Enumerable.Range(1, MaxPhones).FirstOrDefault(n => all.All(p => p.Camera != n));
    }

    public event Action? StateChanged;
    public event Action<string>? Log;

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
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
    private static long NowMs() => Environment.TickCount64;

    /// <summary>Engine log lines go to the UI event AND the persistent
    /// ring-buffer file (§5.4) — a "cannot discover" report must be
    /// diagnosable after a restart, not only while the window lives.</summary>
    internal void EmitLog(string msg)
    {
        EngineLog.Write(msg);
        var handler = Log;
        handler?.Invoke(msg);
    }

    public BridgeEngine(AppConfig config, AppSettings settings)
    {
        Config = config; Settings = settings;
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

    // ---- phones that wait for an answer here ----
    /// <param name="Compare">The phone shows its code already, so the question here is about the codes.</param>
    /// <param name="Agreed">Someone at the phone has confirmed that code.</param>
    /// <param name="ByCode">It came with the right 6-digit pairing code.</param>
    /// <param name="Full">It may come in, but there is no place left.</param>
    private sealed record Knock(string Id, string Name, bool Pairing, byte[] Hello, IPEndPoint From, Link Link, long AtMs,
        bool Compare = false, bool Agreed = false, bool ByCode = false, bool Full = false);
    private readonly List<Knock> _knocks = new(); // one per phone, in the order they came; _winLock
    private readonly ConcurrentQueue<Knock> _letIn = new(); // for the receive loop, the only thread that handles a HELLO
    private const long KnockMs = 20_000;

    /// <summary>The one to ask about. A phone repeats its request every 15 s at the slowest, and one that no
    /// longer does has given up. The others wait for their turn, so that no question changes under the mouse.</summary>
    private Knock? Asking
    {
        get { lock (_winLock) { _knocks.RemoveAll(k => NowMs() - k.AtMs >= KnockMs); return _knocks.FirstOrDefault(); } }
    }
    private void Ask(Knock k)
    {
        lock (_winLock)
        {
            int at = _knocks.FindIndex(o => o.Id == k.Id);
            if (at >= 0) _knocks[at] = k;
            else if (InWindow(_pairWindows, k.Id)) _knocks.Insert(0, k); // someone has just chosen it here
            else _knocks.Add(k);
        }
    }
    private void Settled(Knock k) { lock (_winLock) _knocks.RemoveAll(o => o.Id == k.Id); }

    /// <summary>The phone that asks to connect or to pair; empty when there is none.</summary>
    public string KnockingPhoneId => Asking?.Id ?? "";
    public string KnockingPhoneName => Asking?.Name ?? "";
    /// <summary>It is not paired with this PC and wants to be.</summary>
    public bool KnockIsPairing => Asking is { Pairing: true };
    /// <summary>The question is whether both screens show the same code (Comparing), not whether to let it in.</summary>
    public bool KnockCompares => Asking is { Compare: true };
    /// <summary>There is no question: MaxPhones are connected, and one of them has to go first.</summary>
    public bool KnockIsFull => Asking is { Full: true };

    public void AcceptKnock()
    {
        if (Asking is not { Compare: false } k) return; // the codes have to be compared: AnswerCodes
        Settled(k);
        lock (_winLock) (k.Pairing ? _pairWindows : _connectWindows)[k.Id] = DateTime.UtcNow.AddSeconds(60);
        _letIn.Enqueue(k);
    }

    /// <summary>Turn it away: it stops asking until someone there taps connect again.</summary>
    public void DeclineKnock()
    {
        if (Asking is not { } k) return;
        Settled(k);
        if (k.ByCode) Config.PairCodeExpires = 0; // whoever it was may have learned the code
        Bye(k.From, "declined", k.Link);
    }

    // ---- the same six digits on both screens ----
    /// <summary>A phone that wants to pair, and the code it has to show. Agreed: confirmed here, and
    /// waiting for the same at the phone.</summary>
    public sealed record CodeQuestion(string Phone, string Code, bool Agreed);
    public CodeQuestion? Comparing =>
        Asking is { Compare: true } k ? new(k.Name, k.Link.Channel.VerifyCode, k.Link.Agreed)
        : Unconfirmed is { Link: { } link } p ? new(p.Name, link.Channel.VerifyCode, false) : null;

    /// <param name="code">The one that was on the screen: another attempt may have taken its place.</param>
    public void AnswerCodes(string code, bool same)
    {
        lock (_winLock)
        {
            if (Asking is { Compare: true } k)
            {
                if (k.Link.Channel.VerifyCode != code) return;
                if (!same) DeclineKnock();
                else
                {
                    k.Link.Agreed = true;
                    // Confirmed there already: in it comes. Otherwise its next HELLO will say so.
                    if (k.Agreed) { Settled(k); _letIn.Enqueue(k); }
                }
            }
            else if (Unconfirmed is { } p && p.Link!.Channel.VerifyCode == code)
            {
                if (same) ConfirmVerify(p); else RejectVerify(p);
            }
        }
        StateChanged?.Invoke();
    }

    /// <summary>A goodbye the phone can explain to its user. After "user", "declined" and "manual" it
    /// stays away until it is asked for again; after "asking" it goes on waiting.</summary>
    /// <param name="compare">The phone is to show its code now.</param>
    private void Bye(IPEndPoint phone, string reason, Link? link = null, bool compare = false) =>
        Send(Protocol.TypeBye, compare ? JsonBytes(new { reason, compare }) : JsonBytes(new { reason }), 0, 0, 0, phone, link);

    // ---- encrypted sessions ----
    /// <summary>One phone's channel. Whoever finds this PC may open one; a HELLO inside decides what it is worth.</summary>
    internal sealed class Link(SecureChannel channel)
    {
        public readonly SecureChannel Channel = channel;
        public volatile IPEndPoint? Addr;
        /// <summary>The address of this PC it is used with, if that is known: see UdpFrom.</summary>
        public volatile IPAddress? Here;
        public long LastMs = NowMs();
        /// <summary>The phone it has let in.</summary>
        public volatile PhoneSession? Phone;
        /// <summary>The answer that let it in, for a phone that missed it and greets again.</summary>
        public volatile byte[]? Ack;
        /// <summary>Someone here has said that the phone shows the same code.</summary>
        public volatile bool Agreed;
        /// <summary>A 3.2.0 phone shows its code only once it is in: set until someone here has compared them.</summary>
        public volatile Unverified? Unverified;
    }
    private readonly Dictionary<uint, Link> _links = new();

    private Link? LinkBySid(uint sid) { lock (_links) return _links.GetValueOrDefault(sid); }
    private Link? LinkTo(IPEndPoint addr) { lock (_links) return _links.Values.Where(l => addr.Equals(l.Addr)).MaxBy(l => l.LastMs); }
    /// <summary>The connected phone that uses this channel now.</summary>
    private static PhoneSession? PhoneOn(Link? link) => link?.Phone is { Connected: true } p && p.Link == link ? p : null;

    private void AnswerCall(uint sid, byte[] first, IPEndPoint addr)
    {
        Link? link;
        lock (_links)
        {
            long now = NowMs();
            foreach (var (id, l) in _links.ToList())
                if (PhoneOn(l) is null && now - l.LastMs > (l.Addr is null ? 15_000 : 60_000)) _links.Remove(id);
            if (_links.TryGetValue(sid, out link)) { if (!link.Channel.SameCaller(first)) return; }
            else
            {
                if (SecureChannel.Answer(sid, first) is not { } channel) return;
                if (_links.Count >= 64 && _links.Where(l => PhoneOn(l.Value) is null).MinBy(l => l.Value.LastMs) is { Value: not null } oldest)
                    _links.Remove(oldest.Key);
                _links[sid] = link = new Link(channel);
            }
        }
        try { Put(link.Channel.Second(), addr); } catch { }
    }

    // ---- a pairing nobody here has confirmed yet ----
    internal sealed record Unverified(string Id, AppConfig.PairedPhone Phone, long AtMs);
    /// <summary>The codes have to be compared here too: until then such a phone gets no sound, no
    /// camera and no key. A scanned QR code already settles who is who. Only for phones with 3.2.0:
    /// a newer one stays outside until both ends have confirmed (see Knock.Compare).</summary>
    private PhoneSession? Unconfirmed => Array.Find(_phones, p => p.AwaitingVerify);

    private void ConfirmVerify(PhoneSession phone)
    {
        if (phone.Link is not { Unverified: { } u } link) return;
        Pair(u.Id, u.Phone);
        link.Unverified = null;
        EmitLog(Loc.T($"[配对] 验证码已核对，{u.Phone.Name} 配对完成", $"[Pairing] Code confirmed, {u.Phone.Name} is paired"));
        StateChanged?.Invoke();
    }

    /// <summary>The codes differ, or nobody looked: somebody else may be on the line.</summary>
    private void RejectVerify(PhoneSession phone)
    {
        LastVerifyCode = "";
        Config.PairCodeExpires = 0; // whoever it was may have learned the code
        EmitLog(Loc.T("[配对] 验证码未通过核对，已断开", "[Pairing] The codes were not confirmed, disconnected"));
        EndSession(phone, "declined");
    }

    /// <summary>A phone that pairs once more keeps what was set on its card.</summary>
    private void Pair(string id, AppConfig.PairedPhone phone)
    {
        if (Config.PairedPhones.TryGetValue(id, out var before))
            phone = before with { Name = phone.Name, Key = phone.Key, LastSeen = phone.LastSeen, AppVersion = phone.AppVersion, ProtoVersion = phone.ProtoVersion, LastIp = phone.LastIp };
        GiveCamera(phone, Config.PairedPhones.Values);
        Config.SetPaired(id, phone);
    }
    private readonly HashSet<string> _wrongCodes = new();

    /// <summary>Unpair. The phone still holds the key, so it has to scan again or ask here.</summary>
    public void RemovePhone(string deviceId)
    {
        if (Phone(deviceId) is { } phone) Disconnect(phone);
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
            lock (_winLock)
            {
                _pairWindows[d.DeviceId] = DateTime.UtcNow.AddSeconds(120);
                // It may be waiting behind another one already: now it is its turn.
                if (_knocks.Find(k => k.Id == d.DeviceId) is { } mine) { _knocks.Remove(mine); _knocks.Insert(0, mine); }
            }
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
        foreach (var (id, pp) in Config.PairedPhones)
        {
            if (Phone(id) is { Connected: true }) continue;
            if (string.IsNullOrEmpty(pp.LastIp) || !IPAddress.TryParse(pp.LastIp, out var ip)) continue;
            var ep = new IPEndPoint(ip, Protocol.Port);
            SendDiscoverResp(ep);
            Send(Protocol.TypeBeacon, BeaconPayload(), 0, 0, 0, ep);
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
            _udp.Client.ReceiveBufferSize = 8 << 20;
            _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true); // see SourceFor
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
        PhoneSession[] phones;
        lock (_phonesLock) { phones = _phones; _phones = []; }
        foreach (var p in phones) { bool here = p.Connected; p.Gone(); if (here) p.Send(Protocol.TypeBye); }
        Running = false;
        _cts?.Cancel();
        try { _udp?.Close(); } catch { }
        PhonesChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>Per-session disconnect (B-08): end ONLY this phone's
    /// session, while the engine, discovery and the other phones go on, and
    /// it can connect again without restarting anything. Distinct
    /// from Stop(), which tears the whole service down: this BYE names its
    /// reason, so the phone stays away until someone asks for it again. After
    /// Stop() it comes back by itself, as its reconnect setting says.</summary>
    public void Disconnect(PhoneSession phone) => EndSession(phone, "user");
    private void EndSession(PhoneSession phone, string reason)
    {
        lock (_winLock) _connectWindows.Remove(phone.Id);
        phone.Gone();
        if (phone.Peer is { } to) Bye(to, reason, phone.Link);
        EmitLog(Loc.T($"[断开] 已断开与 {phone.Name} 的会话（服务与发现继续运行）", $"[Disconnected] Session with {phone.Name} ended (the service keeps running)"));
        Drop(phone);
        StateChanged?.Invoke();
    }

    private void Drop(PhoneSession phone)
    {
        lock (_phonesLock) _phones = _phones.Where(p => p != phone).ToArray();
        PhonesChanged?.Invoke();
    }

    /// <summary>Its link broke. A short dropout resumes by itself, whatever the reconnect setting says, and its card
    /// stays that long.</summary>
    internal void Lost(PhoneSession phone)
    {
        lock (_winLock) _connectWindows[phone.Id] = DateTime.UtcNow.AddSeconds(60);
        PhonesChanged?.Invoke();
    }
    private bool GivenUp(PhoneSession phone) => !phone.Connected && (DateTime.UtcNow - phone.SinceUtc).TotalSeconds > (Settings.AllowPairedAutoReconnect ? 120 : 60);

    // ---- packet helpers ----
    /// <summary>The address of this PC at which a phone looks for it. The answer comes from there too, see UdpFrom.</summary>
    private readonly ConcurrentDictionary<IPAddress, IPAddress> _askedAt = new();

    /// <returns>That address, unless the packet does not tell.</returns>
    private IPAddress? NoteAsked(IPAddress phone, IPAddress here)
    {
        // What went to everybody on the network names no address of ours, and it came from next door anyway.
        if (here.Equals(IPAddress.Any) || IPAddress.IsLoopback(here) && !IPAddress.IsLoopback(phone) || here.GetAddressBytes() is [>= 224, ..] or [.., 255]) return null;
        if (_askedAt.TryGetValue(phone, out var before) && before.Equals(here)) return here;
        if (_askedAt.Count > 500) _askedAt.Clear();
        return _askedAt[phone] = here;
    }

    /// <summary>Null: Windows chooses.</summary>
    private IPAddress? SourceFor(IPAddress to)
    {
        if (_askedAt.TryGetValue(to, out var here)) return here;
        // Nothing has come from there since the start. A private address that would go the way of everything unknown, and
        // that way is a proxy or VPN program on this PC: the network cable leads to the router, which may know it.
        if (to.GetAddressBytes() is not ([10, ..] or [172, >= 16 and < 32, ..] or [192, 168, ..] or [100, >= 64 and < 128, ..])) return null;
        uint way = UdpFrom.Adapter(to);
        return LocalAdapter() is var cable && cable != 0 && way != 0 && way != cable && way == UdpFrom.Adapter(Anywhere) ? IPAddress.Parse(LocalIp()) : null;
    }
    private static readonly IPAddress Anywhere = new([1, 1, 1, 1]);

    private bool Put(byte[] packet, IPEndPoint to, IPAddress? from = null)
    {
        if (_udp is not { } udp) return false;
        if (UdpFrom.Possible && (from ?? SourceFor(to.Address)) is { } here)
        {
            if (UdpFrom.Send(udp.Client, packet, to, here)) return true;
            _askedAt.TryRemove(to.Address, out _); // this PC has moved to another address
        }
        return udp.Send(packet, packet.Length, to) == packet.Length;
    }

    /// <summary>Only what is needed to find each other leaves this PC readable.</summary>
    internal bool Send(byte type, ReadOnlySpan<byte> payload, uint seq, ulong ts, int rateCode, IPEndPoint addr, Link? link = null)
    {
        var pkt = Protocol.Pack(type, seq, ts == 0 ? (ulong)Protocol.MonotonicUs() : ts, payload, Protocol.CodecPcm16, rateCode);
        if (type is Protocol.TypeBeacon or Protocol.TypeDiscoverResp) link = null;
        else
        {
            link ??= LinkTo(addr);
            if (link is not { Channel.Ready: true }) return false;
            pkt = link.Channel.Seal(pkt);
        }
        try { return Put(pkt, addr, link?.Here); }
        catch (Exception ex)
        {
            if (type == Protocol.TypeHelloAck)
                EmitLog($"[UDP] ACK_SEND_FAILED target={addr} error={(ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name)}");
            return false;
        }
    }

    internal static byte[] JsonBytes(object o) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o));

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
        Send(Protocol.TypeDiscoverResp, JsonBytes(resp), 0, 0, 0, addr);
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
                    Send(Protocol.TypeBeacon, payload, 0, 0, 0, broadcast);
                    Diag.Inc(DiscoveryDiag.Channel.Broadcast, DiscoveryDiag.Dir.Sent);
                    // F2 (hardening §5.3): the limited broadcast egresses
                    // only via the default-route interface. On a
                    // multi-homed PC, ALSO send each interface's directed
                    // broadcast (x.x.x.255) — the OS routes those out of
                    // the owning interface, so phones on the PC's other
                    // subnets hear us too.
                    foreach (var db in DirectedBroadcasts())
                    {
                        Send(Protocol.TypeBeacon, payload, 0, 0, 0, new IPEndPoint(db, Config.Port));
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
            Send(Protocol.TypeBeacon, payload, 0, 0, 0, ep);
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
        var remote = new IPEndPoint(IPAddress.Any, 0); var room = new byte[65536];
        while (!ct.IsCancellationRequested && Running)
        {
            // The user just said yes to a request that is already here.
            while (_letIn.TryDequeue(out var guest)) HandleHello(guest.Hello, guest.From, guest.Link);
            byte[] buffer;
            IPEndPoint addr;
            IPAddress? here;
            try
            {
                EndPoint ep = remote; var flags = SocketFlags.None;
                int n = udp.Client.ReceiveMessageFrom(room, 0, room.Length, ref flags, ref ep, out var arrival);
                buffer = room[..n];
                addr = (IPEndPoint)ep;
                here = NoteAsked(addr.Address, arrival.Address);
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
                    if (latest || link.Addr is null) { link.Addr = addr; link.Here = here; }
                    break;
                case Protocol.TypeHello: NoteOldPhone(payload, addr); continue;
                default: continue; // nobody vouches for it
            }
            var type = h.Type; var seq = h.Seq; var ts = h.TimestampUs; var rateCode = h.RateCode;
            // Without a session (this app was restarted, or the link was given up) everything but a HELLO is ignored, so
            // that the phone notices within seconds and says HELLO again. Sound still in flight after a goodbye must not open one.
            var phone = PhoneOn(link);
            if (phone is null && type is not (Protocol.TypeDiscover or Protocol.TypeHello or Protocol.TypeBye)) continue;
            if (phone is not null && type != Protocol.TypeHello) phone.Alive(addr, latest);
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
                    phone!.Heard(seq, ts, payload);
                    break;
                case Protocol.TypePing:
                    NoteSweepResponse(addr.Address);
                    phone!.Send(Protocol.TypePong, default, seq, ts);
                    if (latest)
                    {
                        var state = payload.Length == 0 ? [] : ParseJson(payload);
                        phone.SilentMic = Str(state, "mic"); phone.SilentSpeaker = Str(state, "speaker");
                    }
                    break;
                case Protocol.TypePong:
                    NoteSweepResponse(addr.Address);
                    phone!.Stats.OnPong(ts);
                    break;
                case Protocol.TypeRateReq:
                    phone!.ApplyRate(rateCode);
                    phone.Send(Protocol.TypeRateAck);
                    break;
                case Protocol.TypeRateAck:
                    phone!.RateAgreed(rateCode);
                    break;
                case Protocol.TypeBye:
                    lock (_winLock) _knocks.RemoveAll(k => k.Link == link); // changed its mind
                    if (link!.Phone is not { } left || left.Link != link) break; // also one whose link was given up already
                    EmitLog(Loc.T($"[断开] {left.Name} 已停止，等待重新连接…", $"[Disconnected] {left.Name} stopped, waiting for it to come back…"));
                    // The codes did not match, or nobody confirmed them: the phone kept no key.
                    if (Str(ParseJson(payload), "reason") == "cancelled")
                    {
                        if (!left.AwaitingVerify) Config.SetPaired(left.Id, null); // else nothing was stored yet
                        LastVerifyCode = "";
                    }
                    left.Gone();
                    Drop(left);
                    StateChanged?.Invoke();
                    break;
                case Protocol.TypeVideoConfig: phone!.OnCameraConfig(payload); break;
                case Protocol.TypeVideoData: phone!.OnCameraPacket(payload); break;
                case Protocol.TypeVideoCtrl: phone!.OnCameraControl(payload); break;
            }
        }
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
        if (PhoneOn(link) is { } already && link.Ack is { } again)
        {
            Send(Protocol.TypeHelloAck, again, 0, 0, already.RateCode, addr, link);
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
        var here = Phone(phoneId);
        bool renew = here is { Connected: true } && (known || scanned); // its app restarted within our timeout
        var action = PairingPolicy.DecideHelloAuth(phoneId, known, scanned, codeFits,
            Config.PairedPhones.Count > 0, tofuOpen && !Connected,
            InWindow(_pairWindows, phoneId),
            InWindow(_connectWindows, phoneId) || renew,
            Settings.AllowPairedAutoReconnect);
        // It can show the code before it is in, and says whether its user has confirmed it. So there is
        // one question at each end and nothing in between: once both have agreed, it is in and paired.
        bool compares = info.TryGetValue("compare", out var compareEl) && compareEl.ValueKind is JsonValueKind.True or JsonValueKind.False;
        bool byCodes = compares && !scanned && !known && phoneId.Length != 0 && (action == PairingPolicy.Action.Pair || code.Length == 0);
        if (byCodes)
        {
            bool agreed = compareEl.ValueKind == JsonValueKind.True;
            if (!agreed || !link.Agreed)
            {
                bool news; lock (_winLock) news = !_knocks.Exists(k => k.Link == link);
                if (news) EmitLog($"[{Loc.T("配对", "Pairing")}] COMPARE_CODES source={addr}");
                Ask(new Knock(phoneId, phoneName.Length != 0 ? phoneName : Loc.Tr("未知手机"), true, payload, addr, link, NowMs(), Compare: true, agreed, codeFits));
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
            bool ask = !known || Settings.ReconnectMode == "ask";
            if (ask)
                Ask(new Knock(phoneId, phoneName.Length != 0 ? phoneName : known ? own!.Name : Loc.Tr("未知手机"),
                    !known, payload, addr, link, NowMs()));
            Bye(addr, ask ? "asking" : "manual", link);
            StateChanged?.Invoke();
            return;
        }
        if (here is not { Connected: true } && _phones.Count(p => p.Connected) >= MaxPhones)
        {
            // It goes on asking, and gets in as soon as another one leaves.
            Ask(new Knock(phoneId, phoneName, !known, payload, addr, link, NowMs(), Full: true));
            Bye(addr, "asking", link);
            StateChanged?.Invoke();
            return;
        }
        if (here is { Connected: true } && !renew && here.Peer is { } before && !before.Equals(addr)) Bye(before, "user", here.Link);
        lock (_winLock) { _pairWindows.Remove(phoneId); _connectWindows.Remove(phoneId); _knocks.RemoveAll(k => k.Id == phoneId); }
        var phone = here ?? new PhoneSession(this, phoneId);
        phone.Arrive(phoneName.Length != 0 ? phoneName : "?", info, addr, link, renew);
        var paired = new AppConfig.PairedPhone
        { Name = phone.Name, Key = link.Channel.PairKey, LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
          AppVersion = phone.AppVersion, ProtoVersion = Math.Max(0, phone.ProtoVersion),
          LastIp = addr.Address.ToString() };
        if (action == PairingPolicy.Action.Pair && !scanned && !byCodes) link.Unverified = new Unverified(phoneId, paired, NowMs());
        var ack = new Dictionary<string, object?>
        {
            ["app"] = "PhoneAudioBridge", ["kind"] = "hello_ack",
            ["rate"] = Protocol.RateHz(phone.RateCode), ["codec"] = "pcm16",
            ["deviceId"] = Config.DeviceId, ["name"] = Environment.MachineName, ["os"] = "Windows",
            ["appVersion"] = Protocol.AppVersion, ["protoVersion"] = Protocol.ProtoVersion,
            ["caps"] = new[] { Protocol.CapCamera, Protocol.CapCameraOffer, Protocol.CapCameraGot },
        };
        if (action == PairingPolicy.Action.Pair)
        {
            if (scanned || byCodes) Pair(phoneId, paired);
            if (scanned) ack["proof"] = link.Channel.Prove(Config.Token, "pc");
            ack["pair"] = true;
            // A phone with 3.2.0 asks its user about the code only now.
            LastVerifyCode = compares ? "" : link.Channel.VerifyCode; LastPairUtc = DateTime.UtcNow;
            LastPairPhone = phone.Name;
            LastEvent = Loc.F("已和 {0} 配对", "Paired with {0}", phone.Name);
            EmitLog(Loc.T($"[配对] PAIR_ACCEPTED source={addr}", $"[Pairing] PAIR_ACCEPTED source={addr}")
                + (compares ? "" : Loc.T("，请核对手机和电脑上的验证码", ", compare the codes on the phone and this PC")));
        }
        else if (Config.PairedPhones.TryGetValue(phoneId, out var pp))
        {
            pp.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            pp.LastIp = addr.Address.ToString(); // v2.2.3 FB-6: learned for the sweep
            if (phone.AppVersion.Length > 0) pp.AppVersion = phone.AppVersion;
            if (phone.ProtoVersion >= 0) pp.ProtoVersion = phone.ProtoVersion;
            GiveCamera(pp, Config.PairedPhones.Values);
            Config.Save();
            ack["proof"] = link.Channel.Prove(pp.Key, "pc");
        }
        if (phone.VersionMismatch)
            EmitLog(Loc.T("[版本] 版本不一致：", "[Version] Versions differ: ") + Loc.F("手机端 {0}（协议 {1}），本机 {2}（协议 {3}）", "phone {0} (protocol {1}), this PC {2} (protocol {3})",
                phone.AppVersion.Length > 0 ? phone.AppVersion : Loc.Tr("未知"), phone.ProtoVersion, Protocol.AppVersion, Protocol.ProtoVersion));
        link.Ack = JsonBytes(ack);
        if (!phone.Send(Protocol.TypeHelloAck, link.Ack))
        {
            // The receive path may still be fine; do not claim we replied.
            phone.Gone();
            if (here is not null) PhonesChanged?.Invoke();
            StateChanged?.Invoke();
            return;
        }
        if (here is null) lock (_phonesLock) _phones = [.. _phones, phone];
        EmitLog($"[{Loc.T("连接", "Connection")}] HELLO_ACK_SENT target={addr}");
        EmitLog(Loc.T($"[连接] 手机 {phone.Name} ({addr.Address}) 已连接，{Protocol.RateHz(phone.RateCode)} Hz", $"[Connection] {phone.Name} ({addr.Address}) connected, {Protocol.RateHz(phone.RateCode)} Hz"));
        DesktopCamera?.List(_phones.Where(p => p is { Connected: true, CameraCapable: true }).Select(p => p.CameraNumber).DefaultIfEmpty(1).Max());
        PhonesChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private void AdaptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Running)
        {
            try { Task.Delay(1000, ct).Wait(ct); } catch { break; }
            if (!Running) break;
            foreach (var p in _phones)
            {
                p.Tick();
                if (p.AwaitingVerify && p.Link?.Unverified is { } late && NowMs() - late.AtMs > 120_000) RejectVerify(p);
                else if (GivenUp(p)) Drop(p);
            }
            // Periodic paired poke (§5.1): stored-IP attempts are no
            // longer only a manual button — a paired phone that comes
            // online later is retried every ~15 s.
            if (Config.PairedPhones.Keys.Any(id => Phone(id) is not { Connected: true }) &&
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
            StateChanged?.Invoke();
        }
    }

    /// <summary>The sample rate fixed in Settings. Null: each phone gets what its network carries.</summary>
    internal int? LockedRate => Settings.SampleRatePreference != "auto" && int.TryParse(Settings.SampleRatePreference, out var hz) ? Protocol.RateCodeForHz(hz) : null;

    /// <summary>Called when the user changes the sample-rate preference in Settings.</summary>
    public void ApplyRatePreference() { if (LockedRate is { } code) foreach (var p in _phones) p.ApplyRate(code); }

    internal static Dictionary<string, JsonElement> ParseJson(byte[] payload)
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
    internal static string Str(Dictionary<string, JsonElement> d, string key) =>
        d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string _localIp = "127.0.0.1";
    private static string[] _localIps = [];
    private static long _localIpUntilMs;
    private static uint _localAdapter;
    /// <summary>Where a phone on the same network reaches this PC. The default route cannot tell:
    /// with a VPN or proxy adapter it leads to an address that exists only inside this PC, and
    /// the pairing QR code would send the phone there.</summary>
    public static string LocalIp() { ReadLocalIps(); return _localIp; }
    /// <summary>The adapter with that address, or 0 when it is only a virtual one.</summary>
    private static uint LocalAdapter() { ReadLocalIps(); return _localAdapter; }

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
                        select (Ip: own.Address.ToString(), Name: (ni.Name + " " + ni.Description).ToLowerInvariant(),
                            Adapter: real && routed ? (uint)ip.GetIPv4Properties().Index : 0)).ToList();
            _localIp = all.Count > 0 ? all[0].Ip : "127.0.0.1";
            _localAdapter = all.Count > 0 ? all[0].Adapter : 0;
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
