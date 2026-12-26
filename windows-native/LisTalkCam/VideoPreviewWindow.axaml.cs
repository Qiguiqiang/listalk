using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;

namespace LisTalkCam;

/// <summary>The phone picture in a window of its own. MainWindow opens it from
/// the camera card and closes it when sharing ends.</summary>
public partial class VideoPreviewWindow : Window
{
    /// <summary>For the XAML loader only.</summary>
    public VideoPreviewWindow() : this(new BridgeEngine(AppConfig.Load(), AppSettings.Load())) { }

    public VideoPreviewWindow(BridgeEngine engine)
    {
        InitializeComponent();
        ShowTitle();
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LisTalkCam/listalkcam.ico"))); } catch { }
        view.Attach(engine);
        Opened += (_, _) => view.Refresh();
        Closed += (_, _) => view.Detach();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public void ShowTitle() => Title = Loc.T("手机摄像头 - 听说看", "Phone camera - LisTalkCam");
}
