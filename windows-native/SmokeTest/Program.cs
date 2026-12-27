using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using LisTalkCam;

// Headless smoke harness, first written for the 'Text1/Text3 not found' startup
// crash. Stage 1 = App.Initialize() (loads App.axaml; StyleInclude pulls in
// Styles.axaml whose StaticResource setters evaluate during Populate).
// Stage 2 = MainWindow construction (its own XAML + styles applied).
// Stage 3 (v2.2.3, FB-5) = render the custom title bar at 1x and 2x (plus
// maximized at 2x for the restore glyph) and the full window at 1x, so the
// window-control icons can be inspected for doubling/crispness.
// Usage: SmokeTest [output-dir]   (default: ./renders)
string outDir = args.Length > 0 ? args[0] : "renders";
Directory.CreateDirectory(outDir);
// Before anything reads the settings: never those of the person running this.
Environment.SetEnvironmentVariable("LISTALK_PROFILE_DIR", Directory.CreateTempSubdirectory("listalkcam-ui-").FullName);

try
{
    var builder = AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    builder.SetupWithoutStarting();
    Console.WriteLine("SMOKE: APP INITIALIZED OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: APP INITIALIZE FAILED");
    Console.WriteLine(ex.ToString());
    return 1;
}

MainWindow window;
try
{
    window = new MainWindow();
    Console.WriteLine("SMOKE: MAINWINDOW CONSTRUCTED OK");
    window.Show();
    Console.WriteLine("SMOKE: MAINWINDOW SHOWN OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: MAINWINDOW FAILED");
    Console.WriteLine(ex.ToString());
    return 2;
}

