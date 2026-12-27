using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LisTalkCam;

/// <summary>Continuous linear resampler: mono float at the rate of a device in, blocks of 10 ms at 48 kHz out.</summary>
public sealed class StreamResampler(int inRate)
{
    private readonly List<float> _buf = new();
    private double _readPos; // fractional index into _buf

    public void Push(ReadOnlySpan<float> mono)
    {
        foreach (var f in mono) _buf.Add(f);
        int drop = _buf.Count - inRate / 2; // keeps at most half a second
        if (drop <= 0) return;
        _buf.RemoveRange(0, drop);
        _readPos = Math.Max(0, _readPos - drop);
    }

    /// <summary>False when there is not enough for a whole block yet.</summary>
    public bool Read(short[] block)
    {
        double step = (double)inRate / PhoneSound.Rate;
        if (_buf.Count < _readPos + (block.Length - 1) * step + 1) return false;
        for (int i = 0; i < block.Length; i++)
        {
            double pos = _readPos + i * step;
            int at = (int)pos;
            float a = _buf[at], b = at + 1 < _buf.Count ? _buf[at + 1] : a;
            block[i] = (short)Math.Clamp((a + (b - a) * (float)(pos - at)) * 32767f, short.MinValue, short.MaxValue);
        }
        _readPos += block.Length * step;
        int whole = Math.Min((int)_readPos, _buf.Count);
        _buf.RemoveRange(0, whole);
        _readPos -= whole;
        return true;
    }
}

/// <summary>What one phone needs: the device its microphone is heard on, and the one whose sound it plays. Null:
/// it is switched off, or there is no such device.</summary>
internal sealed record AudioRoute(PhoneSession Phone, AudioDeviceInfo? Output, AudioDeviceInfo? Input);

/// <summary>
/// The sound cards of this PC, by way of WASAPI. Every device in use is opened once, however many phones share it:
/// the microphones that go to the same device are mixed, and what one device plays or records goes to every phone
/// that asks for it. A device nobody needs is closed again, so Windows shows no microphone in use for nothing.
/// </summary>
public sealed class AudioService : IDisposable
{
    private readonly BridgeEngine _engine;
    private readonly object _lifecycle = new();
    private readonly Dictionary<string, Sink> _sinks = new();
    private readonly Dictionary<string, Source> _sources = new();
    private volatile AudioRoute[] _routes = [];
    private volatile PhoneSession[] _heard = []; // all whose microphone is on
    private readonly Timer _again, _look;
    private MMDeviceEnumerator? _windows;
    private MMDeviceNotificationClient? _changes;
    private readonly HashSet<string> _told = new();
    public event Action<string>? Log;

    public AudioService(BridgeEngine engine)
    {
        _engine = engine;
        _again = new Timer(_ => { if (_routes.Length != 0) Arrange(); });
        _look = new Timer(_ => { Look(); Rearrange(); DevicesChanged?.Invoke(); });
        engine.PhonesChanged += Rearrange;
        Look();
        if (AppConfig.LeavesDevicesAlone) return;
        // A headset is plugged in, a virtual sound card installed, or Windows plays to another device from now on.
        try
        {
            void Changed(object? sender, EventArgs e) => _look.Change(700, Timeout.Infinite);
            _windows = new MMDeviceEnumerator();
            _changes = _windows.CreateNotificationClient(false);
            _changes.DeviceStateChanged += Changed;
            _changes.DeviceAdded += Changed;
            _changes.DeviceRemoved += Changed;
            _changes.DefaultDeviceChanged += Changed;
        }
        catch (Exception ex) { StartupLog.Error("AudioService.Watch", ex); }
    }

    // ---------------- the devices there are, and which one is whose ----------------

    /// <summary>As of the last look: to record from, and to play to.</summary>
    public IReadOnlyList<AudioDeviceInfo> Inputs { get; private set; } = [];
    public IReadOnlyList<AudioDeviceInfo> Outputs { get; private set; } = [];
    /// <summary>These have changed. Raised on a thread of its own.</summary>
    public event Action? DevicesChanged;

    /// <summary>Takes a moment: Windows asks every driver.</summary>
    public void Look() => (Inputs, Outputs) = Enumerate();

    /// <summary>Where this phone's microphone is heard. Null: the chosen device is gone, or nobody has chosen one and
    /// there is no virtual sound card.</summary>
    public AudioDeviceInfo? OutputFor(PhoneSession phone) => AudioRoutePolicy.Output(Outputs, phone.OutputId);

