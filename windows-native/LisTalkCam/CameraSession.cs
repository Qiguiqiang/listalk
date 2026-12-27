using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace LisTalkCam;

/// <summary>One stream's parameters, from VIDEO_CONFIG. The pictures come the way the sensor sees them; Rotation and
/// Mirrored say how to show them.</summary>
public sealed record VideoStreamConfig(int Width, int Height, int Fps, int Rotation, bool Mirrored, string LensFacing);

// A phone's camera: asking for it, putting its pictures together and passing them on.
public sealed partial class PhoneSession
{
    private volatile string _cameraRequest = "", _cameraStream = "";
    private readonly ConcurrentQueue<(byte[] Part, long AtMs)> _cameraQueue = new();
    private readonly AutoResetEvent _cameraWork = new(false);
    private long _cameraAskedMs, _cameraRenewedMs, _cameraFpsMark, _cameraOnMs;
    private volatile bool _cameraFromPhone;
    private volatile Func<string>? _cameraNote; // a recipe, not a text: it follows a language switch
    private int _cameraNumber;

    private readonly object _frameLock = new();
    private byte[]? _latestFrame, _spareFrame; // up to 5 MB each, 30 times a second: the two take turns
    private int _latestFrameW, _latestFrameH;
    private long _latestFrameIndex;

    /// <summary>It said in HELLO that it can.</summary>
    public bool CameraCapable { get; private set; }
    public bool CameraRequested => _cameraRequest.Length != 0;
    /// <summary>The phone has opened its camera.</summary>
    public bool CameraStreaming { get; private set; }
    public VideoStreamConfig? CameraConfig { get; private set; }
    /// <summary>Pictures are arriving.</summary>
    public bool CameraLive { get { lock (_frameLock) return CameraStreaming && _latestFrame != null; } }
    /// <summary>Pictures in the last second.</summary>
    public int CameraFps { get; private set; }
    public long FramesDecoded { get; private set; }
    public long FramesDropped { get; private set; }
    /// <summary>Raised on a thread of the camera's own.</summary>
    public event Action? FrameArrived;

    /// <summary>The virtual camera other apps find it under: 1 is "LisTalkCam", 2 is "LisTalkCam 2". 0: all are taken.</summary>
    public int CameraNumber => CameraRequested ? _cameraNumber : _engine.CameraFor(this);

    /// <summary>What is going on, or why the camera last went off. Empty when there is nothing to say.</summary>
    public string CameraStatus =>
        !CameraRequested ? _cameraNote?.Invoke() ?? "" :
        CameraLive ? "" :
        CameraStreaming && Environment.TickCount64 - _cameraOnMs > 6000 ? Loc.T("手机的摄像头已经打开，但画面传不过来。让手机离路由器近一点，或者换个 Wi-Fi 试试", "The phone's camera is on, but its picture does not get through. Move the phone closer to the router, or try another Wi-Fi") :
        CameraStreaming || _cameraFromPhone ? Loc.T("手机正在打开摄像头…", "The phone is opening its camera…") :
        Loc.T("请在手机上点「允许」。没看到提示的话，先在手机上打开听说看", "Tap Allow on the phone. If nothing shows up there, open LisTalkCam on it first");

    public bool StartVideo()
    {
        if (!Connected || !CameraCapable)
        {
            _cameraNote = () => Loc.T("请先连接手机，并把手机上的听说看更新到最新版", "Connect a phone with the latest LisTalkCam first");
            return false;
        }
        if (AwaitingVerify) { _cameraNote = () => Loc.T("请先核对验证码", "Compare the codes first"); return false; }
        StopVideo();
        string id = Guid.NewGuid().ToString("N");
        _cameraAskedMs = Environment.TickCount64;
        _engine.TakeCamera(this, number => { _cameraNumber = number; _cameraRequest = id; });
        _engine.DesktopCamera?.List(_cameraNumber);
        new Thread(() => VideoLoop(id)) { IsBackground = true, Name = "Phone camera" }.Start();
        return RenewVideoRequest();
    }

    /// <summary>Once a second: keep the request alive, and give up when nobody answers it.</summary>
    private void TickCamera()
    {
        CameraFps = (int)(FramesDecoded - _cameraFpsMark); _cameraFpsMark = FramesDecoded;
        if (!CameraRequested) return;
        long now = Environment.TickCount64;
        if (!CameraStreaming && now - _cameraAskedMs > 60_000)
            EndCamera(() => Loc.T("手机一直没有回应，已取消", "The phone did not answer, so the request was cancelled"));
        else if (now - _cameraRenewedMs >= 2000) RenewVideoRequest();
    }
    private void EndCamera(Func<string> why) { StopVideo(); _cameraNote = why; _engine.Changed(); }

