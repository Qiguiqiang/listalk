using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AirBridge;

/// <summary>Interactive local preview. A fresh phone approval is required for each sharing session.</summary>
public partial class VideoPreviewWindow : Window
{
    private readonly BridgeEngine _engine;
    private readonly DispatcherTimer _timer;
    private WriteableBitmap? _bitmap;
    private long _renewAt, _lastFresh;
    private long _shownIndex = -1;

    /// <summary>Parameterless ctor for the XAML runtime loader / designer;
    /// production code uses the engine-taking ctor below.</summary>
    public VideoPreviewWindow() : this(new BridgeEngine(AppConfig.Load(), AppSettings.Load()))
    {
    }

    public VideoPreviewWindow(BridgeEngine engine)
    {
        _engine = engine;
        InitializeComponent();
        Loc.ApplyTo(this); // static XAML strings -> selected language (board item #2)
        Opened += (_, _) => Loc.ApplyTo(this); // ctor walk is partial pre-show (see MainWindow)
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => RefreshFrame();
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _bitmap?.Dispose(); _bitmap=null; };
    }

    /// <summary>Pull the engine's newest decoded frame into the bitmap.
    /// Called by the 33 ms timer; also callable directly (tests).</summary>
    public void RefreshFrame()
    {
        var img = this.FindControl<Image>("img");
        var placeholder = this.FindControl<TextBlock>("placeholder");
        var status = this.FindControl<TextBlock>("status");
        if(_engine.CameraRequested && Environment.TickCount64>=_renewAt){
            _renewAt=Environment.TickCount64+2000; _engine.RenewVideoRequest();
        }
        if((!_engine.CameraRequested || Environment.TickCount64-_lastFresh>1500) && _bitmap!=null){
            if(img!=null)img.Source=null; _bitmap.Dispose(); _bitmap=null;
            if(placeholder!=null)placeholder.IsVisible=true;
        }
        if (_engine.TryGetLatestVideoFrame(_shownIndex, out var bgra, out int w, out int h, out long index)
            && bgra is not null)
        {
            _shownIndex = index; _lastFresh=Environment.TickCount64;
            if (_engine.CurrentVideoConfig is {} c)
                bgra = CameraOrientation.Apply(bgra, ref w, ref h, c.Rotation, c.Mirrored);
            if (_bitmap is null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Opaque);
                if (img is not null) img.Source = _bitmap;
            }
            using (var fb = _bitmap.Lock())
            {
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
                }
            }
            img?.InvalidateVisual(); // WriteableBitmap has no Invalidate of its own
            if (placeholder is not null) placeholder.IsVisible = false;
        }
        if (status is not null)
        {
            var cfg = _engine.CurrentVideoConfig;
            status.Text = cfg is null
                ? _engine.CameraStatus
                : Loc.F("解码 {0} 帧 · {1}x{2}@{3} · 旋转 {4}°{5} · 丢帧 {6}",
                        "Decoded {0} frames · {1}x{2}@{3} · rotation {4}°{5} · dropped {6}",
                        _engine.VideoFramesDecoded, cfg.Width, cfg.Height, cfg.Fps, cfg.Rotation,
                        cfg.Mirrored ? Loc.T(" · 已镜像", " · mirrored") : "", _engine.VideoFramesDropped);
        }
    }
}
