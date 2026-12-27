using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LisTalkCam;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Avalonia 11.2.0: a text that changes while its container is hidden can keep its old
        // layout. It then appears outdated or, if it was empty before, not at all, which is why
        // the phone's name never showed. Measure texts again whenever something comes into view.
        Visual.IsVisibleProperty.Changed.AddClassHandler<Control>((c, e) =>
        {
            if (e.NewValue is not true) return;
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var text in c.GetSelfAndVisualDescendants().OfType<TextBlock>()) text.InvalidateMeasure();
            }, DispatcherPriority.Loaded);
        });
        // FB-2: UI-thread exceptions must at least leave evidence. Before
        // startup completes they are NOT marked handled — they crash into
        // Program.Main's catch and the user gets the fatal dialog + log
        // path. After startup, the tray app stays alive and just logs.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            StartupLog.Error("Dispatcher.UIThread.UnhandledException", e.Exception);
            if (StartupLog.StartupCompleted) e.Handled = true;
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            // Started with Windows: stay in the tray. (The lifetime shows MainWindow by itself.)
            if (desktop.Args?.Contains(AutoStart.TrayArg) != true) desktop.MainWindow = window;
            Program.OnStartedAgain(() => Dispatcher.UIThread.Post(window.ShowFromTray));
            Program.OnAskedToQuit(() => Dispatcher.UIThread.Post(window.RequestExit));
            // The app lives in the tray: lifetime ends only via tray 退出 / MainWindow.RequestExit.
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            MainWindow.ExitAction = () => desktop.Shutdown();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
