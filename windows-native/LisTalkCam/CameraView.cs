using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>The live phone picture, turned upright and fitted without
/// stretching. Draws only when a new frame arrives and only while visible.</summary>
public sealed class CameraView : Control
{
    private BridgeEngine? _engine;
    private WriteableBitmap? _bitmap;
    private int _turn, _queued;
    private bool _mirrored;
    private long _shown = -1;

    public bool HasPicture => _bitmap is not null;

    public void Attach(BridgeEngine engine)
    {
        _engine = engine;
        engine.VideoFrameArrived += OnFrame;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    public void Detach()
    {
        if (_engine is not null) _engine.VideoFrameArrived -= OnFrame;
        _engine = null;
        Clear();
    }

    /// <summary>Never leave the last picture standing once sharing has ended.</summary>
    public void Clear()
    {
        if (_bitmap is null) return;
        _bitmap.Dispose();
        _bitmap = null;
        InvalidateVisual();
    }

    // Decoder thread. At most one refresh waits, however busy the window is.
    private void OnFrame()
    {
        if (Interlocked.Exchange(ref _queued, 1) == 0) Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Render);
    }

    public void Refresh()
    {
        Interlocked.Exchange(ref _queued, 0);
        if (_engine is null || !IsEffectivelyVisible || _engine.CurrentVideoConfig is not { } c ||
            !_engine.TryGetLatestVideoFrame(_shown, out var bgra, out int w, out int h, out long index) || bgra is null) return;
        _shown = index;
        if (_bitmap is null || _bitmap.PixelSize != new PixelSize(w, h))
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using (var fb = _bitmap.Lock())
            for (int y = 0; y < h; y++) Marshal.Copy(bgra, y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
        _turn = c.Rotation;
        _mirrored = c.Mirrored;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        if (_bitmap is null) return;
        double w = _bitmap.PixelSize.Width, h = _bitmap.PixelSize.Height;
        bool upright = _turn % 180 != 0;
        double scale = Math.Min(Bounds.Width / (upright ? h : w), Bounds.Height / (upright ? w : h));
        var m = Matrix.CreateTranslation(-w / 2, -h / 2)
            * Matrix.CreateRotation(_turn * Math.PI / 180)
            * Matrix.CreateScale(_mirrored ? -scale : scale, scale)
            * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2);
        using (ctx.PushTransform(m)) ctx.DrawImage(_bitmap, new Rect(0, 0, w, h));
    }
}