try
{
    Dispatcher.UIThread.RunJobs();
    var titleBar = window.FindControl<Border>("titleBar")
        ?? throw new InvalidOperationException("titleBar not found");
    SaveRender(titleBar, Path.Combine(outDir, "titlebar-1x.png"), 96);
    SaveRender(titleBar, Path.Combine(outDir, "titlebar-2x.png"), 192);
    SaveRender(window, Path.Combine(outDir, "window-1x.png"), 96);

    // ---- Title-bar glyph pixel assertions (board item #1) ----
    // The minimize glyph once shipped as a zero-height stroke geometry
    // (M2,6 L10,6 under Stretch=Uniform) and rasterized to literally 0
    // pixels while every other check passed. Count non-background
    // pixels inside each button's glyph box so an invisible or
    // near-invisible glyph fails HERE instead of on a user's screen.
    int glyphFails = 0;
    void GAssert(bool cond, string what)
    {
        Console.WriteLine($"SMOKE: glyph-assert {(cond ? "ok" : "FAILED")}: {what}");
        if (!cond) glyphFails++;
    }
    int GlyphPixels(Control glyph, double dpi)
    {
        using var bmp = RenderBitmap(titleBar, dpi);
        var (px, _, _, stride) = ReadPixels(bmp);
        var tl = glyph.TranslatePoint(new Point(0, 0), titleBar)
            ?? throw new InvalidOperationException("glyph is not inside titleBar");
        double scale = dpi / 96.0;
        var rect = new PixelRect(
            Math.Max(0, (int)Math.Floor(tl.X * scale)), Math.Max(0, (int)Math.Floor(tl.Y * scale)),
            Math.Max(1, (int)Math.Ceiling(glyph.Bounds.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(glyph.Bounds.Height * scale)));
        return CountNonBackground(px, stride, rect);
    }
    var btnMin = window.FindControl<Button>("btnMin")
        ?? throw new InvalidOperationException("btnMin not found");
    var btnCloseWin = window.FindControl<Button>("btnCloseWin")
        ?? throw new InvalidOperationException("btnCloseWin not found");
    var pathMin = btnMin.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First();
    var pathClose = btnCloseWin.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First();
    var pathMax = window.FindControl<Avalonia.Controls.Shapes.Path>("pathMaxIcon")
        ?? throw new InvalidOperationException("pathMaxIcon not found");
    int min1 = GlyphPixels(pathMin, 96), max1 = GlyphPixels(pathMax, 96), close1 = GlyphPixels(pathClose, 96);
    Console.WriteLine($"SMOKE: glyph pixels @1x: btnMin={min1} btnMax={max1} btnClose={close1}");
    GAssert(min1 > 12, $"btnMin glyph visible @1x ({min1} px)");
    GAssert(max1 > 12, $"btnMax glyph visible @1x ({max1} px)");
    GAssert(close1 > 12, $"btnClose glyph visible @1x ({close1} px)");
    int min2 = GlyphPixels(pathMin, 192), max2 = GlyphPixels(pathMax, 192), close2 = GlyphPixels(pathClose, 192);
    Console.WriteLine($"SMOKE: glyph pixels @2x: btnMin={min2} btnMax={max2} btnClose={close2}");
    GAssert(min2 > 30, $"btnMin glyph visible @2x ({min2} px)");
    GAssert(max2 > 30, $"btnMax glyph visible @2x ({max2} px)");
    GAssert(close2 > 30, $"btnClose glyph visible @2x ({close2} px)");

    window.WindowState = WindowState.Maximized;
    Dispatcher.UIThread.RunJobs();
    SaveRender(titleBar, Path.Combine(outDir, "titlebar-max-2x.png"), 192);
    var pathRestore = window.FindControl<Avalonia.Controls.Shapes.Path>("pathRestoreIcon")
        ?? throw new InvalidOperationException("pathRestoreIcon not found");
    int restore2 = GlyphPixels(pathRestore, 192);
    Console.WriteLine($"SMOKE: glyph pixels @2x maximized: btnRestore={restore2}");
    GAssert(restore2 > 30, $"btnRestore glyph visible @2x maximized ({restore2} px)");
    window.WindowState = WindowState.Normal;
    Dispatcher.UIThread.RunJobs();
    if (glyphFails > 0) throw new InvalidOperationException($"{glyphFails} title-bar glyph assertion(s) failed");
    Console.WriteLine("SMOKE: RENDERS OK -> " + Path.GetFullPath(outDir));
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: RENDER FAILED");
    Console.WriteLine(ex.ToString());
    return 3;
}

try
{
    // ---- Stage 4 (v2.2.3, FB-9): token resolution diagnostics + channel
    // toggle ON/OFF renders. Tokens.B() (Controls.cs) resolves design
    // tokens via Application.Current.Resources[key] and falls back to
    // MAGENTA on a miss — if that path misses at runtime, code-drawn
    // controls (switches, meters) render magenta and switch ON/OFF
    // become indistinguishable (Mix of magenta with magenta). Print
    // what each lookup path actually returns for the switch tokens.
    Console.WriteLine("SMOKE: --- FB-9 token diagnostics ---");
    foreach (var key in new[] { "Accent", "AccentDim", "AccentEnd", "OnAccent", "Sky", "SkyDim", "TrackOff", "KnobOff" })
    {
        object? viaApp = null;
        try { viaApp = Application.Current?.Resources[key]; } catch (Exception ex) { viaApp = "THREW " + ex.GetType().Name; }
        var foundHost = window.TryFindResource(key, out var viaHost);
        // The path Tokens.B() uses in production (FB-9 fix): TryFindResource
        // on the Application. The raw Resources[key] indexer does NOT
        // traverse merged dictionaries (printed for the record).
        object? viaAppFind = null;
        var foundApp = Application.Current is { } appCur && appCur.TryFindResource(key, out viaAppFind);
        Console.WriteLine($"SMOKE: token {key}: appIndexer={DescribeBrush(viaApp)} appTryFind={(foundApp ? DescribeBrush(viaAppFind) : "MISS")} hostLookup={(foundHost ? DescribeBrush(viaHost) : "MISS")}");
        if (!foundApp) throw new InvalidOperationException($"token {key} not resolvable via Application.TryFindResource — Tokens.B would fall back");
    }

    var swMic = window.FindControl<SwitchControl>("swMic")
        ?? throw new InvalidOperationException("swMic not found");
    var swSpk = window.FindControl<SwitchControl>("swSpk")
        ?? throw new InvalidOperationException("swSpk not found");
    // The channel card that hosts the mic switch (walk up to the card Border).
    Control card = swMic;
    while (card.Parent is Control p && card is not Border) card = p;

    swMic.IsChecked = true; swSpk.IsChecked = true;
    Dispatcher.UIThread.RunJobs();
    SaveRender(card, Path.Combine(outDir, "toggles-on.png"), 192);
    SaveRender(window, Path.Combine(outDir, "session-on.png"), 192);
    swMic.IsChecked = false; swSpk.IsChecked = false;
    Dispatcher.UIThread.RunJobs();
    SaveRender(card, Path.Combine(outDir, "toggles-off.png"), 192);
    SaveRender(window, Path.Combine(outDir, "session-off.png"), 192);
    swMic.IsChecked = true; swSpk.IsChecked = true;
    Console.WriteLine("SMOKE: FB-9 RENDERS OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: FB-9 STAGE FAILED");
    Console.WriteLine(ex.ToString());
    return 4;
}

try
{
    // ---- Stage 5 (wave 2): state-fed renders + assertions. The window's
    // engine is a REAL BridgeEngine; we drive it into the connected /
    // paused / reconnecting states by writing its session properties
    // through reflection (private setters) and invoking the window's
    // private Poll() — the same code path the 500 ms timer drives in
    // production. Assertions read the actual control texts, so a
    // state-display regression of the B-03/B-06/B-07 class fails here
    // instead of reaching a real machine.
    Console.WriteLine("SMOKE: --- state-fed stage ---");
    int stateFails = 0;
    void Assert(bool cond, string what)
    {
        Console.WriteLine($"SMOKE: state-assert {(cond ? "ok" : "FAILED")}: {what}");
        if (!cond) stateFails++;
    }
    static void SetBacking(object obj, string prop, object? value)
    {
        var t = obj.GetType();
        var p = t.GetProperty(prop) ?? throw new InvalidOperationException($"property {prop} not found on {t.Name}");
        var setter = p.GetSetMethod(true);
        if (setter is not null) { setter.Invoke(obj, new[] { value }); return; }
        var f = t.GetField($"<{prop}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"backing field for {prop} not found on {t.Name}");
        f.SetValue(obj, value);
    }
    static void SetField(object obj, string name, object? value)
    {
        var f = obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"field {name} not found on {obj.GetType().Name}");
        f.SetValue(obj, value);
    }
    static object? GetField(object obj, string name) =>
        obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj);
    static void Invoke(object obj, string method) =>
        (obj.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"method {method} not found on {obj.GetType().Name}")).Invoke(obj, null);
    string Text(string name) => window.FindControl<TextBlock>(name)?.Text ?? "<missing>";

    var engine = (BridgeEngine)(GetField(window, "_engine")
        ?? throw new InvalidOperationException("_engine not found"));

    // The toggle path below persists settings; keep the developer's
    // settings file byte-identical afterwards.
    string settingsPath = AppSettings.FilePath;
    byte[]? backup = File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
    void RestoreSettings()
    {
        if (backup is not null) File.WriteAllBytes(settingsPath, backup);
        else if (File.Exists(settingsPath)) File.Delete(settingsPath);
    }

    // -- fed state: connected & streaming --
    SetBacking(engine, "Connected", true);
    SetBacking(engine, "Peer", new IPEndPoint(IPAddress.Loopback, Protocol.Port));
    SetBacking(engine, "PeerName", "Smoke Phone");
    SetBacking(engine, "PhoneAppVersion", Protocol.AppVersion);
    SetBacking(engine, "PhoneProtoVersion", Protocol.ProtoVersion);
    SetField(engine, "_lastRxUtc", DateTime.UtcNow); // keep the 5 s link-death check quiet
    engine.Stats.RttMs = 12;
    engine.Stats.Rx = 2000; engine.Stats.Tx = 1800;
    SetField(window, "_selOutput", null); // the same on machines with and without a virtual device
    Invoke(window, "Poll");
    Dispatcher.UIThread.RunJobs();
    Assert(window.FindControl<Control>("hero")?.IsVisible == true, "connected: the phone is named");
    // One phone, one card: what it does for this PC is not spread over the page.
    var cardPhone = window.FindControl<Border>("cardPhone") ?? throw new InvalidOperationException("cardPhone not found");
    var apart = new[] { "heroName", "btnDisconnect", "swCam", "camView", "swMic", "meterMic", "pickOutBtn", "swSpk", "meterSpk", "pickInBtn", "volSlider", "connectionDetails" }
        .Where(n => window.FindControl<Control>(n) is not { } c || !cardPhone.IsLogicalAncestorOf(c)).ToList();
    Assert(apart.Count == 0, "connected: camera, microphone and speaker are in the phone's card " + string.Join(" ", apart));
    var switches = window.GetLogicalDescendants().OfType<SwitchControl>().Select(s => (s.Name, s.IsChecked, Peer: ControlAutomationPeer.CreatePeerForElement(s))).ToList();
    var mute = switches.Where(s => string.IsNullOrWhiteSpace(s.Peer.GetName())
        || (s.Peer as IToggleProvider)?.ToggleState != (s.IsChecked ? ToggleState.On : ToggleState.Off)).Select(s => s.Name).ToList();
    Assert(switches.Count >= 9 && mute.Count == 0, $"{switches.Count} switches tell a screen reader what they are for and whether they are on " + string.Join(" ", mute));
    Assert(Text("devStatusWord") == Loc.Tr("传输中"), "connected: status word 传输中");
    Assert(Text("heroEyebrow") == Loc.Tr("● 已连接手机"), "connected: hero eyebrow");
    Assert(Text("statLoss") != "--", "connected: stats strip live");
    Assert(Text("sideConnTitle").Contains("Smoke Phone"), "connected: sidebar names the peer");
    // board item #1: without a virtual device the mic channel is of no use
    // to other apps -> the hint must show, with its sound-settings action.
    Assert(window.FindControl<Border>("bannerVdev")?.IsVisible == true, "connected: vdev hint banner visible (no virtual device)");
    Assert(Text("tvVdevWarn").Length > 0, "connected: vdev hint says what is missing");
    Assert(window.FindControl<Button>("btnOpenDriverDir")?.IsVisible == true, "connected: vdev hint offers the sound settings");
    SaveRender(window, Path.Combine(outDir, "state-connected.png"), 96);

    // -- fed state: the camera is on --
    SetField(engine, "_lastRxUtc", DateTime.UtcNow);
    SetField(engine, "_cameraRequest", "smoke");
    Invoke(window, "UpdateCamera");
    Dispatcher.UIThread.RunJobs();
    Assert(window.FindControl<SwitchControl>("swCam")?.IsChecked == true && Text("camHint") == engine.CameraStatus && Text("camHint").Length > 0,
        "camera asked for: the switch is on and the card says what to do on the phone");
    SaveRender(window, Path.Combine(outDir, "state-camera-asking.png"), 96);
    SetField(engine, "_latestFrame", TestPicture(640, 360));
    SetField(engine, "_latestFrameW", 640);
    SetField(engine, "_latestFrameH", 360);
    SetField(engine, "_latestFrameIndex", 1L);
    SetBacking(engine, "CurrentVideoConfig", new VideoStreamConfig(640, 360, 15, 0, false, "back", null));
    SetBacking(engine, "VideoStreaming", true);
    SetField(engine, "_lastRxUtc", DateTime.UtcNow);
    // Other apps get it through the system camera, which an administrator has to allow once. Nothing of this PC is touched.
    var otherApps = engine.DesktopCamera!;
    void CameraIs(bool canSetUp = false, bool settingUp = false, bool isSetUp = false)
    {
        SetBacking(otherApps, "CanSetUp", canSetUp); SetBacking(otherApps, "SettingUp", settingUp); SetBacking(otherApps, "IsSetUp", isSetUp);
        SetField(GetField(otherApps, "_system")!, "_listed", isSetUp);
        Invoke(window, "UpdateCamera");
        Dispatcher.UIThread.RunJobs();
    }
    Button Press(string name) => window.FindControl<Button>(name)!;
    CameraIs(canSetUp: true);
    Assert(window.FindControl<CameraView>("camView")?.HasPicture == true && window.FindControl<Control>("camEmpty")?.IsVisible == false,
        "camera on: the picture is in the card");
    Assert(Press("btnCamSetUp") is { IsVisible: true, IsEnabled: true } && Press("btnSystemCam") is { IsVisible: true, IsEnabled: true } && Equals(Press("btnCamSetUp").Content, Press("btnSystemCam").Content),
        "virtual camera not installed: offered beside the picture and in the settings");
    SaveRender(window, Path.Combine(outDir, "state-camera-offer.png"), 96);
    string offered = Text("camHowTo");
    CameraIs(canSetUp: true, settingUp: true);
    Assert(!Press("btnCamSetUp").IsEnabled && !Press("btnSystemCam").IsEnabled && Text("camHowTo") == Text("tvSystemCam") && Text("camHowTo") != offered,
        "while Windows asks for an administrator: both places say so, and there is nothing to press twice");
    CameraIs(isSetUp: true);
    Assert(!Press("btnCamSetUp").IsVisible && Text("camHowTo").Contains("LisTalkCam") && Press("btnSystemCam").IsVisible && !Equals(Press("btnCamSetUp").Content, Press("btnSystemCam").Content),
        "installed: the card names the camera to choose, and the settings can remove it");
    SaveRender(window, Path.Combine(outDir, "state-camera.png"), 96);
    window.Width = window.MinWidth;
    Dispatcher.UIThread.RunJobs();
    SaveRender(window, Path.Combine(outDir, "state-camera-narrow.png"), 96);
    var frame = window.FindControl<Border>("camFrame")!;
    Assert(Math.Abs(frame.Bounds.Width * 9 / 16 - frame.Bounds.Height) < 2, $"camera on: a 16:9 picture in a narrow window too ({frame.Bounds.Width:F0}x{frame.Bounds.Height:F0})");
    window.Width = 1160;
    engine.StopVideo();
    Invoke(window, "UpdateCamera");
    Dispatcher.UIThread.RunJobs();
    Assert(window.FindControl<CameraView>("camView")?.HasPicture == false && window.FindControl<SwitchControl>("swCam")?.IsChecked == false,
        "camera off: no picture is left standing");

    // -- fed state: paused (through the real TogglePause path) --
    SetField(engine, "_lastRxUtc", DateTime.UtcNow);
    Invoke(window, "TogglePause");
    Dispatcher.UIThread.RunJobs();
    Assert(Text("devStatusWord") == Loc.Tr("已暂停"), "paused: status word 已暂停");
    Assert(Text("heroEyebrow").StartsWith(Loc.Tr("已暂停")), "paused: hero eyebrow not LIVE (B-06)");
    var btnPause = window.FindControl<Button>("btnPause")
        ?? throw new InvalidOperationException("btnPause not found");
    Assert((btnPause.Content as string) == Loc.Tr("恢复传输"), "paused: pause button offers resume (B-03)");
    Assert(Text("sideConnTitle").Contains(Loc.Tr("已暂停")), "paused: sidebar says 已暂停 (B-03)");
    SaveRender(window, Path.Combine(outDir, "state-paused.png"), 96);
    SetField(engine, "_lastRxUtc", DateTime.UtcNow);
    Invoke(window, "TogglePause"); // resume for the next state
    Dispatcher.UIThread.RunJobs();

    // -- fed state: reconnecting (link death: Connected drops, Peer stays) --
    SetBacking(engine, "Connected", false);
    Invoke(window, "Poll");
    Dispatcher.UIThread.RunJobs();
    Assert(Text("devStatusWord") == Loc.Tr("重连中"), "reconnecting: status word 重连中");
    Assert(Text("heroEyebrow") == Loc.Tr("重连中 · 连接中断"), "reconnecting: hero eyebrow not LIVE (B-06)");
    Assert(Text("heroSub") == Loc.Tr("连接中断 · 正在重连，手机回来会自动续连"), "reconnecting: hero sub not stale (B-06)");
    Assert(Text("heroName") == "Smoke Phone", "reconnecting: hero keeps the last peer name");
    Assert(Text("statLoss") == "--" && Text("statJitter") == "--" && Text("statBuffer") == "--"
        && Text("statUp") == "--" && Text("statDown") == "--", "reconnecting: stats strip cleared (B-07)");
    Assert(window.FindControl<Border>("bannerVdev")?.IsVisible == false, "reconnecting: vdev hint hidden while not connected");
    SaveRender(window, Path.Combine(outDir, "state-reconnecting.png"), 96);

    // -- a new phone, over a real key exchange: nobody is in before both ends have confirmed the code --
    var phoneEnd = SecureChannel.Call();
    var pcEnd = SecureChannel.Answer(phoneEnd.Sid, phoneEnd.First().AsSpan(Protocol.HeaderSize))!;
    phoneEnd.OnSecond(pcEnd.Second().AsSpan(Protocol.HeaderSize));
    pcEnd.OnThird(phoneEnd.Third([]).AsSpan(Protocol.HeaderSize), out _);
    var link = Activator.CreateInstance(typeof(BridgeEngine).GetNestedType("Link", BindingFlags.NonPublic)!, pcEnd);
    if (GetField(engine, "_udp") is null) SetField(engine, "_udp", new UdpClient(0)); // the usual port may be taken here
    void Greet(bool confirmed)
    {
        typeof(BridgeEngine).GetMethod("HandleHello", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(engine,
            [JsonSerializer.SerializeToUtf8Bytes(new { deviceId = "smoke-new", name = "New Phone", appVersion = Protocol.AppVersion, protoVersion = Protocol.ProtoVersion, compare = confirmed }),
             new IPEndPoint(IPAddress.Loopback, 9), link]);
        Invoke(window, "Poll");
        Dispatcher.UIThread.RunJobs();
    }
    bool Shown(string name) => window.FindControl<Control>(name)!.IsVisible;
    var settingsNow = (AppSettings)GetField(window, "_settings")!;
    var configNow = (AppConfig)GetField(window, "_config")!;
    Greet(false);
    Assert(Shown("verifyBar") && Text("tvVerifyCode").Replace(" ", "") == phoneEnd.VerifyCode && Text("tvVerify").Contains("New Phone"),
        "new phone: its code is on this screen");
    Assert(Shown("btnVerifyOk") && Shown("btnVerifyNo") && !Shown("bannerAsk") && !engine.Connected, "new phone: one question, and it is not in yet");
    SaveRender(window, Path.Combine(outDir, "state-codes.png"), 96);
    window.FindControl<Button>("btnVerifyOk")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Dispatcher.UIThread.RunJobs();
    Assert(Shown("verifyBar") && !Shown("btnVerifyOk") && !engine.Connected, "confirmed here only: the phone's turn, still not in");
    SaveRender(window, Path.Combine(outDir, "state-codes-phone.png"), 96);
    Greet(true);
    Assert(engine.Connected && configNow.PairedPhones.ContainsKey("smoke-new") && !Shown("verifyBar") && Text("devStatusWord") == Loc.Tr("传输中"),
        "confirmed at both ends: in, paired and nothing left to answer");

    // -- sound that nobody hears moves no meter, and the card says why --
    engine.Stats.LevelIn = engine.Stats.LevelOut = 0.6;
    Invoke(window, "PollMeters");
    double Level(string name) => window.FindControl<SegmentMeter>(name)!.Level;
    Assert(Level("meterMic") > 0.5 && Level("meterSpk") > 0.5, "both ends take part: the meters move");
    string usual = Text("spkNote");
    SetBacking(engine, "PhoneMic", "taken"); SetBacking(engine, "PhoneSpeaker", "off");
    Invoke(window, "PollMeters"); Invoke(window, "Poll");
    Dispatcher.UIThread.RunJobs();
    Assert(Level("meterMic") == 0 && Level("meterSpk") == 0 && Text("spkNote") != usual, "silent at the phone: the meters rest and the card says why");
    SaveRender(window, Path.Combine(outDir, "state-phone-silent.png"), 96);
    settingsNow.PcToPhone = false; Invoke(window, "Poll");
    Assert(Text("spkNote") == usual, "switched off here: no remark about the phone");
    settingsNow.PcToPhone = true;
    SetBacking(engine, "PhoneMic", ""); SetBacking(engine, "PhoneSpeaker", "");
    engine.RemovePhone("smoke-new");

    RestoreSettings();

    // -- B-03 restart case: persisted Paused=true must label the buttons
    // correctly in a FRESH window, before any toggle happens. Seed the
    // real settings file, construct, assert, restore the file verbatim.
    try
    {
        var seeded = AppSettings.Load();
        seeded.Paused = true;
        seeded.Save();
        var w2 = new MainWindow();
        w2.Show();
        Dispatcher.UIThread.RunJobs();
        var btn2 = w2.FindControl<Button>("btnPause")
            ?? throw new InvalidOperationException("btnPause not found in second window");
        Assert((btn2.Content as string) == Loc.Tr("恢复传输"), "restart(Paused=true): pause button offers resume (B-03)");
        var trayPause = GetField(w2, "_trayPause") as NativeMenuItem;
        Assert(trayPause?.Header == Loc.Tr("恢复传输"), "restart(Paused=true): tray item offers resume (B-03)");
        w2.Hide();
    }
    finally { RestoreSettings(); }

    if (stateFails > 0) throw new InvalidOperationException($"{stateFails} state assertion(s) failed");
    Console.WriteLine("SMOKE: STATE STAGE OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: STATE STAGE FAILED");
    Console.WriteLine(ex.ToString());
    return 5;
}