    private bool RenewVideoRequest()
    {
        _cameraRenewedMs = Environment.TickCount64;
        var ask = new JsonObject { ["action"] = "request", ["request"] = _cameraRequest };
        if (_cameraNumber > 1) ask["camera"] = DesktopCamera.NameOf(_cameraNumber); // the phone says which one to choose
        return Send(Protocol.TypeVideoCtrl, BridgeEngine.JsonBytes(ask));
    }

    public void StopVideo()
    {
        string id = _cameraRequest;
        lock (_frameLock)
        {
            _cameraRequest = _cameraStream = "";
            CameraConfig = null; CameraStreaming = false; _latestFrame = _spareFrame = null;
        }
        _cameraFromPhone = false; _cameraNote = null;
        _cameraWork.Set(); // its thread ends
        if (id.Length == 0) return;
        Send(Protocol.TypeVideoCtrl, BridgeEngine.JsonBytes(new JsonObject { ["action"] = "stop", ["request"] = id }));
        _engine.DesktopCamera?.Stop(_cameraNumber);
    }

    internal void OnCameraControl(byte[] payload)
    {
        var o = BridgeEngine.ParseJson(payload); var action = BridgeEngine.Str(o, "action");
        if (action == "offer") { AcceptOffer(); return; }
        if (action != "state" || !CameraRequested || BridgeEngine.Str(o, "request") != _cameraRequest) return;
        if (o.TryGetValue("streaming", out var el) && el.ValueKind == JsonValueKind.True) return;
        var reason = BridgeEngine.Str(o, "reason");
        if (reason != "awaiting_phone_approval") EndCamera(() => EndText(reason));
    }

    /// <summary>The camera was switched on at the phone. Our request is the answer to
    /// that tap; the phone opens its camera for it without asking a second time.</summary>
    private void AcceptOffer()
    {
        if (CameraRequested) { RenewVideoRequest(); return; } // the offer repeats until the phone sees a request
        if (!CameraCapable || !StartVideo()) return;
        _cameraFromPhone = true;
        _engine.EmitLog(Loc.T($"[摄像头] {Name} 在手机上打开了摄像头", $"[Camera] Switched on at {Name}"));
        _engine.Offered(this);
    }

    private static string EndText(string reason) => reason switch
    {
        "" => Loc.T("手机上关闭了摄像头", "The camera was switched off on the phone"),
        "declined" => Loc.T("手机上选择了拒绝", "Not allowed on the phone"),
        "no_permission" => Loc.T("手机没有给听说看相机权限", "LisTalkCam has no camera permission on the phone"),
        "left_app" => Loc.T("手机离开了听说看，摄像头已自动关闭", "The phone left LisTalkCam, so its camera went off"),
        "moved" => Loc.T("手机改为共享给另一台电脑", "The phone is now sharing with another PC"),
        "camera_in_use" => Loc.T("手机的摄像头正被其他应用占用", "Another app is using the phone camera"),
        "no_camera" => Loc.T("这台手机没有可用的摄像头", "This phone has no usable camera"),
        "camera_error" => Loc.T("手机的摄像头打开失败，请再试一次", "The phone could not open its camera. Try again"),
        // The phone adds the cause after a colon.
        _ => Loc.F("手机的摄像头打开失败，请再试一次（{0}）", "The phone could not open its camera. Try again ({0})", reason.Replace("camera_error: ", "")),
    };

