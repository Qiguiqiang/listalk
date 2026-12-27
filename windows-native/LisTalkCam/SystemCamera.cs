using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace LisTalkCam;

/// <summary>
/// "LisTalkCam" as a camera of Windows 11 itself, which every program lists: Windows' own Camera,
/// Teams, browsers, old 32-bit programs and programs run as administrator. Windows' camera service
/// gets the pictures from a small DLL (source in windows-native/SystemCamera), and it only loads
/// what an administrator has registered. That is the one-time set-up here; everything after it
/// needs no rights. The camera exists while this app runs, for this Windows user only, and has no
/// way to switch the phone camera on. Every phone gets one of its own, all from the same DLL.
/// </summary>
public sealed class SystemCamera(string name) : IDisposable
{
    private const string Clsid = "{D04C3D2E-0C28-442C-995B-94F8E1AB8B9A}";
    private const string ClassKey = @"SOFTWARE\Classes\CLSID\" + Clsid;
    private const string Dll = "LisTalkCamSystem64";
    /// <summary>Raise it when the DLL that people have set up no longer fits this program.
    /// They are then asked to set it up again.</summary>
    private const int Revision = 1;

    // Agreed with Source.cpp.
    private static readonly Guid User = new("d0023c5a-d087-4dd4-b90c-524f3c1f3ce2"),
        Chinese = new("54233bb2-6c3a-41ad-a9e8-2ee1544fb565"),
        Frames = new("45e33f38-2333-471b-958a-7aa4e94bd22b");