try
{
    // ---- Stage 6: the separate camera window shows a picture that has arrived.
    Console.WriteLine("SMOKE: --- camera window stage ---");
    var vengine = new BridgeEngine(AppConfig.Load(), AppSettings.Load());
    void VSetField(string name, object? value) =>
        (typeof(BridgeEngine).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"field {name} not found")).SetValue(vengine, value);
    VSetField("_latestFrame", TestPicture(320, 240));
    VSetField("_latestFrameW", 320);
    VSetField("_latestFrameH", 240);
    VSetField("_latestFrameIndex", 1L);
    typeof(BridgeEngine).GetProperty("CurrentVideoConfig")!.SetValue(vengine, new VideoStreamConfig(320, 240, 15, 0, false, "back", null));
    var preview = new VideoPreviewWindow(vengine);
    preview.Show();
    Dispatcher.UIThread.RunJobs();
    SaveRender(preview, Path.Combine(outDir, "camera-window.png"), 96);
    if (preview.FindControl<CameraView>("view")?.HasPicture != true) throw new InvalidOperationException("the camera window stays empty");
    preview.Close();
    Console.WriteLine("SMOKE: CAMERA WINDOW OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: CAMERA WINDOW FAILED");
    Console.WriteLine(ex.ToString());
    return 6;
}

