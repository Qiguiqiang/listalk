using System.Net;
using System.Text.Json;

namespace LisTalkCam;

/// <summary>
/// One phone that is connected, or was a moment ago: who it is, how its link does, its sound and, in
/// CameraSession.cs, its camera. Every phone has switches, devices, a sample rate and a virtual camera of its own,
/// and none of them minds what the others do. When a link breaks the object stays for a minute or two, so that a
/// phone that comes back finds everything the way it was.
/// </summary>
public sealed partial class PhoneSession
{
    private readonly BridgeEngine _engine;

    internal PhoneSession(BridgeEngine engine, string id)
    {
        _engine = engine; Id = id;
        RateCode = engine.LockedRate ?? Protocol.Rate48k;
        Loop.Log += msg => engine.EmitLog($"{msg} · {Name}");
    }

    public string Id { get; }
    public string Name { get; private set; } = "?";
    public bool Connected { get; internal set; }
    /// <summary>When it got in or, if it is not connected, when its link broke.</summary>
    public DateTime SinceUtc { get; internal set; }
    /// <summary>Where it is now.</summary>
    public IPEndPoint? Peer { get; private set; }
    internal BridgeEngine.Link? Link { get; private set; }

    // ---- what its HELLO says ----
    public string AppVersion { get; private set; } = "";
    public int ProtoVersion { get; private set; } = -1; // -1 = not reported
    /// <summary>It is of another protocol or another x.y line than this PC. Sound still works; the window has to
    /// say so and name the end to update.</summary>
    public bool VersionMismatch => Connected && (ProtoVersion != Protocol.ProtoVersion || !Protocol.SameLine(AppVersion, Protocol.AppVersion));
    /// <summary>How loud this PC is on the phone, 0 to 1. The value lives there, so the slider here starts from it.
    /// -1 = not reported: a phone that has just been paired starts with its own usual value.</summary>
    public double SpeakerVolume { get; private set; } = -1;

    // ---- its link ----
    public readonly LinkStats Stats = new();
    public readonly JitterBuffer Jb = new();
    public int RateCode { get; private set; }
    private DateTime _lastRxUtc, _pendingSinceUtc;
    private uint _txSeq, _pingSeq;
    private int _pendingRate = -1, _goodWindows;

