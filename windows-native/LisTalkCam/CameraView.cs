using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LisTalkCam;

internal static class Sight
{
    /// <summary>Is it worth drawing? The app mostly runs in the tray or minimized, and Avalonia calls what is in a
    /// minimized window visible.</summary>
    public static bool IsSeen(this Visual v) => v.IsEffectivelyVisible && v.GetVisualRoot() is not Window { WindowState: WindowState.Minimized };
}

/// <summary>The live picture of one phone, turned upright and fitted without
/// stretching. Draws only when a new frame arrives and only while visible.</summary>
public sealed class CameraView : Control
{
    private PhoneSession? _phone;
    private WriteableBitmap? _bitmap;
    private int _turn, _queued;
    private bool _mirrored;
    private long _shown = -1;

    public bool HasPicture => _bitmap is not null;

    public void Attach(PhoneSession phone)
    {
        _phone = phone;
        phone.FrameArrived += OnFrame;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    public void Detach()
    {
        if (_phone is not null) _phone.FrameArrived -= OnFrame;
        _phone = null;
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
        if (_phone is not { CameraConfig: { } c } phone || !this.IsSeen() || !phone.ReadFrame(ref _shown, Copy)) return;
        _turn = c.Rotation;
        _mirrored = c.Mirrored;
        InvalidateVisual();
    }

    private void Copy(byte[] bgra, int w, int h)
    {
        if (_bitmap is null || _bitmap.PixelSize != new PixelSize(w, h))
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using var fb = _bitmap.Lock();
        for (int y = 0; y < h; y++) Marshal.Copy(bgra, y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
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
