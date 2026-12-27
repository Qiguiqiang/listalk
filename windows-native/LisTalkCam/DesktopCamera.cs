namespace LisTalkCam;

/// <summary>
/// The phone picture as "LisTalkCam" in other apps. There are two cameras for it. The system camera
/// (SystemCamera) is on every app's list, but an administrator has to agree once. Until then there
/// is a DirectShow camera (DirectShowCamera) that needs nothing and that some apps do not see. Only
/// one of them is on the list at a time, so that no app shows the name twice.
/// </summary>
public sealed class DesktopCamera : IDisposable
{
    /// <summary>What other apps show, in either language. Windows adds a note of its own to the
    /// name of the system camera.</summary>
    public const string Name = "LisTalkCam";

    private readonly DirectShowCamera _directShow = new();
    private readonly SystemCamera _system = new();

    /// <summary>False in a build made without the camera DLLs.</summary>
    public static bool Available => DirectShowCamera.Available || SystemCamera.Supported;
    /// <summary>The settings switch.</summary>
    public bool Enabled { get; private set; }
    /// <summary>The system camera is set up.</summary>
    public bool IsSetUp { get; private set; }
    /// <summary>It is not, but it could be.</summary>
    public bool CanSetUp { get; private set; }
    /// <summary>Windows is asking for an administrator, or the set-up is running.</summary>
    public bool SettingUp { get; private set; }
    /// <summary>Why the last set-up came to nothing.</summary>
    public string? SetUpError { get; private set; }
    /// <summary>The system camera is on every app's list right now.</summary>
    public bool Everywhere => _system.Listed;
    /// <summary>Another program is using it.</summary>
    public bool InUse => _system.InUse;
    /// <summary>Why other apps cannot use the picture right now, or null.</summary>
    public string? Error => (IsSetUp ? _system.Error : _directShow.Error) is { } why
        ? Loc.F("其他软件暂时用不了这个画面：{0}", "Other apps cannot use the picture right now: {0}", why) : null;

    public DesktopCamera(bool enabled)
    {
        Enabled = enabled && Available;
        Look();
        if (!Enabled || AppConfig.LeavesDevicesAlone) return;
        if (IsSetUp) Arrange(); else _directShow.Mend();
    }

    private void Look()
    {
        IsSetUp = !AppConfig.LeavesDevicesAlone && SystemCamera.IsSetUp();
        CanSetUp = SystemCamera.Supported && !IsSetUp;
    }

    private void Arrange()
    {
        if (AppConfig.LeavesDevicesAlone) return;
        if (Enabled && IsSetUp) _system.Open(); else _ = _system.CloseAsync();
        _directShow.SetListed(Enabled && !IsSetUp);
    }

    public void SetEnabled(bool on)
    {
        Enabled = on && Available;
        Arrange();
    }

    /// <summary>Sets the system camera up, or removes it. Windows asks for an administrator.</summary>
    public async Task SetUpAsync(bool install)
    {
        if (SettingUp || AppConfig.LeavesDevicesAlone) return;
        SettingUp = true; SetUpError = null;
        await _system.CloseAsync();
        if (await SystemCamera.AskAsync(install) is { } why)
            SetUpError = install ? Loc.F("虚拟摄像头没有装上：{0}", "The virtual camera was not installed: {0}", why)
                : Loc.F("虚拟摄像头没有卸载：{0}", "The virtual camera was not removed: {0}", why);
        Look();
        Arrange();
        SettingUp = false;
    }

    /// <summary>One decoded phone picture.</summary>
    public void Publish(byte[] bgra, int width, int height, VideoStreamConfig c)
    {
        if (!Enabled || SettingUp || AppConfig.LeavesDevicesAlone) return;
        if (IsSetUp) _system.Publish(bgra, width, height, c); else _directShow.Publish(bgra, width, height, c);
    }

    /// <summary>Sharing ended: apps show the "phone camera is off" picture.</summary>
    public void Stop() { _system.Stop(); _directShow.Stop(); }

    public void Dispose() { _directShow.Stop(); _system.Dispose(); }
}
