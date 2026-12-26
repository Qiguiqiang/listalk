using System.Runtime.InteropServices;
using Avalonia;

namespace AirBridge;

internal static class Program
{
    // Held for the process lifetime: the single-instance guard (FB-2).
    private static Mutex? _singleInstance;
    private static readonly string InstanceName = "SoundRelay-AirBridge-SingleInstance" + (AppConfig.IsTestProfile ? "-Test" : "");

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>[show] runs whenever the user starts the app while it is already running.</summary>
    public static void OnStartedAgain(Action show) => ThreadPool.RegisterWaitForSingleObject(
        new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-Show"),
        (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    [STAThread]
    public static int Main(string[] args)
    {
#if LISTALK_PORTABLE_PREVIEW
        // Explicit disposable hosted-runner fixture only; never overwrite an existing preview profile.
        // The legacy fixture is created and independently hashed by the workflow, never read here.
        if (args.SequenceEqual(new[] {"--preview-profile-self-check"}))
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LISTALK_DISPOSABLE_WINDOWS_QA") != "1")
                return 5;
            try
            {
                var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LisTalk-Windows-Preview-v3");
                if (!string.Equals(AppConfig.DirPath, expected, StringComparison.OrdinalIgnoreCase) || Directory.Exists(expected))
                    return 6;
                var config = AppConfig.Load(); var settings = AppSettings.Load();
                if (config.DeviceId != "" || settings.Language != "" || settings.StartOnLogin || settings.AutoCheckUpdates) return 7;
                config.EnsureIdentity(); config.Save(); settings.Language="en"; settings.Save();
                return AppConfig.Load().DeviceId == config.DeviceId && config.DeviceId.Length != 0 &&
                       AppSettings.Load().Language == "en" ? 0 : 8;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
        }
        // An actual win-x64 smoke for an unpacked ZIP; no bridge, device, profile or registry access.
        if (args.SequenceEqual(new[] {"--preview-self-check"}))
        {
            try
            {
                if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
                    typeof(Program).Assembly.GetName().Version != new Version(3,2,0,0) ||
                    Protocol.AppVersion != UpdateChecker.CurrentVersion || UpdateChecker.UpdateManifestUrl.Length != 0)
                    return 2;
                BuildAvaloniaApp().SetupWithoutStarting();
                using var bitmap = new SkiaSharp.SKBitmap(160,120);
                bitmap.Erase(SkiaSharp.SKColors.Red);
                using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80);
                var frame = BridgeEngine.DecodeCameraJpeg(encoded.ToArray(),160,120);
                return frame is { Length: 76800 } && frame[2] > 180 && frame[0] < 50 ? 0 : 3;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 4; }
        }
#endif
        StartupLog.Stage($"process start (v{UpdateChecker.CurrentVersion}), args=[{string.Join(" ", args)}]");
        // Board item #2: the persisted language override must be in place
        // before ANY dialog can render (the already-running dialog below
        // is the first user-visible string of the process).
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

        // Single instance (FB-2 hardening). The app lives in the tray and can
        // be autostarted, so a second launch (installer finish page, desktop
        // shortcut while the tray instance runs, …) previously started a
        // full second copy fighting the first over the UDP port / audio
        // devices — or died trying, looking exactly like "打不开". Now the
        // second launch brings the running window up and exits.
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
                Protocol.IsPortablePreview ? "请先在托盘中退出正在运行的听说看，然后重新启动便携预览。两个版本不能同时占用同一局域网端口。" : "听说看 LisTalkCam 已经在运行（请看任务栏右下角托盘图标）。\n双击托盘图标即可打开主窗口。本次启动将退出。",
                Protocol.IsPortablePreview ? "Quit LisTalkCam from its tray menu first, then reopen Portable Preview. Both editions use the same LAN port." : "LisTalkCam is already running (see the tray icon in the taskbar corner).\nDouble-click the tray icon to open the main window. This launch will exit.");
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
            // The dialog is the whole point of FB-2's fix: a failed launch
            // must never again be a silent no-show.
            StartupLog.Error("fatal: StartWithClassicDesktopLifetime", ex);
            StartupLog.ShowFatalDialog(
                $"听说看 LisTalkCam 启动失败：\n{ex.GetType().Name}: {ex.Message}\n\n启动日志已写入下面这个文件，把它发给开发者即可定位原因：",
                $"LisTalkCam failed to start:\n{ex.GetType().Name}: {ex.Message}\n\nA startup log was written to the file below — send it to the developer to pinpoint the cause:");
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
#if LISTALK_PORTABLE_PREVIEW
        .UseWin32().UseSkia()
#else
        .UsePlatformDetect()
#endif
        .LogToTrace();
}