    /// <summary>Let in, or back in.</summary>
    /// <param name="renew">Its app was restarted before this end had noticed.</param>
    internal void Arrive(string name, Dictionary<string, JsonElement> info, IPEndPoint addr, BridgeEngine.Link link, bool renew)
    {
        if (!renew) { Jb.Reset(); Stats.ResetSequence(); SinceUtc = DateTime.UtcNow; }
        if (CameraRequested && !addr.Equals(Peer)) StopVideo();
        Name = name; Link = link; Peer = addr; link.Phone = this;
        SilentMic = SilentSpeaker = "";
        AppVersion = BridgeEngine.Str(info, "appVersion");
        ProtoVersion = info.TryGetValue("protoVersion", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv) ? pv : -1;
        SpeakerVolume = info.TryGetValue("speakerVolume", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var sv) ? Math.Clamp(sv, 0, 1) : -1;
        CameraCapable = info.TryGetValue("caps", out var caps) && caps.ValueKind == JsonValueKind.Array
            && caps.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() == Protocol.CapCamera);
        if (_engine.LockedRate is null && info.TryGetValue("rate", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var hz))
            ApplyRate(Protocol.RateCodeForHz(hz));
        _lastRxUtc = DateTime.UtcNow;
        Connected = true;
    }

    /// <summary>
    /// A packet of its own has come in. Only the phone can seal one, so the newest tells where it is: when it roams
    /// to another mesh node or from Wi-Fi to its VPN, the sound follows it there instead of going to the old address.
    /// </summary>
    internal void Alive(IPEndPoint addr, bool latest)
    {
        if (latest && !addr.Equals(Peer))
        {
            _engine.EmitLog(Loc.T($"[漫游] {Name} 的地址已变更 {Peer?.Address} → {addr.Address}，发送目标已跟随", $"[Roaming] {Name} moved from {Peer?.Address} to {addr.Address}, following it"));
            Peer = addr;
        }
        _lastRxUtc = DateTime.UtcNow;
    }

    internal bool Send(byte type, ReadOnlySpan<byte> payload = default, uint seq = 0, ulong ts = 0, int? rateCode = null) =>
        Peer is { } to && Link is { } link && _engine.Send(type, payload, seq, ts, rateCode ?? RateCode, to, link);

    /// <summary>Once a second.</summary>
    internal void Tick()
    {
        Loop.Evaluate();
        TickCamera();
        Jb.TargetMs = Stats.JitterMs > 0 ? (int)Math.Clamp(Stats.JitterMs * 2.5, 20, 60) : 30;
        bool fresh = Stats.RollWindow();
        if (!Connected) return;
        Send(Protocol.TypePing, PingPayload(), ++_pingSeq);
        if ((DateTime.UtcNow - _lastRxUtc).TotalSeconds > 5)
        {
            _engine.EmitLog(Loc.T($"[重连] 5 秒没有收到 {Name} 的数据，标记断开，等待手机自动重连…", $"[Reconnecting] Nothing from {Name} for 5 seconds, waiting for it to reconnect…"));
            Gone();
            _engine.Lost(this);
            return;
        }
        if (_engine.LockedRate is not null) return;
        if (fresh && _pendingRate < 0)
        {
            (string act, int code, _goodWindows) = RatePolicy.DecideRate(RateCode, Stats.LossPct, Stats.JitterMs, _goodWindows);
            if (act != "none")
            {
                _pendingRate = code; _pendingSinceUtc = DateTime.UtcNow;
                Send(Protocol.TypeRateReq, rateCode: code);
                _engine.EmitLog(Loc.T($"[自适应] {Name} loss={Stats.LossPct:F1}% jitter={Stats.JitterMs:F1}ms → 申请采样率 {Protocol.RateHz(code)} Hz", $"[Adaptive] {Name} loss={Stats.LossPct:F1}% jitter={Stats.JitterMs:F1}ms → asking for {Protocol.RateHz(code)} Hz"));
            }
        }
        if (_pendingRate >= 0 && (DateTime.UtcNow - _pendingSinceUtc).TotalSeconds > 1.5) RateAgreed(_pendingRate);
    }

    internal void RateAgreed(int code) { if (code == _pendingRate) { ApplyRate(code); _pendingRate = -1; } }
    internal void ApplyRate(int code)
    {
        if (code == RateCode) return;
        RateCode = code;
        Loop.Reset(); // its history is in samples of this rate
        Stats.ResetSequence(); Jb.Reset();
        _engine.EmitLog(Loc.T($"[自适应] {Name} 的采样率切换为 {Protocol.RateHz(code)} Hz", $"[Adaptive] {Name} is now at {Protocol.RateHz(code)} Hz"));
    }

    /// <summary>The link is broken or has been ended.</summary>
    internal void Gone()
    {
        StopVideo();
        Connected = false; SinceUtc = DateTime.UtcNow;
        Jb.Reset(); _pendingRate = -1;
    }

    // ---- a pairing nobody here has confirmed yet, see BridgeEngine.Unverified ----
    public bool AwaitingVerify => Connected && Link?.Unverified is not null;

    // ---- what it does for this PC. The choices made on its card stay with the phone ----
    private AppConfig.PairedPhone? Saved => _engine.Config.PairedPhones.GetValueOrDefault(Id);

    public bool MicOn
    {
        get => Saved?.Mic ?? _engine.Settings.MicToPc;
        set { if (Saved is { } mine) { mine.Mic = value; _engine.Config.Save(); } }
    }
    public bool SpeakerOn
    {
        get => Saved?.Speaker ?? _engine.Settings.PcToPhone;
        set { if (Saved is { } mine) { mine.Speaker = value; _engine.Config.Save(); } }
    }

    /// <summary>The devices chosen for its microphone and its loudspeaker. Null: the best one there is.</summary>
    public string? OutputId => Saved?.OutputDeviceId ?? _engine.Config.OutputDeviceId;
    public string? InputId => Saved?.InputDeviceId ?? _engine.Config.InputDeviceId;
    /// <summary>With a single phone the choice is the usual one, which phones to come start with as well.</summary>
    public void Choose(AudioDeviceInfo device, bool input)
    {
        var config = _engine.Config;
        bool usual = config.PairedPhones.Count <= 1;
        if (usual && input) { config.InputDeviceId = device.Id; config.InputIsLoopback = device.IsLoopback; }
        else if (usual) config.OutputDeviceId = device.Id;
        if (Saved is { } mine)
        {
            string? own = usual ? null : device.Id;
            if (input) mine.InputDeviceId = own; else mine.OutputDeviceId = own;
        }
        config.Save();
    }

    /// <summary>Set by the audio side while there is no device to play its sound to, or to record sound for it.</summary>
    public volatile bool NoPlayback, NoCapture;
    /// <summary>What the phone says about its microphone and loudspeaker: "" when they take part, else "off",
    /// "muted", "paused" (another app plays), "call" or "taken". It hears the same from here with every PING.</summary>
    public string SilentMic { get; internal set; } = "";
    public string SilentSpeaker { get; internal set; } = "";

    private byte[] PingPayload()
    {
        bool paused = _engine.Paused;
        string mic = !MicOn ? "off" : paused ? "paused" : NoPlayback ? "no_device" : "";
        string speaker = !SpeakerOn ? "off" : paused ? "paused" : Loop.LoopDetected ? "loop" : NoCapture ? "no_device" : "";
        if (mic.Length + speaker.Length == 0) return [];
        var state = new Dictionary<string, string>();
        if (mic.Length != 0) state["mic"] = mic;
        if (speaker.Length != 0) state["speaker"] = speaker;
        return BridgeEngine.JsonBytes(state);
    }

    // ---- sound ----
    /// <summary>Does this phone's own sound come back in what is sent to it?</summary>
    public readonly LoopDetector Loop = new();
    internal readonly PhoneSound Sound = new();
    private long _listenedMs, _playedMs;
    private readonly object _listening = new(), _playing = new(); // for the moment in which it changes from one device to another

    /// <summary>How loud the sound is that gets through right now, 0 to 1. Without any the meters rest at 0: a device that
    /// falls silent stops calling, and the last level must not stand there for ever.</summary>
    public double MicLevel => Environment.TickCount64 - Volatile.Read(ref _listenedMs) < 250 ? Stats.LevelOut : 0;
    public double SpeakerLevel => Environment.TickCount64 - Volatile.Read(ref _playedMs) < 250 ? Stats.LevelIn : 0;
    private static double Meter(double before, double rms) => Math.Max(Math.Min(1, rms * 3), before * 0.72);

    internal void Heard(uint seq, ulong ts, byte[] pcm)
    {
        if (AwaitingVerify) return;
        Stats.OnAudioRx(seq, ts);
        Jb.Push(seq, pcm);
        Loop.FeedMicFrame(pcm);
    }

    /// <summary>Puts the next 10 ms of its microphone into Sound, for the device that plays them.</summary>
    internal void Listen(long nowMs)
    {
        var pcm = Connected && !_engine.Paused && MicOn ? Jb.Pop() : null;
        lock (_listening) Stats.LevelOut = Meter(Stats.LevelOut, Sound.Receive(pcm, nowMs));
        Volatile.Write(ref _listenedMs, nowMs);
    }

    /// <summary>Sends 10 ms of this PC's sound.</summary>
    /// <returns>Whether they left for the phone: the meter must not move for sound that goes nowhere.</returns>
    internal bool Play(short[] block, double rms, long nowMs)
    {
        if (!Connected || _engine.Paused || !SpeakerOn || AwaitingVerify) return false;
        int rate = RateCode;
        byte[] pcm;
        lock (_playing) pcm = Sound.ForPhone(block, Protocol.RateHz(rate));
        // The detector goes on listening while a loop is found, but the sound does not go out.
        Loop.FeedSpeakerFrame(pcm);
        if (Loop.LoopDetected) return false;
        Stats.Tx++;
        Stats.LevelIn = Meter(Stats.LevelIn, rms);
        Volatile.Write(ref _playedMs, nowMs);
        return Send(Protocol.TypeAudio, pcm, ++_txSeq, rateCode: rate);
    }

    /// <summary>Turns this PC up or down on the phone. It is the value of the slider there, so both show the same.</summary>
    public void SendVolume(int percent)
    {
        SpeakerVolume = Protocol.GainForPercent(percent);
        if (Connected) Send(Protocol.TypeSetVolume, BridgeEngine.JsonBytes(new Dictionary<string, object?> { ["speakerVolume"] = SpeakerVolume }));
    }
}
