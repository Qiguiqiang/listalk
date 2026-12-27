using Avalonia.Controls;
using Avalonia.Threading;

namespace LisTalkCam;

public static class DeviceRowInteraction
{
    // A discovery packet or its reply may be lost. Re-enable an explicit human retry;
    // do not send a packet or extend any pairing window when the timer fires.
    /// <summary>A button that asks once more before it acts.</summary>
    public static Button Confirmed(string text, string sure, Action act)
    {
        var b = new Button { Content = text, Classes = { "btn", "sm", "ghost" } };
        bool armed = false;
        b.Click += (_, _) =>
        {
            if (armed) { act(); return; }
            armed = true;
            b.Content = sure;
            DispatcherTimer.RunOnce(() => { armed = false; b.Content = text; }, TimeSpan.FromSeconds(3));
        };
        return b;
    }

    public static void ShowPairRequested(Button button, TimeSpan retryDelay) =>
        ShowRequested(button, retryDelay, () => Loc.T("重试配对", "Retry pairing"));

    public static void ShowRequested(Button button, TimeSpan retryDelay, Func<string> after)
    {
        button.Content = Loc.T("已发起…", "Requested…");
        button.IsEnabled = false;
        DispatcherTimer.RunOnce(() =>
        {
            button.Content = after();
            button.IsEnabled = true;
        }, retryDelay);
    }
}
