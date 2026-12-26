using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>Small movements that show where something came from. Off when Windows' own
/// "animation effects" are off.</summary>
public static class Motion
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);

    public static bool Wanted
    {
        get
        {
            try { return !OperatingSystem.IsWindows() || !SystemParametersInfo(0x1042 /* client area animation */, 0, out int on, 0) || on != 0; }
            catch { return true; }
        }
    }

    /// <summary>Fade a page in while it rises into place.</summary>
    public static void Enter(Control page)
    {
        page.Transitions = null;
        if (!Wanted) { page.Opacity = 1; page.RenderTransform = null; return; }
        page.Opacity = 0;
        page.RenderTransform = TransformOperations.Parse("translateY(10px)");
        Dispatcher.UIThread.Post(() =>
        {
            page.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) },
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() },
            };
            page.Opacity = 1;
            page.RenderTransform = TransformOperations.Parse("translateY(0px)");
        }, DispatcherPriority.Loaded);
    }
}