    /// <summary>Whose sound this phone plays. Null: the chosen device is gone, or there is none at all.</summary>
    public AudioDeviceInfo? InputFor(PhoneSession phone) => AudioRoutePolicy.Input(Inputs, phone.InputId,
        _engine.Phones.Append(phone).Select(OutputFor).OfType<AudioDeviceInfo>().ToList());

    /// <summary>What a phone says goes to [input] as well, so it is never sent to a phone (defect 5b).</summary>
    public bool Conflict(AudioDeviceInfo input) =>
        _engine.Phones.Any(p => p is { Connected: true, MicOn: true } && OutputFor(p) is { } output && AudioRoutePolicy.Loops(input, output));

    /// <summary>What other apps have to pick as microphone: the recording end of a virtual cable.</summary>
    public AudioDeviceInfo? MicEndOf(AudioDeviceInfo output) => Inputs.FirstOrDefault(d => AudioRoutePolicy.IsOtherEnd(d, output));

    /// <summary>The name to show. A speaker is in both lists: to play to, and to record what it plays.</summary>
    public static string Label(AudioDeviceInfo d) => d.IsLoopback ? d.Name + Loc.T("（环回）", " (Loopback)") : d.Name;

    private (List<AudioDeviceInfo> inputs, List<AudioDeviceInfo> outputs) Enumerate()
    {
        var inputs = new List<AudioDeviceInfo>();
        var outputs = new List<AudioDeviceInfo>();
        // FB-2 hardening: MMDevice COM enumeration is an external-service
        // dependency called synchronously during window construction. If it
        // throws (Windows Audio service stopped, COM failure, stack left in
        // a bad state by a driver install), return what we have (possibly
        // empty) instead of propagating into the startup path.
        try
        {
            using var en = new MMDeviceEnumerator();
            string defIn = "", defOut = "";
            try { defIn = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { }
            try { defOut = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            // Asking a device for its name walks through all its properties: once each, or the
            // window opens seconds later.
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                string id = d.ID, name = d.FriendlyName;
                if (!AudioRoutePolicy.IsTestDriver(name)) inputs.Add(new AudioDeviceInfo { Id = id, Name = name, IsLoopback = false, Score = DeviceScoring.InputScore(name), IsDefault = id == defIn });
            }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                string id = d.ID, name = d.FriendlyName;
                if (AudioRoutePolicy.IsTestDriver(name)) continue;
                outputs.Add(new AudioDeviceInfo { Id = id, Name = name, IsLoopback = false, Score = DeviceScoring.OutputScore(name), IsDefault = id == defOut });
                // The sound of the PC is what comes out of the device that Windows plays to.
                inputs.Add(new AudioDeviceInfo { Id = "loopback:" + id, Name = name, IsLoopback = true, Score = id == defOut ? 120 : DeviceScoring.InputScore("loopback"), IsDefault = id == defOut });
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke(Loc.T($"[设备] 音频设备枚举失败：{ex.Message}", $"[Devices] Could not list the audio devices: {ex.Message}"));
            StartupLog.Error("AudioService.Enumerate", ex);
        }
        return (inputs, outputs);
    }

    // ---------------- which devices are open ----------------

    private readonly object _deciding = new();
    /// <summary>Every connected phone is heard, and hears, as its card says. Call it as often as you like: nothing
    /// happens while nothing has changed. Opening a device takes a moment, so that is done on another thread.</summary>
    public void Rearrange()
    {
        lock (_deciding)
        {
            var routes = !_engine.Running || AppConfig.LeavesDevicesAlone ? [] : _engine.Phones
                .Where(p => p is { Connected: true, AwaitingVerify: false })
                .Select(p => new AudioRoute(p, p.MicOn ? OutputFor(p) : null, p.SpeakerOn ? InputFor(p) : null)).ToArray();
            if (routes.SequenceEqual(_routes)) return;
            _routes = routes;
        }
        Task.Run(Arrange);
    }

    private void Arrange()
    {
        lock (_lifecycle)
        {
            var routes = _routes;
            var loops = routes.Where(r => r.Input is { } i && routes.Any(o => o.Output is { } to && AudioRoutePolicy.Loops(i, to))).ToList();
            foreach (var r in loops)
                Say(Loc.T($"[设备] {Label(r.Input!)} 里也有手机的声音，不会再发给手机", $"[Devices] {Label(r.Input!)} also carries what the phone says, so it is not sent to the phone"));
            routes = routes.Select(r => loops.Contains(r) ? r with { Input = null } : r).ToArray();
            _heard = routes.Where(r => r.Output is not null).Select(r => r.Phone).ToArray();
            bool missing = false;
            Set(_sinks, routes.Where(r => r.Output is not null).GroupBy(r => r.Output!.Id).ToDictionary(g => g.Key, g => (g.First().Output!, g.Select(r => r.Phone).ToArray())), d => new Sink(d.Id));
            Set(_sources, routes.Where(r => r.Input is not null).GroupBy(r => r.Input!.Id).ToDictionary(g => g.Key, g => (g.First().Input!, g.Select(r => r.Phone).ToArray())), d => new Source(this, d));
            foreach (var r in _routes)
            {
                r.Phone.NoPlayback = r.Phone.MicOn && (r.Output is null || !_sinks.ContainsKey(r.Output.Id));
                r.Phone.NoCapture = r.Phone.SpeakerOn && !routes.Any(o => o.Phone == r.Phone && o.Input is { } i && _sources.ContainsKey(i.Id));
            }
            // Unplugged, taken by another program, or the audio service was restarted: it may come back.
            if (missing) _again.Change(3000, Timeout.Infinite);

            void Set<T>(Dictionary<string, T> open, Dictionary<string, (AudioDeviceInfo Device, PhoneSession[] Phones)> wanted, Func<AudioDeviceInfo, T> make) where T : Endpoint
            {
                foreach (var (id, e) in open.ToList())
                    if (!wanted.ContainsKey(id) || e.Dead) { open.Remove(id); e.Dispose(); }
                foreach (var (id, (device, phones)) in wanted)
                {
                    if (open.TryGetValue(id, out var e)) { e.Phones = phones; continue; }
                    try
                    {
                        e = make(device);
                        e.Phones = phones;
                        e.Stopped = why => { Say(Loc.T($"[设备] {device.Name} 停止了：{why}", $"[Devices] {device.Name} stopped: {why}")); _again.Change(500, Timeout.Infinite); };
                        e.Start();
                        open[id] = e;
                        lock (_told) _told.Clear();
                        Log?.Invoke(e is Sink ? Loc.T($"[设备] 手机的声音播放到：{device.Name}", $"[Devices] Sound from the phone goes to: {device.Name}")
                            : Loc.T($"[设备] 送到手机的声音来自：{device.Name}", $"[Devices] Sound for the phone comes from: {device.Name}"));
                    }
                    catch (Exception ex)
                    {
                        e?.Dispose();
                        missing = true;
                        Say(Loc.T($"[设备] {device.Name} 打不开：{ex.Message}", $"[Devices] {device.Name} could not be opened: {ex.Message}"));
                    }
                }
            }
        }
    }

    /// <summary>Trying again every few seconds must not fill the log.</summary>
    private void Say(string line)
    {
        lock (_told) if (!_told.Add(line)) return;
        Log?.Invoke(line);
    }

    public void Dispose()
    {
        try { _changes?.Dispose(); _windows?.Dispose(); } catch { }
        _look.Dispose();
        _routes = [];
        Arrange();
        _again.Dispose();
    }

    // ---------------- the devices ----------------

    private abstract class Endpoint : IDisposable
    {
        public volatile PhoneSession[] Phones = [];
        public volatile bool Dead;
        public Action<string>? Stopped;
        protected bool Closing;
        protected void OnStopped(object? sender, StoppedEventArgs e)
        {
            if (Closing) return;
            Dead = true;
            Stopped?.Invoke(e.Exception?.Message ?? "");
        }
        protected static MMDevice Find(string id) { using var en = new MMDeviceEnumerator(); return en.GetDevice(id); }
        public abstract void Start();
        public abstract void Dispose();
    }

    /// <summary>A device to play to, and the phones that are heard on it.</summary>
    private sealed class Sink : Endpoint, IWaveProvider
    {
        private readonly WasapiPlayer _out;
        private readonly short[] _mix = new short[PhoneSound.Block];
        private int _left; // samples of the block that are still to be fetched
        public WaveFormat WaveFormat { get; } = new(PhoneSound.Rate, 16, 1);

        public Sink(string id)
        {
            _out = new WasapiPlayerBuilder().WithDevice(Find(id)).WithLatency(60).WithMmcssThreadPriority("Pro Audio").Build();
            _out.PlaybackStopped += OnStopped;
        }
        public override void Start() { _out.Init(this); _out.Play(); }

        public int Read(Span<byte> buffer)
        {
            var to = MemoryMarshal.Cast<byte, short>(buffer);
            for (int done = 0; done < to.Length;)
            {
                if (_left == 0) { Next(); _left = _mix.Length; }
                int take = Math.Min(_left, to.Length - done);
                _mix.AsSpan(_mix.Length - _left, take).CopyTo(to[done..]);
                _left -= take; done += take;
            }
            return buffer.Length;
        }

        private void Next()
        {
            var phones = Phones;
            var sounds = new PhoneSound[phones.Length];
            for (int i = 0; i < phones.Length; i++) { phones[i].Listen(Environment.TickCount64); sounds[i] = phones[i].Sound; }
            MicMix.Mix(sounds, _mix);
        }

        public override void Dispose()
        {
            Closing = true;
            try { _out.Stop(); } catch { }
            try { _out.Dispose(); } catch { }
        }
    }

    /// <summary>A device to record from, or to listen in on, and the phones that play it.</summary>
    private sealed class Source : Endpoint
    {
        private readonly AudioService _all;
        private readonly WasapiRecorder _in;
        private readonly WaveFormat _format;
        private readonly StreamResampler _resampler;
        private readonly short[] _block = new short[PhoneSound.Block];

        public Source(AudioService all, AudioDeviceInfo device)
        {
            _all = all;
            var how = new WasapiRecorderBuilder().WithBufferLength(20).WithMmcssThreadPriority("Pro Audio");
            _in = (device.IsLoopback ? how.WithDevice(Find(device.Id["loopback:".Length..])).WithLoopbackCapture() : how.WithDevice(Find(device.Id))).Build();
            _format = _in.WaveFormat.AsStandardWaveFormat();
            _resampler = new StreamResampler(_format.SampleRate);
            _in.DataAvailable += OnData;
            _in.RecordingStopped += OnStopped;
        }
        public override void Start() => _in.StartRecording();

        private void OnData(ReadOnlySpan<byte> sound, AudioClientBufferFlags flags, long at, long atTime)
        {
            if (sound.IsEmpty || Closing) return;
            var mono = DecodeMono(sound, _format);
            if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(mono); // whatever is in there
            _resampler.Push(mono);
            while (_resampler.Read(_block))
            {
                long now = Environment.TickCount64;
                double sum = 0;
                foreach (short s in _block) sum += (double)s * s;
                double rms = Math.Sqrt(sum / _block.Length) / 32768;
                int players = 0; PhoneSession? player = null;
                foreach (var p in Phones)
                    if (p.Play(_block, rms, now) && p.SilentSpeaker.Length == 0) { players++; player = p; }
                // The others in the room hear these phones as well. Each removes only its own loudspeaker by itself.
                if (players > 0)
                    foreach (var p in _all._heard)
                        if (players > 1 || p != player) p.Sound.OthersPlay(_block, this, now);
            }
        }

        public override void Dispose()
        {
            Closing = true;
            _in.DataAvailable -= OnData;
            try { _in.StopRecording(); } catch { }
            try { _in.Dispose(); } catch { }
        }
    }

    internal static float[] DecodeMono(ReadOnlySpan<byte> buf, WaveFormat fmt)
    {
        int ch = Math.Max(1, fmt.Channels), size = fmt.BitsPerSample / 8;
        if (size is < 2 or > 4) return [];
        bool isFloat = size == 4 && fmt.Encoding == WaveFormatEncoding.IeeeFloat;
        var mono = new float[buf.Length / size / ch];
        for (int i = 0; i < mono.Length; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int at = (i * ch + c) * size;
                sum += isFloat ? BitConverter.ToSingle(buf[at..]) : size switch
                {
                    2 => BitConverter.ToInt16(buf[at..]) / 32768f,
                    3 => ((buf[at] | buf[at + 1] << 8 | (sbyte)buf[at + 2] << 16)) / 8388608f,
                    _ => BitConverter.ToInt32(buf[at..]) / 2147483648f,
                };
            }
            mono[i] = sum / ch;
        }
        return mono;
    }
}
