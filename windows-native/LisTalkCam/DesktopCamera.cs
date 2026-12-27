namespace LisTalkCam;

/// <summary>
/// The phones' pictures as cameras in other apps: "LisTalkCam" and, for more phones at once, "LisTalkCam 2" and so
/// on. There are two kinds. The system cameras (SystemCamera) are on every app's list, but an administrator has to
/// agree once. Until then there is a DirectShow camera (DirectShowCamera) that needs nothing, but some apps do not
/// see it, and it is only one. Only one kind is on the list at a time, so that no app shows a name twice.
/// </summary>
public sealed class DesktopCamera : IDisposable
{
    /// <summary>What other apps show, in either language. Windows adds a note of its own to the
    /// name of a system camera.</summary>
    public const string Name = "LisTalkCam";
    public static string NameOf(int number) => number > 1 ? $"{Name} {number}" : Name;

    private readonly DirectShowCamera _directShow = new();
    private readonly SystemCamera[] _system = Enumerable.Range(1, BridgeEngine.MaxPhones).Select(n => new SystemCamera(NameOf(n))).ToArray();
    private int _count = 1;

    /// <summary>False in a build made without the camera DLLs.</summary>
    public static bool Available => DirectShowCamera.Available || SystemCamera.Supported;
    /// <summary>The settings switch.</summary>
    public bool Enabled { get; private set; }
    /// <summary>The system cameras are set up.</summary>
    public bool IsSetUp { get; private set; }
    /// <summary>They are not, but they could be.</summary>
    public bool CanSetUp { get; private set; }
    /// <summary>Windows is asking for an administrator, or the set-up is running.</summary>
    public bool SettingUp { get; private set; }
    /// <summary>Why the last set-up came to nothing.</summary>
    public string? SetUpError { get; private set; }

    /// <summary>This one can be passed on to other apps.</summary>
    public bool Reaches(int number) => number == 1 || IsSetUp && number > 1;
    /// <summary>It is on every app's list right now.</summary>
    public bool Everywhere(int number) => number > 0 && _system[number - 1].Listed;
    /// <summary>Another program is using it.</summary>
    public bool InUse(int number) => number > 0 && _system[number - 1].InUse;
    /// <summary>Why other apps cannot use the picture right now, or null.</summary>
    public string? Error(int number) => (!IsSetUp ? _directShow.Error : number > 0 ? _system[number - 1].Error : null) is { } why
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
        for (int i = 0; i < _system.Length; i++)
            if (Enabled && IsSetUp && i < _count) _system[i].Open(); else _ = _system[i].CloseAsync();
        _directShow.SetListed(Enabled && !IsSetUp);
    }

    /// <summary>So many are needed. Once listed, a camera stays until the app is quit: many apps read the list only
    /// when they start, and one that is taken away while it is used is gone for good.</summary>
    public void List(int count)
    {
        if (count <= _count) return;
        for (int i = _count; i < count && Enabled && IsSetUp && !SettingUp && !AppConfig.LeavesDevicesAlone; i++) _system[i].Open();
        _count = count;
    }

    public void SetEnabled(bool on)
    {
        Enabled = on && Available;
        Arrange();
    }

    /// <summary>Sets the system cameras up, or removes them. Windows asks for an administrator.</summary>
    public async Task SetUpAsync(bool install)
    {
        if (SettingUp || AppConfig.LeavesDevicesAlone) return;
        SettingUp = true; SetUpError = null;
        await Task.WhenAll(_system.Select(c => c.CloseAsync()));
        if (await SystemCamera.AskAsync(install ? SystemCamera.InstallArg : SystemCamera.RemoveArg) is { } why)
            SetUpError = install ? Loc.F("虚拟摄像头没有装上：{0}", "The virtual camera was not installed: {0}", why)
                : Loc.F("虚拟摄像头没有卸载：{0}", "The virtual camera was not removed: {0}", why);
        Look();
        Arrange();
        SettingUp = false;
    }

    /// <summary>One decoded phone picture.</summary>
    public void Publish(int number, byte[] bgra, int width, int height, VideoStreamConfig c)
    {
        if (!Enabled || SettingUp || !Reaches(number) || AppConfig.LeavesDevicesAlone) return;
        if (IsSetUp) _system[number - 1].Publish(bgra, width, height, c); else _directShow.Publish(bgra, width, height, c);
    }

    /// <summary>Sharing ended: apps show the "phone camera is off" picture.</summary>
    public void Stop(int number)
    {
        if (number > 0) _system[number - 1].Stop();
        if (number == 1) _directShow.Stop();
    }

    public void Dispose()
    {
        _directShow.Stop();
        var closing = _system.Select(c => c.CloseAsync()).ToArray(); // all at once: each takes a moment
        Task.WaitAll(closing, 3000);
    }
}
