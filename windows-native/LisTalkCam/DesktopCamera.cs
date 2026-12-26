using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace LisTalkCam;

/// <summary>
/// "LisTalkCam": lets meeting and streaming apps pick the phone picture
/// like any webcam. Those apps load a small DirectShow DLL (source in
/// windows-native/DirectShowCamera) that reads the frames published here
/// through shared memory only this Windows user can open. The DLL has no way
/// to switch the phone camera on.
///
/// Registered for the current user, so it needs no administrator rights.
/// Two kinds of apps do not list it: apps run as administrator, which ignore
/// per-user components, and apps that only look for Media Foundation cameras,
/// such as Windows' own Camera app.
/// </summary>
public sealed class DesktopCamera : IDisposable
{
    /// <summary>What other apps show. Fixed, because they read it from the
    /// registry and may be running while the language changes here.</summary>
    public const string Name = "LisTalkCam";

    private const string Clsid = "{6498238A-A223-4EC8-B925-113AF8C52B32}";
    private const string ClassKey = @"Software\Classes\CLSID\" + Clsid;
    // Windows' list of video capture sources; entries are merged with the machine-wide ones.
    private const string ListKey = @"Software\Classes\CLSID\{860BB310-5D01-11D0-BD3B-00A0C911CE86}";
    private const string EntryKey = ListKey + @"\Instance\" + Clsid;
    // One output pin, video capture category, YUY2/NV12/I420/RGB24, merit "do not
    // use automatically": written by Windows' own Filter Mapper for this camera.
    private const string FilterData =
        "020000000000200001000000000000003070693308000000010000000400000000000000680000003074793300000000" +
        "780000008800000031747933000000007800000098000000327479330000000078000000A80000003374793300000000" +
        "78000000B800000081426CFB5303D111905F0000C0CC16BA7669647300001000800000AA00389B715955593200001000" +
        "800000AA00389B714E56313200001000800000AA00389B714934323000001000800000AA00389B717DEB36E44F52CE11" +
        "9F530020AF0BA770";

    private static readonly (RegistryView View, string Dll)[] Parts =
    {
        (RegistryView.Registry64, "LisTalkCamera64"),
        (RegistryView.Registry32, "LisTalkCamera32"),
    };
    private static string Folder => Path.Combine(AppConfig.DirPath, "camera");