    internal void OnCameraConfig(byte[] payload)
    {
        var o = BridgeEngine.ParseJson(payload); string id = BridgeEngine.Str(o, "request"), stream = BridgeEngine.Str(o, "streamId");
        int N(string k) => o.TryGetValue(k, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : 0;
        int w = N("width"), h = N("height"), fps = N("fps"), rot = N("rotation");
        if (BridgeEngine.Str(o, "codec") != "mjpeg" || !Guid.TryParse(stream, out _) || w is < 160 or > 1280 || h is < 120 or > 960 || fps is < 1 or > 30 || rot is not (0 or 90 or 180 or 270)) return;
        lock (_frameLock)
        {
            if (id.Length == 0 || id != _cameraRequest || _cameraStream == stream) return;
            CameraConfig = new VideoStreamConfig(w, h, fps, rot, o.TryGetValue("mirrored", out var m) && m.ValueKind == JsonValueKind.True, BridgeEngine.Str(o, "lensFacing"));
            _cameraStream = stream;
            if (!CameraStreaming) _cameraOnMs = Environment.TickCount64;
            CameraStreaming = true;
        }
        _engine.Changed();
    }

    internal void OnCameraPacket(byte[] packet)
    {
        string id = _cameraRequest;
        if (id.Length != 32 || !CameraStreaming || packet.Length is < 43 or > 1450 || _cameraQueue.Count >= 600 || !packet.AsSpan(0, 32).SequenceEqual(Encoding.ASCII.GetBytes(id))) return;
        _cameraQueue.Enqueue((packet[32..], ArrivedMs()));
        _cameraWork.Set();
    }

    // Not TickCount64: that one moves in steps of 16 ms, longer than most pictures take. The phone was told 0 or 16,
    // thought the way now fast, now slow, and its picture went from sharp to coarse and back.
    private static long ArrivedMs() => Protocol.MonotonicUs() / 1000;

    /// <summary>Works for one request, on a thread of its own: one phone's pictures must not wait for another's.</summary>
    private void VideoLoop(string id)
    {
        while (_cameraQueue.TryDequeue(out _)) { }
        var reasm = new VideoReassembler(maxBytes: 250000);
        string stream = ""; int dropped = 0, done = -1, lost = 0;
        while (_cameraRequest == id)
        {
            string current = _cameraStream; var config = CameraConfig; // in this order: OnCameraConfig sets the stream last
            if (stream != current) { reasm.Reset(); dropped = 0; done = -1; stream = current; }
            if (_cameraQueue.TryDequeue(out var next))
            {
                if (config != null && VideoPackets.TryParseFrag(next.Part, out var f, out var d) && f.Codec == 1
                    && reasm.Offer(f.FrameId, f.FragIndex, f.FragCount, d, next.AtMs) is { } jpeg) Publish(id, config, jpeg);
            }
            else { _cameraWork.WaitOne(50); reasm.Expire(ArrivedMs()); }
            FramesDropped += reasm.DroppedFrames - dropped; lost += reasm.DroppedFrames - dropped; dropped = reasm.DroppedFrames;
            // The phone sends no more than what gets through: tell it how far this end has come.
            if (reasm.Done == done) continue;
            done = reasm.Done;
            if (done >= 0) Send(Protocol.TypeVideoCtrl, BridgeEngine.JsonBytes(new JsonObject
                { ["action"] = "got", ["request"] = id, ["picture"] = done, ["lost"] = lost, ["tookMs"] = reasm.TookMs }));
        }
    }

    private void Publish(string id, VideoStreamConfig c, byte[] jpeg)
    {
        var pixels = DecodeJpeg(jpeg, c.Width, c.Height, _spareFrame);
        if (pixels == null) { FramesDropped++; return; }
        lock (_frameLock)
        {
            if (!CameraStreaming || id != _cameraRequest || CameraConfig != c) return;
            _spareFrame = _latestFrame;
            _latestFrame = pixels; _latestFrameW = c.Width; _latestFrameH = c.Height; _latestFrameIndex++;
            _engine.DesktopCamera?.Publish(_cameraNumber, pixels, c.Width, c.Height, c);
        }
        FramesDecoded++;
        FrameArrived?.Invoke();
    }

    /// <summary>Hands over the newest picture (BGRA, width, height), if there is one after [seen]. The array is the
    /// camera's again as soon as [use] returns.</summary>
    public bool ReadFrame(ref long seen, Action<byte[], int, int> use)
    {
        lock (_frameLock)
        {
            if (_latestFrame is not { } bgra || _latestFrameIndex == seen) return false;
            seen = _latestFrameIndex;
            use(bgra, _latestFrameW, _latestFrameH);
            return true;
        }
    }

    /// <param name="into">Where to put the picture, if it has the right size.</param>
    internal static unsafe byte[]? DecodeJpeg(byte[] bytes, int w, int h, byte[]? into = null)
    {
        if (w is < 160 or > 1280 || h is < 120 or > 960 || bytes.Length is < 4 or > 250000) return null;
        try
        {
            using var data = SKData.CreateCopy(bytes); using var codec = SKCodec.Create(data);
            if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Jpeg || codec.Info.Width != w || codec.Info.Height != h) return null;
            var pixels = into?.Length == w * h * 4 ? into : new byte[w * h * 4];
            fixed (byte* p = pixels)
                return codec.GetPixels(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque), (nint)p) == SKCodecResult.Success ? pixels : null;
        }
        catch (Exception) { return null; }
    }
}