try
{
    // ---- Stage 7 (board item #2): bilingual coverage. Seed the real
    // settings file with each Language value ("" / "zh" / "en") and
    // construct a fresh MainWindow — the ctor applies the persisted
    // override through the production path (AppSettings -> Loc). Walk
    // every visible string in the tree (all pages are in the tree even
    // when not shown) plus the tray headers:
    //   EN mode: no CJK anywhere outside the brand/device whitelist.
    //   ZH mode: no collected string equals an English Map value.
    // Live switching is exercised both ways via the private SetLanguage
    // (the Settings segmented control's handler). Settings + config
    // files are restored byte-identical afterwards (Stage 5 discipline).
    Console.WriteLine("SMOKE: --- language stage ---");
    int langFails = 0;
    void LAssert(bool cond, string what)
    {
        Console.WriteLine($"SMOKE: lang-assert {(cond ? "ok" : "FAILED")}: {what}");
        if (!cond) langFails++;
    }
    static object? LGetField(object obj, string name) =>
        obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj);
    static void LInvoke(object obj, string method, params object?[] args) =>
        (obj.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"method {method} not found on {obj.GetType().Name}")).Invoke(obj, args);

    string[] cjkWhitelist = { "中文" }; // the language names stay in their own script
    static bool HasCjk(string s) => s.Any(c => c is >= '一' and <= '鿿');
    var enValues = new HashSet<string>(Loc.Map.Values
        .Where(v => v.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') >= 2)
        .Where(v => v != "English")); // the language option label is "English" in both modes by design

    List<string> CollectTexts(Control root, MainWindow w)
    {
        var texts = new List<string>();
        // Logical tree, same as Loc.ApplyTo: hidden pages and unscrolled
        // ScrollViewer content have no visual descendants — a visual walk
        // would share ApplyTo's old blind spot and pass vacuously.
        foreach (var v in root.GetLogicalDescendants())
        {
            if (v is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) texts.Add(tb.Text!);
            if (v is Button b && b.Content is string bs && bs.Length > 0) texts.Add(bs);
            if (v is Control c && ToolTip.GetTip(c) is string ts && ts.Length > 0) texts.Add(ts);
        }
        foreach (var f in new[] { "_trayStatus", "_trayPause", "_trayMic", "_traySpk", "_trayCam", "_trayDisc", "_trayOpen", "_traySettings", "_trayExit" })
            if (LGetField(w, f) is NativeMenuItem item && !string.IsNullOrEmpty(item.Header)) texts.Add(item.Header!);
        return texts;
    }
    void AssertNoCjk(MainWindow w, string label)
    {
        var texts = CollectTexts(w, w);
        var bad = texts.Where(t => HasCjk(t) && !cjkWhitelist.Any(x => t.Contains(x))).Distinct().ToList();
        foreach (var b in bad) Console.WriteLine($"SMOKE: lang-offender [{label}]: {b}");
        LAssert(bad.Count == 0, $"{label}: no CJK in {texts.Count} walked texts");
        LAssert(w.Title == "LisTalkCam", $"{label}: one name, LisTalkCam");
    }
    void AssertNoEnglish(MainWindow w, string label)
    {
        var texts = CollectTexts(w, w);
        var bad = texts.Where(t => enValues.Contains(t)).Distinct().ToList();
        foreach (var b in bad) Console.WriteLine($"SMOKE: lang-offender [{label}]: {b}");
        LAssert(bad.Count == 0, $"{label}: no English Map values in {texts.Count} walked texts");
        // 听说看 is the app, 「LisTalkCam」 in quotes the camera other apps list. Nothing else may mix them.
        var mixed = texts.Where(t => t.Replace("「LisTalkCam」", "").Contains("LisTalkCam", StringComparison.OrdinalIgnoreCase)
            && !t.StartsWith("github.com/")).Distinct().ToList();
        foreach (var m in mixed) Console.WriteLine($"SMOKE: name-offender [{label}]: {m}");
        LAssert(mixed.Count == 0 && w.Title == "听说看", $"{label}: one name, 听说看");
    }
    void ShowSettingsPage(MainWindow w)
    {
        foreach (var name in new[] { "pageDevice", "pageDiscover", "pageAbout" })
            if (w.FindControl<Grid>(name) is { } g) g.IsVisible = false;
        if (w.FindControl<Grid>("pageSettings") is { } s) s.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
    }
    void ScrollSettingsToBottom(MainWindow w)
    {
        if (w.FindControl<Grid>("pageSettings") is { } s
            && s.GetLogicalDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } sv)
        {
            sv.Offset = new Vector(0, double.MaxValue);
            Dispatcher.UIThread.RunJobs();
        }
    }

    string settingsPath2 = AppSettings.FilePath;
    byte[]? settingsBackup = File.Exists(settingsPath2) ? File.ReadAllBytes(settingsPath2) : null;
    string configPath = AppConfig.FilePath;
    byte[]? configBackup = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
    void RestoreFiles()
    {
        if (settingsBackup is not null) File.WriteAllBytes(settingsPath2, settingsBackup);
        else if (File.Exists(settingsPath2)) File.Delete(settingsPath2);
        if (configBackup is not null) File.WriteAllBytes(configPath, configBackup);
        else if (File.Exists(configPath)) File.Delete(configPath);
    }
    try
    {
        File.WriteAllText(configPath, "{}"); // clean identity: no paired phones with user-data names in the tree
        void SeedLang(string lang)
        {
            var s = AppSettings.Load();
            s.Language = lang;
            s.Save();
        }

        // -- persisted EN: fresh window renders English end to end --
        SeedLang("en");
        var wEn = new MainWindow();
        wEn.Show();
        Dispatcher.UIThread.RunJobs();
        LAssert(!Loc.IsZh, "seeded Language=en: Loc.IsZh == false after ctor");
        LAssert(AppSettings.Load().Language == "en", "seeded Language=en survives the ctor (new field not dropped)");
        LAssert(wEn.FindControl<SegmentedControl>("segLanguage") is not null, "settings page has the segLanguage control");
        AssertNoCjk(wEn, "en-fresh");
        // Lines already logged keep their language when it is switched; a fresh window has none of those.
        string log = wEn.FindControl<TextBox>("txtLog")?.Text ?? "";
        LAssert(log.Length > 0 && !HasCjk(log), $"en-fresh: the log is in English:\n{log}");
        SaveRender(wEn, Path.Combine(outDir, "window-en-1x.png"), 96);
        ShowSettingsPage(wEn);
        SaveRender(wEn, Path.Combine(outDir, "settings-en-1x.png"), 96);
        ScrollSettingsToBottom(wEn);
        SaveRender(wEn, Path.Combine(outDir, "settings-en-bottom-1x.png"), 96);

        // -- live switch EN -> ZH on the same window --
        LInvoke(wEn, "SetLanguage", "zh");
        Dispatcher.UIThread.RunJobs();
        LAssert(Loc.IsZh, "live switch to zh: Loc.IsZh == true");
        LAssert(AppSettings.Load().Language == "zh", "live switch to zh persisted");
        AssertNoEnglish(wEn, "en-window-live-zh");

        // -- persisted ZH: fresh window renders Chinese end to end --
        SeedLang("zh");
        var wZh = new MainWindow();
        wZh.Show();
        Dispatcher.UIThread.RunJobs();
        LAssert(Loc.IsZh, "seeded Language=zh: Loc.IsZh == true after ctor");
        AssertNoEnglish(wZh, "zh-fresh");
        SaveRender(wZh, Path.Combine(outDir, "window-zh-1x.png"), 96);
        ShowSettingsPage(wZh);
        SaveRender(wZh, Path.Combine(outDir, "settings-zh-1x.png"), 96);
        ScrollSettingsToBottom(wZh);
        SaveRender(wZh, Path.Combine(outDir, "settings-zh-bottom-1x.png"), 96);

        // -- live switch ZH -> EN, then the preview window in EN --
        LInvoke(wZh, "SetLanguage", "en");
        Dispatcher.UIThread.RunJobs();
        AssertNoCjk(wZh, "zh-window-live-en");
        var vengine2 = new BridgeEngine(AppConfig.Load(), AppSettings.Load());
        var preview2 = new VideoPreviewWindow(vengine2);
        preview2.Show();
        Dispatcher.UIThread.RunJobs();
        LAssert(preview2.Title == "Phone camera - LisTalkCam", "preview window title is in English");
        preview2.Close();
        wEn.Hide();
        wZh.Hide();
    }
    finally
    {
        RestoreFiles();
        Loc.Override = null;
    }

    if (langFails > 0) throw new InvalidOperationException($"{langFails} language assertion(s) failed");
    Console.WriteLine("SMOKE: LANGUAGE STAGE OK");
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE: LANGUAGE STAGE FAILED");
    Console.WriteLine(ex.ToString());
    return 7;
}