    private static byte[]? Read(string dll)
    {
        using var s = typeof(DesktopCamera).Assembly.GetManifestResourceStream(dll + ".dll");
        if (s is null) return null;
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>False in a build made without the camera DLLs.</summary>
    public static bool Available { get; } = OperatingSystem.IsWindows() && Parts.All(p =>
        typeof(DesktopCamera).Assembly.GetManifestResourceInfo(p.Dll + ".dll") is not null);

    /// <summary>Put the camera on this user's list, or bring it up to date.</summary>
    private static void Install()
    {
        Directory.CreateDirectory(Folder);
        var current = new List<string>();
        foreach (var (view, dll) in Parts)
        {
            var bytes = Read(dll)!;
            // Named after its content: an app may still have the previous version loaded.
            string path = Path.Combine(Folder, $"{dll}-{Convert.ToHexString(SHA256.HashData(bytes))[..8]}.dll");
            current.Add(path);
            if (!File.Exists(path))
            {
                File.WriteAllBytes(path + ".new", bytes);
                File.Move(path + ".new", path, overwrite: true);
            }
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using (var k = user.CreateSubKey(ClassKey)) k.SetValue(null, Name);
            using (var k = user.CreateSubKey(ClassKey + @"\InprocServer32"))
            {
                k.SetValue(null, path);
                k.SetValue("ThreadingModel", "Both");
            }
            using (var k = user.CreateSubKey(EntryKey))
            {
                k.SetValue("CLSID", Clsid);
                k.SetValue("FriendlyName", Name);
                k.SetValue("FilterData", Convert.FromHexString(FilterData), RegistryValueKind.Binary);
            }
        }
        DeleteFiles(except: current);
    }

    /// <summary>Take the camera off the list again and leave nothing behind.</summary>
    public static void Uninstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (view, _) in Parts)
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            user.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false);
            user.DeleteSubKeyTree(ClassKey, throwOnMissingSubKey: false);
            foreach (var parent in new[] { ListKey + @"\Instance", ListKey })
            {
                using (var k = user.OpenSubKey(parent))
                    if (k is null || k.SubKeyCount + k.ValueCount > 0) continue;
                user.DeleteSubKey(parent, throwOnMissingSubKey: false);
            }
        }
        DeleteFiles(except: Array.Empty<string>());
    }

    private static void DeleteFiles(ICollection<string> except)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.GetFiles(Folder, "LisTalkCamera*.dll"))
            if (!except.Contains(file, StringComparer.OrdinalIgnoreCase))
                try { File.Delete(file); } catch { /* an app has it open; the next start tries again */ }
    }

    private readonly object _sync = new();
    private VirtualCameraChannel? _channel;
    private bool _enabled, _installed;
    private long _retryAt;

    /// <summary>Why other apps cannot use the picture right now, or null.</summary>
    public string? Error { get; private set; }
    public bool Enabled { get { lock (_sync) return _enabled; } }

    public DesktopCamera(bool enabled)
    {
        _enabled = enabled && Available;
        // On the list, but its file is gone (the settings folder has another name since 3.2): put it back.
        if (_enabled && !AppConfig.IsTestProfile && Listed() is { } file && !File.Exists(file))
            Try(() => { Install(); _installed = true; });
    }

    private static string? Listed()
    {
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var k = user.OpenSubKey(ClassKey + @"\InprocServer32");
        return k?.GetValue(null) as string;
    }

    /// <summary>The settings switch. Off removes the camera at once; on lists
    /// it now, without waiting for the phone.</summary>
    public void SetEnabled(bool on)
    {
        lock (_sync)
        {
            _enabled = on && Available;
            Close();
            Try(() => { if (_enabled) Install(); else Uninstall(); _installed = _enabled; });
        }
    }

    /// <summary>One decoded phone picture. The camera is put on the list with
    /// the first one, so people who only use the audio never get it.</summary>
    public void Publish(byte[] bgra, int width, int height, VideoStreamConfig c)
    {
        lock (_sync)
        {
            if (!_enabled) return;
            if (_channel is null)
            {
                if (Environment.TickCount64 < _retryAt) return;
                _retryAt = Environment.TickCount64 + 250;
                Try(() =>
                {
                    if (!_installed) { Install(); _installed = true; }
                    var ch = new VirtualCameraChannel();
                    if (!ch.Open()) { ch.Dispose(); throw new IOException(ch.LastError); }
                    _channel = ch;
                    EngineLog.Write(Loc.T($"[摄像头] 其他软件现在可以选择「{Name}」", $"[Camera] Other apps can now choose “{Name}”"));
                });
            }
            _channel?.Publish(bgra, width, height, c.Fps, c.Rotation, c.Mirrored,
                (long)Stopwatch.GetElapsedTime(0).TotalMicroseconds);
        }
    }

    private void Try(Action action)
    {
        string? error = null;
        try { action(); } catch (Exception ex) { error = ex.Message; }
        if (error is not null && error != Error) EngineLog.Write(Loc.T($"[摄像头] 虚拟摄像头不可用：{error}", $"[Camera] The virtual camera is not available: {error}"));
        Error = error;
    }

    /// <summary>Sharing ended: apps show the "phone camera is off" picture.</summary>
    public void Stop() { lock (_sync) Close(); }

    private void Close()
    {
        _channel?.SetActive(false);
        _channel?.Dispose();
        _channel = null;
    }

    public void Dispose() => Stop();
}