    /// <summary>Windows can do it, and this build has the DLL for it.</summary>
    public static bool Supported { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.OSArchitecture == Architecture.X64
        && typeof(SystemCamera).Assembly.GetManifestResourceInfo(Dll + ".dll") is not null;

    // ---------------- the one-time set-up ----------------

    public const string InstallArg = "--install-camera", RemoveArg = "--remove-camera";

    public static bool IsSetUp()
    {
        if (!Supported) return false;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var k = machine.OpenSubKey(ClassKey);
        using var server = k?.OpenSubKey("InprocServer32");
        return k?.GetValue("Revision") is Revision && File.Exists(server?.GetValue(null) as string);
    }

    /// <summary>Windows asks for an administrator once, and this program does the rest in a second
    /// process. Returns null, or why it did not happen.</summary>
    public static async Task<string?> AskAsync(bool install)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, install ? InstallArg : RemoveArg) { Verb = "runas", UseShellExecute = true });
            if (p is null) return Loc.T("没能启动", "could not start");
            await p.WaitForExitAsync();
            return p.ExitCode == 0 ? null : Marshal.GetExceptionForHR(p.ExitCode)?.Message ?? $"{p.ExitCode}";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return Loc.T("没有得到管理员同意", "not allowed by an administrator"); }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>That second process, see Program.Main. Its exit code says what went wrong.</summary>
    public static int SetUp(bool install)
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LisTalkCam"), file = "";
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (install)
            {
                using var s = typeof(SystemCamera).Assembly.GetManifestResourceStream(Dll + ".dll")!;
                var bytes = new byte[s.Length];
                s.ReadExactly(bytes);
                // Named after its content: the camera service may still have the previous one loaded.
                file = Path.Combine(folder, $"{Dll}-{Convert.ToHexString(SHA256.HashData(bytes))[..8]}.dll");
                Directory.CreateDirectory(folder);
                if (!File.Exists(file)) File.WriteAllBytes(file, bytes);
                using var k = machine.CreateSubKey(ClassKey);
                k.SetValue(null, DesktopCamera.Name);
                k.SetValue("Revision", Revision);
                using var server = k.CreateSubKey("InprocServer32");
                server.SetValue(null, file);
                server.SetValue("ThreadingModel", "Both");
            }
            else machine.DeleteSubKeyTree(ClassKey, throwOnMissingSubKey: false);
            if (Directory.Exists(folder)) DeleteOthers(folder, file);
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    /// <summary>The service goes on with a DLL it has loaded, registered or not. It starts again by
    /// itself when a program wants a camera.</summary>
    private static void DeleteOthers(string folder, string keep)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            bool left = false;
            foreach (var old in Directory.GetFiles(folder, Dll + "-*.dll"))
                if (!old.Equals(keep, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(old); } catch (Exception) { left = true; }
            if (!left) break;
            if (attempt == 0)
                foreach (var service in new[] { "FrameServerMonitor", "FrameServer" })
                    using (var stop = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), $"stop {service}") { CreateNoWindow = true }))
                        stop?.WaitForExit(5000);
            Thread.Sleep(250);
        }
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    // ---------------- while the app runs ----------------

    private readonly object _sync = new();
    private VirtualCameraChannel? _channel;
    private CancellationTokenSource? _life;
    private Thread? _keeper;
    private volatile bool _listed;
    private volatile Func<string>? _why; // a recipe, not a text: it follows a language switch

    /// <summary>It is there for other programs.</summary>
    public bool Listed => _listed;
    /// <summary>Why it is not, although it is set up and switched on.</summary>
    public string? Error => _why?.Invoke();
    /// <summary>Another program is taking pictures from it.</summary>
    public bool InUse { get { lock (_sync) return _channel is { Looked: true }; } }

    public void Open()
    {
        if (_life is { IsCancellationRequested: false }) return;
        var life = _life = new CancellationTokenSource();
        var before = _keeper;
        _keeper = new Thread(() =>
        {
            before?.Join(); // two at a time would take each other's camera away
            Keep(life.Token);
        }) { IsBackground = true, Name = name };
        _keeper.Start();
    }

    /// <summary>Takes it off the list. That takes a moment; the task ends with it.</summary>
    public Task CloseAsync()
    {
        _life?.Cancel();
        return _keeper is { } keeper ? Task.Run(keeper.Join) : Task.CompletedTask;
    }
    public void Dispose() => CloseAsync().Wait(3000);

    /// <summary>One decoded phone picture. It only goes out while somebody is looking.</summary>
    public void Publish(byte[] bgra, int width, int height, VideoStreamConfig c)
    {
        lock (_sync)
            if (_channel is { Looked: true } ch)
                ch.Publish(bgra, width, height, c.Fps, c.Rotation, c.Mirrored, (long)Stopwatch.GetElapsedTime(0).TotalMicroseconds);
    }

    /// <summary>Sharing ended: other programs get the "phone camera is off" picture.</summary>
    public void Stop() { lock (_sync) _channel?.SetActive(false); }

    private void Keep(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { Run(stop); }
            catch (Exception ex)
            {
                bool news = _why is null;
                _why = ex.HResult == unchecked((int)0x80070005)
                    ? () => Loc.T("Windows 不让桌面应用使用相机。请在「设置 → 隐私和安全性 → 相机」里允许", "Windows does not let desktop apps use the camera. Allow it in Settings → Privacy & security → Camera")
                    : () => ex.Message;
                if (news) EngineLog.Write(Loc.T($"[摄像头] 虚拟摄像头不可用：{Error}", $"[Camera] The virtual camera is not available: {Error}"));
            }
            stop.WaitHandle.WaitOne(3000); // the service was restarted, or access has just been allowed
        }
        _why = null;
    }

    private void Run(CancellationToken stop)
    {
        Check(MFStartup(0x20070, 0));
        IntPtr camera = IntPtr.Zero;
        try
        {
            // It ends with this process and is listed for this user only.
            Check(MFCreateVirtualCamera(0, 0, 0, name, Clsid, IntPtr.Zero, 0, out camera));
            Check(Slot<SetString>(camera, 25)(camera, User, WindowsIdentity.GetCurrent().User!.Value));
            Check(Slot<SetNumber>(camera, 21)(camera, Chinese, Loc.IsZh ? 1u : 0));
            Check(Slot<StartCamera>(camera, 36)(camera, IntPtr.Zero));
            string memory = "";
            do
            {
                // The DLL has made the memory for the pictures. Other people's cameras come from the same
                // DLL, so the only one to trust with the name is our own. A new source has a new name.
                var answer = new byte[400];
                Check(Slot<AskCamera>(camera, 40)(camera, Frames, 0, 1 /* get */, IntPtr.Zero, 0, answer, (uint)answer.Length, out _));
                string now = Encoding.Unicode.GetString(answer).TrimEnd('\0');
                if (now == memory) continue;
                var channel = new VirtualCameraChannel();
                if (!channel.OpenExisting(now)) throw new IOException(channel.LastError);
                lock (_sync) { _channel?.Dispose(); _channel = channel; }
                memory = now;
                if (_listed) continue;
                _why = null; _listed = true;
                EngineLog.Write(Loc.T($"[摄像头] 其他软件现在可以选择「{name}」", $"[Camera] Other apps can now choose “{name}”"));
            }
            while (!stop.WaitHandle.WaitOne(1000));
        }
        finally
        {
            _listed = false;
            lock (_sync) { _channel?.Dispose(); _channel = null; }
            if (camera != IntPtr.Zero)
            {
                Slot<Plain>(camera, 38)(camera); // Remove
                Slot<Plain>(camera, 43)(camera); // Shutdown
                Marshal.Release(camera);
            }
            MFShutdown();
            CoFreeUnusedLibrariesEx(0, 0); // Windows had loaded the DLL here as well, and it could not be removed
        }
    }

    // ---------------- Media Foundation ----------------

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr, -1); // not the details of some earlier error

    [DllImport("ole32.dll", ExactSpelling = true)] private static extern void CoFreeUnusedLibrariesEx(uint delay, uint reserved);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFShutdown();
    [DllImport("mfsensorgroup.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateVirtualCamera(int type, int lifetime, int access, string friendlyName, string sourceId, IntPtr categories, uint categoryCount, out IntPtr camera);

    // IMFVirtualCamera (mfvirtualcamera.h) by position: 3 to 32 are those of IMFAttributes.
    private static T Slot<T>(IntPtr o, int n) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), n * IntPtr.Size));
    private delegate int SetNumber(IntPtr self, in Guid key, uint value);
    private delegate int SetString(IntPtr self, in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    private delegate int StartCamera(IntPtr self, IntPtr callback);
    private delegate int AskCamera(IntPtr self, in Guid set, uint id, uint flags, IntPtr payload, uint payloadBytes, byte[] data, uint dataBytes, out uint written);
    private delegate int Plain(IntPtr self);
}