Console.WriteLine("SMOKE: PASS");
return 0;

static byte[] TestPicture(int width, int height)
{
    var bgra = new byte[width * height * 4];
    for (int i = 0; i < bgra.Length; i++) bgra[i] = i % 4 == 3 ? (byte)255 : (byte)(i / 4 % width * (i % 4 + 1));
    return bgra;
}

static string DescribeBrush(object? o) => o switch
{
    null => "null",
    Avalonia.Media.ISolidColorBrush s => "solid " + s.Color.ToString(),
    Avalonia.Media.IBrush b => b.GetType().Name,
    _ => o.GetType().Name,
};

static RenderTargetBitmap RenderBitmap(Control control, double dpi)
{
    Dispatcher.UIThread.RunJobs();
    double scale = dpi / 96.0;
    var size = control.Bounds.Size;
    var pixels = new PixelSize(
        Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
        Math.Max(1, (int)Math.Ceiling(size.Height * scale)));
    var bitmap = new RenderTargetBitmap(pixels, new Vector(dpi, dpi));
    bitmap.Render(control);
    return bitmap;
}

static void SaveRender(Control control, string path, double dpi)
{
    using var bitmap = RenderBitmap(control, dpi);
    bitmap.Save(path);
    Console.WriteLine($"SMOKE: saved {path} ({bitmap.PixelSize.Width}x{bitmap.PixelSize.Height})");
}

