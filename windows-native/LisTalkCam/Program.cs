using System.Runtime.InteropServices;
using Avalonia;

namespace LisTalkCam;

internal static class Program
{
    // Held for the process lifetime: the single-instance guard. The name dates from the first
    // version and stays, so that a new version also notices an old one that is still running.
    private static Mutex? _singleInstance;
    private static readonly string InstanceName = "SoundRelay-AirBridge-SingleInstance" + (AppConfig.IsTestProfile ? "-Test" : "");

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>[show] runs whenever the user starts the app while it is already running.</summary>
    public static void OnStartedAgain(Action show) => ThreadPool.RegisterWaitForSingleObject(
        new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-Show"),
        (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>[quit] runs when the Setup or the uninstaller (distribution/windows/setup.iss) is about to replace or
    /// remove the program.</summary>
    public static void OnAskedToQuit(Action quit) => ThreadPool.RegisterWaitForSingleObject(
        new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-Quit"),
        (_, _) => quit(), null, Timeout.Infinite, executeOnlyOnce: true);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--self-check"]) return SelfCheck();
        if (args is ["--profile-self-check"]) return ProfileSelfCheck();
        if (args is [SystemCamera.InstallArg or SystemCamera.RemoveArg]) return SystemCamera.SetUp(args[0] == SystemCamera.InstallArg);
        if (args is ["--clean-up"]) return CleanUp();
        if (args is [CleanUpPcArg]) { FirewallGuard.RemoveRules(); return SystemCamera.SetUp(install: false); }

        AppConfig.TakeOverOldFolder();
        StartupLog.Stage($"process start (v{UpdateChecker.CurrentVersion}), args=[{string.Join(" ", args)}]");
        // The language setting must be in place before ANY dialog can render (the already-running
        // dialog below is the first thing the user may see).
        Loc.ApplySetting(AppSettings.Load().Language);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                StartupLog.Error("AppDomain.UnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            StartupLog.Error("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // Single instance. The app lives in the tray and can start with Windows, so a second launch
        // used to start a full second copy fighting the first over the UDP port and audio devices,
        // which looked exactly like "it does not open". Now it brings the running window up.
        bool createdNew;
        try
        {
            _singleInstance = new Mutex(initiallyOwned: true, InstanceName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true; // previous instance died without releasing — we own it now
        }
        if (!createdNew)
        {
            StartupLog.Info("another instance is already running — this launch exits");
            if (EventWaitHandle.TryOpenExisting(InstanceName + "-Show", out var show))
            {
                AllowSetForegroundWindow(-1); // only the program just started may hand over the foreground
                show.Set();
                return 0;
            }
            // An older version, or one that is still starting.
            StartupLog.ShowInfoDialog(
                "听说看已经在运行，可能是旧版本。请先从任务栏右下角的托盘图标退出它，再重新打开。",
                "LisTalkCam is already running, possibly an older version. Quit it from its tray icon first, then open this one again.");
            return 0;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            StartupLog.Stage("process exit (clean)");
            return 0;
        }
        catch (Exception ex)
        {
            // A failed launch must never again be a silent no-show.
            StartupLog.Error("fatal: StartWithClassicDesktopLifetime", ex);
            StartupLog.ShowFatalDialog(
                $"听说看启动失败：\n{ex.GetType().Name}: {ex.Message}\n\n启动日志已写入下面这个文件，把它发给开发者即可定位原因：",
                $"LisTalkCam failed to start:\n{ex.GetType().Name}: {ex.Message}\n\nA startup log was written to the file below — send it to the developer to pinpoint the cause:");
            return 1;
        }
    }

    /// <summary>For the build: does the packaged exe really start, know its version and decode a
    /// picture? Opens no window, port, device, profile or registry key.</summary>
    private static int SelfCheck()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || !Version.TryParse(Protocol.AppVersion, out var v) || v.Major < 3)
                return 2;
            BuildAvaloniaApp().SetupWithoutStarting();
            using var bitmap = new SkiaSharp.SKBitmap(160, 120);
            bitmap.Erase(SkiaSharp.SKColors.Red);
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80);
            var frame = PhoneSession.DecodeJpeg(encoded.ToArray(), 160, 120);
            return frame is { Length: 76800 } && frame[2] > 180 && frame[0] < 50 ? 0 : 3;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 4; }
    }

    private const string CleanUpPcArg = "--clean-up-pc";

    /// <summary>For the uninstaller: takes back what this program has added to Windows. Settings and pairings are not
    /// touched. The virtual camera and the firewall rule belong to the whole PC, so for those Windows asks for an
    /// administrator, once; without one they stay, and do nothing.</summary>
    private static int CleanUp()
    {
        if (AppConfig.IsTestProfile) return 0;
        if (AutoStart.Current()?.Contains(Environment.ProcessPath!, StringComparison.OrdinalIgnoreCase) == true) AutoStart.Apply(false);
        new DirectShowCamera().SetListed(false);
        if (SystemCamera.IsSetUp() || FirewallGuard.HasRule()) SystemCamera.AskAsync(CleanUpPcArg).Wait();
        return 0;
    }

    /// <summary>For the build, on a throw-away Windows user only: settings of 3.1 are taken over, an
    /// installed 2.x stays untouched, and starting with Windows can be switched on and off.</summary>
    private static int ProfileSelfCheck()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LISTALK_DISPOSABLE_WINDOWS_QA") != "1") return 5;
        try
        {
            if (Directory.Exists(AppConfig.DirPath)) return 6;
            AppConfig.TakeOverOldFolder();
            var config = AppConfig.Load(); var settings = AppSettings.Load();
            if (config.DeviceId != "from-3.1" || settings.Language != "en" || settings.StartOnLogin || !settings.LookForUpdates) return 7;
            config.EnsureIdentity(); config.Save(); settings.Language = "zh"; settings.Save();
            if (AppConfig.Load().DeviceId != "from-3.1" || AppSettings.Load().Language != "zh") return 8;
            AutoStart.Apply(true);
            if (AutoStart.Current() != $"\"{Environment.ProcessPath}\" {AutoStart.TrayArg}") return 10;
            AutoStart.Apply(false);
            return AutoStart.Current() is null ? 0 : 11;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseWin32().UseSkia().LogToTrace();
}
