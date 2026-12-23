using Avalonia.Controls;
using Avalonia.Threading;

namespace AirBridge;

public static class DeviceRowInteraction
{
    // Display names (and discovery beacons) are not identity; two phones may use the same name.
    public static bool IsCurrent(bool connected, string peerDeviceId, string rowDeviceId) =>
        connected && !string.IsNullOrEmpty(peerDeviceId) &&
        string.Equals(peerDeviceId, rowDeviceId, StringComparison.Ordinal);

    // A discovery packet or its reply may be lost. Re-enable an explicit human retry;
    // do not send a packet or extend any pairing window when the timer fires.
    public static void ShowPairRequested(Button button, TimeSpan retryDelay)
    {
        button.Content = Loc.T("已发起…", "Requested…");
        button.IsEnabled = false;
        DispatcherTimer.RunOnce(() =>
        {
            button.Content = Loc.T("重试配对", "Retry pairing");
            button.IsEnabled = true;
        }, retryDelay);
    }
}