static (byte[] px, int w, int h, int stride) ReadPixels(RenderTargetBitmap bmp)
{
    var size = bmp.PixelSize;
    int stride = size.Width * 4; // Bgra8888
    var buf = new byte[stride * size.Height];
    var handle = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
    try { bmp.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(), buf.Length, stride); }
    finally { handle.Free(); }
    return (buf, size.Width, size.Height, stride);
}

/// <summary>Pixels inside <paramref name="rect"/> whose colour differs
/// from the title-bar background (sampled at pixel (4,4), bare BgTop) by
/// a summed-channel distance &gt; 60 — the same metric used to quantify
/// the invisible-minimize bug offline (baseline: btnMin = 0).</summary>
static int CountNonBackground(byte[] px, int stride, PixelRect rect)
{
    int bgOff = 4 * stride + 4 * 4;
    int bb = px[bgOff], bg = px[bgOff + 1], br = px[bgOff + 2];
    int n = 0;
    for (int y = rect.Y; y < rect.Y + rect.Height; y++)
        for (int x = rect.X; x < rect.X + rect.Width; x++)
        {
            int o = y * stride + x * 4;
            int d = Math.Abs(px[o] - bb) + Math.Abs(px[o + 1] - bg) + Math.Abs(px[o + 2] - br);
            if (d > 60) n++;
        }
    return n;
}
