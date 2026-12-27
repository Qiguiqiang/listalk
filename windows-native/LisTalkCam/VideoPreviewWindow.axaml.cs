using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;

namespace LisTalkCam;

/// <summary>One phone's picture in a window of its own. The phone's card opens it and closes it when sharing ends.</summary>
public partial class VideoPreviewWindow : Window
{
    private readonly PhoneSession _phone;

    /// <summary>For the XAML loader only.</summary>
    public VideoPreviewWindow() : this(new PhoneSession(new BridgeEngine(AppConfig.Load(), AppSettings.Load()), "")) { }

    public VideoPreviewWindow(PhoneSession phone)
    {
        _phone = phone;
        InitializeComponent();
        ShowTitle();
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LisTalkCam/listalkcam.ico"))); } catch { }
        view.Attach(phone);
        Opened += (_, _) => view.Refresh();
        Closed += (_, _) => view.Detach();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public void ShowTitle() => Title = Loc.F("{0} 的摄像头 - 听说看", "Camera of {0} - LisTalkCam", _phone.Name);
}
