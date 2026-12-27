using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>One phone on the device page. All of it concerns this phone alone: with several connected, each has its
/// own switches, devices, volume and virtual camera.</summary>
public partial class PhoneCard : UserControl
{
    private readonly MainWindow _home = null!;
    private readonly BridgeEngine _engine = null!;
    private readonly AudioService _audio = null!;
    public PhoneSession Phone { get; } = null!;

    private readonly List<double> _rtt = new();
    private readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private DateTime _sparkUtc, _shownUtc = DateTime.UtcNow;
    private long _lastRx, _lastTx;
    private bool _narrow, _filling;
    private VideoPreviewWindow? _cameraWindow;

    /// <summary>For the XAML loader only.</summary>
    public PhoneCard() => InitializeComponent();

    public PhoneCard(MainWindow home, BridgeEngine engine, AudioService audio, PhoneSession phone) : this()
    {
        _home = home; _engine = engine; _audio = audio; Phone = phone;
        Loc.ApplyTo(this);
        btnDisconnect.Click += (_, _) => _engine.Disconnect(Phone);
        btnVersionUpdate.Click += (_, _) => _home.LookForUpdate();

        camView.Attach(Phone);
        swCam.CheckedChanged += (_, _) => ToggleCamera();
        btnCamSetUp.Click += async (_, _) => await _home.SetUpCamera(install: true);
        btnCamWindow.Click += (_, _) =>
        {
            if (_cameraWindow is not null) { _cameraWindow.Activate(); return; }
            _cameraWindow = new VideoPreviewWindow(Phone);
            _cameraWindow.Closed += (_, _) => _cameraWindow = null;
            _cameraWindow.Show();
        };
        // At least the shape of the picture other apps get; taller if the sound beside it needs the room.
        camFrame.SizeChanged += (_, e) => { if (e.WidthChanged) camFrame.MinHeight = Math.Clamp(e.NewSize.Width * 9 / 16, 160, 380); };

        swMic.CheckedChanged += (_, on) => { Phone.MicOn = on; _home.Rearrange(); };
        swSpk.CheckedChanged += (_, on) => { Phone.SpeakerOn = on; _home.Rearrange(); };
        ((Avalonia.Controls.Primitives.PopupFlyoutBase)pickOutBtn.Flyout!).Opening += (_, _) => FillPicker(input: false);
        ((Avalonia.Controls.Primitives.PopupFlyoutBase)pickInBtn.Flyout!).Opening += (_, _) => FillPicker(input: true);
        btnGetCable.Click += (_, _) => _home.OpenPage("https://vb-audio.com/Cable/");
        volSlider.ValueChanged += (_, e) =>
        {
            volVal.Text = $"{e.NewValue:F0}%";
            if (!_filling) _volumeTimer.Start(); // while it is dragged, ten times a second at most
        };
        _volumeTimer.Tick += (_, _) => { _volumeTimer.Stop(); Phone.SendVolume((int)Math.Round(volSlider.Value)); };

        parts.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 720;
            if (narrow == _narrow) return;
            _narrow = narrow;
            parts.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,*");
            parts.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            Grid.SetColumn(partSound, narrow ? 0 : 1); Grid.SetRow(partSound, narrow ? 1 : 0);
            partCam.BorderThickness = new Thickness(0, 1, narrow ? 0 : 1, 0);
            stats.Columns = narrow ? 3 : 5;
        };
        if (Phone.Name.Contains("Tab") && Application.Current!.TryFindResource("IconTablet", out var tablet)) icoPhone.Data = tablet as Geometry;
        Show();
    }

    /// <summary>The phone is gone, and its card with it.</summary>
    public void Close()
    {
        _volumeTimer.Stop();
        _cameraWindow?.Close();
        camView.Detach();
    }

    public void ToggleCamera()
    {
        if (Phone.CameraRequested) Phone.StopVideo(); else Phone.StartVideo();
        ShowCamera();
    }

    /// <summary>What the connection does, in a word, and whether sound and picture get through.</summary>
    public static (string Word, bool Flows) StateOf(PhoneSession phone, bool paused) =>
        !phone.Connected ? (Loc.Tr("重连中"), false)
        // A 3.2.0 phone is in before the codes are compared, but nothing flows yet.
        : phone.AwaitingVerify ? (Loc.T("等待核对", "Compare codes"), false)
        : paused ? (Loc.Tr("已暂停"), false) : (Loc.Tr("传输中"), true);

    /// <summary>Twice a second, and whenever something was changed here.</summary>
    public void Show()
    {
        var s = Phone.Stats; var now = DateTime.UtcNow;
        double dt = Math.Max(0.1, (now - _shownUtc).TotalSeconds);
        _shownUtc = now;
        bool on = Phone.Connected;
        var (word, flows) = StateOf(Phone, _engine.Paused);
        var since = now - Phone.SinceUtc;
        string time = Loc.F("已连接 {0}:{1:D2}", "Connected {0}:{1:D2}", (int)since.TotalMinutes, since.Seconds);
        tvState.Text = flows ? "● " + time : on ? $"{word} · {time}" : word;
        tvState.Foreground = Tokens.B(flows ? "AccentText" : "Warn");
        tvName.Text = Phone.Name;
        tvSub.Text = !on ? Loc.Tr("连接中断，手机回来会自动续连")
            : $"{Phone.Peer?.Address} · {Protocol.RateHz(Phone.RateCode) / 1000} kHz"
                + (Phone.AppVersion.Length > 0 ? Loc.F(" · 手机端 {0}", " · phone app {0}", Phone.AppVersion) : "");

        latBadge.IsVisible = on && s.RttMs >= 0;
        if (latBadge.IsVisible)
        {
            var (tier, quality) = s.RttMs < 30 ? ("Accent", Loc.Tr("流畅")) : s.RttMs <= 80 ? ("Warn", Loc.Tr("一般")) : ("Error", Loc.Tr("偏高"));
            latNum.Text = $"{s.RttMs:F0}";
            latWord.Text = $" ms · {quality}";
            latNum.Foreground = latWord.Foreground = Tokens.B(tier == "Accent" ? "AccentText" : tier);
            latBadge.Background = Tokens.B(tier + "Dim");
            latBadge.BorderBrush = Tokens.B(tier + "Border");
            if ((now - _sparkUtc).TotalSeconds >= 1)
            {
                _sparkUtc = now;
                _rtt.Add(s.RttMs);
                if (_rtt.Count > 60) _rtt.RemoveAt(0);
                spark.SetPoints(_rtt);
            }
        }
        // Nothing from before the link broke may stand there as if it were current.
        string Number(double v, string format) => on ? v.ToString(format) : "--";
        int frame = Protocol.FrameSamples(Phone.RateCode) * 2;
        sparkNow.Text = Loc.F("当前 {0} ms", "Now {0} ms", s.RttMs >= 0 ? Number(s.RttMs, "F0") : "--");
        statLoss.Text = Number(s.LossPct, "F1");
        statJitter.Text = Number(s.JitterMs, "F1");
        statBuffer.Text = Number(Phone.Jb.TargetMs, "F0");
        statUp.Text = Number((s.Rx - _lastRx) * frame * 8.0 / dt / 1000, "F0");
        statDown.Text = Number((s.Tx - _lastTx) * frame * 8.0 / dt / 1000, "F0");
        _lastRx = s.Rx; _lastTx = s.Tx;

        noteVersion.IsVisible = Phone.VersionMismatch;
        if (Phone.VersionMismatch)
        {
            bool newer = Version.TryParse(Phone.AppVersion, out var theirs) && theirs > Version.Parse(Protocol.AppVersion);
            tvVersion.Text = Loc.F("手机上是 {0}，这台电脑上是 {1}。{2}", "The phone has {0}, this PC has {1}. {2}",
                Phone.AppVersion.Length > 0 ? Phone.AppVersion : Loc.Tr("未知"), Protocol.AppVersion,
                newer ? Loc.T("请更新电脑上的听说看", "Please update LisTalkCam on this PC") : Loc.T("请更新手机上的听说看", "Please update LisTalkCam on the phone"));
            btnVersionUpdate.IsVisible = newer;
        }
        ShowSound();
        ShowCamera();
        ShowMeters();
    }

    // ---------------- sound ----------------
    /// <summary>Only sound that gets through moves a meter. Otherwise both rest at zero.</summary>
    public void ShowMeters()
    {
        bool flows = StateOf(Phone, _engine.Paused).Flows;
        void Show(SegmentMeter meter, TextBlock db, bool takesPart, double level, int floor)
        {
            meter.Level = flows && takesPart ? Math.Clamp(level, 0, 1) : 0;
            db.Text = meter.Level > 0.02 ? $"{floor + meter.Level * 22:F0} dB" : "— dB";
        }
        Show(meterMic, dbMic, Phone.MicOn && Phone.SilentMic.Length == 0, Phone.MicLevel, -26);
        Show(meterSpk, dbSpk, Phone.SpeakerOn && Phone.SilentSpeaker.Length == 0, Phone.SpeakerLevel, -30);
    }

    private void ShowSound()
    {
        swMic.IsChecked = Phone.MicOn; swSpk.IsChecked = Phone.SpeakerOn;
        bodyMic.Opacity = Phone.MicOn ? 1 : 0.5; bodySpk.Opacity = Phone.SpeakerOn ? 1 : 0.5;
        // The value lives on the phone. A slider that is being dragged is ahead of it.
        if (!_volumeTimer.IsEnabled && Phone.SpeakerVolume >= 0)
        {
            _filling = true;
            volSlider.Value = Protocol.PercentForGain(Phone.SpeakerVolume);
            _filling = false;
        }

        // what each direction does, or why it is silent although it is switched on here
        string mic = "", speaker = "";
        if (Phone.AwaitingVerify) mic = speaker = Loc.T("核对验证码以后才有声音", "Sound starts once the codes have been compared");
        else if (Phone.Connected)
        {
            mic = Phone.SilentMic switch
            {
                "" => "",
                "call" => Loc.T("手机正在通话，麦克风先停下了", "The phone is in a call, so its microphone is on hold"),
                "taken" => Loc.T("手机的麦克风正被其他应用占用", "Another app is using the phone's microphone"),
                _ => Loc.T("手机上关着「麦克风 → 电脑」", "“Microphone → PC” is switched off on the phone"),
            };
            speaker = Phone.SilentSpeaker switch
            {
                "" => "",
                "muted" => Loc.T("手机上把这台电脑静音了", "This PC is muted on the phone"),
                "paused" => Loc.T("手机上有其他应用在播放，先停下了", "Another app is playing on the phone, so this is on hold"),
                _ => Loc.T("手机上关着「电脑 → 扬声器」", "“PC → Speaker” is switched off on the phone"),
            };
        }
        Say(micNote, Phone.MicOn ? mic : "", Loc.Tr("手机的声音送到电脑，当麦克风用"), "Text2");
        Say(spkNote, Phone.SpeakerOn ? speaker : "", Loc.Tr("电脑的声音送到手机播放"), "Text2");

        // the devices, and what to pick in other apps
        var output = _audio.OutputFor(Phone); var input = _audio.InputFor(Phone);
        pickOutBtn.IsEnabled = _audio.Outputs.Count != 0;
        pickInBtn.IsEnabled = _audio.Inputs.Count != 0;
        pickOutName.Text = output?.Name
            ?? (_audio.Outputs.Count == 0 ? Loc.T("未检测到播放设备", "No playback devices detected")
            : string.IsNullOrEmpty(Phone.OutputId) ? Loc.T("选择设备", "Choose a device")
            : Loc.T("上次的播放设备不可用，请选择设备", "Previous playback device unavailable — choose a device"));
        pickInName.Text = input is not null ? AudioService.Label(input)
            : _audio.Inputs.Count == 0 ? Loc.T("未检测到采集设备", "No capture sources detected")
            : Loc.T("上次的采集设备不可用，请选择设备", "Previous capture source unavailable — choose a device");
        pickOutTag.IsVisible = output is not null && AudioRoutePolicy.IsVirtual(output);
        pickInTag.IsVisible = input is not null && AudioRoutePolicy.IsVirtual(input);
        AutomationProperties.SetName(pickOutBtn, pickOutName.Text);
        AutomationProperties.SetName(pickInBtn, pickInName.Text);

        bool cable = _audio.Outputs.Any(AudioRoutePolicy.IsVirtual);
        btnGetCable.IsVisible = Phone.MicOn && !cable && _audio.Outputs.Count != 0;
        if (!Phone.MicOn) Say(outNote, "", "", "Text2");
        else if (output is null)
            Say(outNote, cable || _audio.Outputs.Count == 0 ? "" : Loc.T("这台电脑没有虚拟声卡，其他软件还不能把手机当麦克风，装一个就行。只想放出来听，在上面选一个音箱",
                "This PC has no virtual audio device, so other apps cannot use the phone as a microphone yet. Install one. To just hear the phone, choose a speaker above"), "", "Text2");
        else if (!AudioRoutePolicy.IsVirtual(output))
            Say(outNote, Loc.T("声音会直接从这个设备放出来，其他软件不能把它当麦克风", "Plays out loud on this device. Other apps cannot use it as a microphone"), "", "Text2");
        else
        {
            bool shared = _engine.Phones.Any(p => p != Phone && p.Connected && p.MicOn && _audio.OutputFor(p)?.Id == output.Id);
            Say(outNote, "", (_audio.MicEndOf(output) is { } end ? Loc.F("✓ 在其他软件里，麦克风选「{0}」", "✓ In other apps, choose “{0}” as the microphone", end.Name)
                    : Loc.T("✓ 在其他软件里，麦克风选这个虚拟声卡的录音端", "✓ In other apps, choose the recording end of this virtual device as the microphone"))
                + (shared ? Loc.T("，几台手机的声音会混在一起", ". It carries the sound of several phones") : ""), "AccentText");
        }

        if (!Phone.SpeakerOn || input is null) Say(inNote, "", "", "Text2");
        else if (Phone.Loop.LoopDetected)
            Say(inNote, Loc.T("⚠ 手机自己的声音又被发回来了，已先停下。请在上面换一个来源", "⚠ The phone's own sound was coming back to it, so this is on hold. Choose another source above"), "", "Text2");
        else if (_audio.Conflict(input))
            Say(inNote, Loc.T("⚠ 手机的声音也送到这里，再传回去会形成回路，所以没有发给手机。请在上面换一个来源", "⚠ The phone's own sound goes here too and would loop, so nothing is sent to the phone. Choose another source above"), "", "Text2");
        else
            Say(inNote, "", input.IsLoopback ? Loc.T("✓ 电脑上从这个设备播放的声音，手机也能听到", "✓ Whatever plays on this device is also heard on the phone")
                : AudioRoutePolicy.IsVirtual(input) ? Loc.T("✓ 播放到这个虚拟声卡的声音，手机能听到", "✓ Whatever is played to this virtual device is heard on the phone")
                : Loc.T("✓ 这个麦克风录到的声音，手机能听到", "✓ Whatever this microphone picks up is heard on the phone"), "AccentText");
    }

    /// <summary>A line that says what is wrong or, if nothing is, what is usual there.</summary>
    private static void Say(TextBlock line, string problem, string usual, string colour)
    {
        line.Text = problem.Length != 0 ? problem : usual;
        line.Foreground = Tokens.B(problem.Length != 0 ? "Warn" : colour);
        line.IsVisible = line.Text.Length != 0;
    }

    private void FillPicker(bool input)
    {
        var list = input ? pickInList : pickOutList;
        string? chosen = (input ? _audio.InputFor(Phone) : _audio.OutputFor(Phone))?.Id;
        list.Children.Clear();
        foreach (var d in (input ? _audio.Inputs : _audio.Outputs).OrderByDescending(d => d.Score)) // the most useful ones first
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock { Text = AudioService.Label(d), FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
            string tag = AudioRoutePolicy.IsVirtual(d) ? Loc.Tr("虚拟声卡") : d.IsLoopback && d.IsDefault ? Loc.T("电脑正在用", "In use by the PC") : "";
            if (tag.Length != 0)
            {
                var note = new TextBlock { Text = tag, FontSize = 10.5, Foreground = Tokens.B("Text3"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                Grid.SetColumn(note, 1);
                row.Children.Add(note);
            }
            var content = new StackPanel { Spacing = 2, Children = { row } };
            bool loops = input && _audio.Conflict(d);
            if (loops) content.Children.Add(new TextBlock { Text = Loc.T("手机的声音也送到这里，选它会形成回路", "The phone's own sound goes here too, so this would loop"), FontSize = 11, Foreground = Tokens.B("Warn"), TextWrapping = TextWrapping.Wrap });
            var item = new Button { Content = content, IsEnabled = !loops, Classes = { "pickitem" } };
            item.Classes.Set("sel", d.Id == chosen);
            item.Click += (_, _) =>
            {
                Phone.Choose(d, input);
                (input ? pickInBtn : pickOutBtn).Flyout!.Hide();
                _home.Rearrange();
            };
            list.Children.Add(item);
        }
    }

    // ---------------- camera ----------------
    public void ShowCamera()
    {
        var cam = _engine.DesktopCamera!;
        bool on = Phone.CameraRequested, live = Phone.CameraLive, able = Phone.Connected && Phone.CameraCapable;
        swCam.IsChecked = on;
        swCam.IsEnabled = on || able;
        camStatus.Text = live && Phone.CameraConfig is { } c
            ? (c.Rotation % 180 == 0 ? $"{c.Width}×{c.Height}" : $"{c.Height}×{c.Width}") + $" · {Phone.CameraFps} fps"
            : Loc.Tr("手机的画面送到电脑，当摄像头用");
        string note = Phone.CameraStatus;
        camHint.Text = note.Length != 0 ? note
            : !Phone.Connected ? Loc.T("手机连回来以后，再打开摄像头", "Switch the camera on once the phone is back")
            : !able ? Loc.T("手机上的听说看版本较旧，更新后才能使用摄像头", "Update LisTalkCam on the phone to use its camera")
            : Loc.T("打开开关，再到手机上点「允许」，画面就显示在这里", "Turn the switch on and tap Allow on the phone, and the picture shows here");
        camEmpty.IsVisible = !live;
        camIcon.IsVisible = !on;
        camSpinner.IsVisible = on;
        btnCamWindow.IsVisible = live;
        if (live) camView.Refresh(); else camView.Clear();
        if (!on) _cameraWindow?.Close();
        _cameraWindow?.ShowTitle(); // in the language of the moment
        var (text, colour) = Reach(cam, Phone.CameraNumber, live);
        camHowTo.Text = text; camHowTo.Foreground = Tokens.B(colour);
        btnCamSetUp.IsVisible = cam.Enabled && cam.CanSetUp;
        btnCamSetUp.IsEnabled = !cam.SettingUp;
        btnCamSetUp.Content = Loc.T("安装", "Install");
    }

    /// <summary>Do other apps get this phone's picture, and what does it take if not?</summary>
    private static (string Text, string Colour) Reach(DesktopCamera cam, int number, bool live)
    {
        string name = DesktopCamera.NameOf(number), quiet = live ? "Warn" : "Text2";
        if (!DesktopCamera.Available) return (Loc.T("这个版本不带虚拟摄像头，画面只能在这里看。", "This build has no virtual camera, so the picture is only shown here."), quiet);
        if (!cam.Enabled) return (Loc.T("「给其他软件当摄像头用」已关闭，画面只在这里显示。可以在「设置」里打开。", "“Use as a camera in other apps” is off, so the picture is only shown here. Turn it on in Settings."), quiet);
        if (cam.SettingUp) return (MainWindow.SettingUpText(), "AccentText");
        if ((cam.SetUpError ?? cam.Error(number)) is { } error) return (error, "Warn");
        if (cam.CanSetUp) return (number == 1 ? Loc.T("装上虚拟摄像头，所有软件都能选到这个画面，只需一次", "Install the virtual camera once, and every app can choose this picture")
            : Loc.T("装上虚拟摄像头，每台手机的画面都能给其他软件用，只需一次", "Install the virtual camera once, and other apps can use the picture of every phone"), quiet);
        if (!cam.Reaches(number)) return (Loc.T("在这台电脑上，其他软件只能用一台手机的画面。这一台的画面只在这里显示", "On this PC, other apps can use the picture of one phone only. This one is only shown here"), quiet);
        if (live && cam.InUse(number)) return (Loc.F("● 有软件正在使用「{0}」", "● An app is using “{0}”", name), "AccentText");
        if (live) return (Loc.F("✓ 在其他软件里，摄像头选「{0}」。列表里没有就把那个软件重开一次", "✓ In other apps, choose “{0}” as the camera. If it is not listed, reopen the app", name), "AccentText");
        return (cam.Everywhere(number) ? Loc.F("其他软件的摄像头列表里已经有「{0}」，打开开关就有画面", "Other apps list “{0}” as a camera. Turn the switch on, and they get the picture", name)
            : Loc.F("打开后，其他软件的摄像头列表里会有「{0}」", "Once it is on, other apps list “{0}” as a camera", name), "Text2");
    }
}
