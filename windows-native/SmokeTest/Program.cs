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

    var first = Come(window, "smoke-1", "Smoke Phone");
    Control part = Sw(first, "swMic");
    while (part.Parent is Control p && part is not Border) part = p;
    Dispatcher.UIThread.RunJobs();
    SaveRender(part, Path.Combine(outDir, "toggles-on.png"), 192);
    Sw(first, "swMic").Toggle(); Sw(first, "swSpk").Toggle();
    Dispatcher.UIThread.RunJobs();
    SaveRender(part, Path.Combine(outDir, "toggles-off.png"), 192);
    if (first.Phone.MicOn || first.Phone.SpeakerOn) throw new InvalidOperationException("the switches of the card do nothing");
    Sw(first, "swMic").Toggle(); Sw(first, "swSpk").Toggle();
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
    // ---- Stage 5: what the window says in every state. The engine is the real one, and its phones have come in
    // through its front door (Come, below); only what would take a real phone or device is set by hand. Poll is
    // what the timer calls twice a second.
    Console.WriteLine("SMOKE: --- state-fed stage ---");
    int stateFails = 0;
    void Assert(bool cond, string what)
    {
        Console.WriteLine($"SMOKE: state-assert {(cond ? "ok" : "FAILED")}: {what}");
        if (!cond) stateFails++;
    }
    var engine = (BridgeEngine)GetField(window, "_engine")!;
    var audio = (AudioService)GetField(window, "_audio")!;
    var settingsNow = (AppSettings)GetField(window, "_settings")!;
    var configNow = (AppConfig)GetField(window, "_config")!;
    string Text(string name) => window.FindControl<TextBlock>(name)?.Text ?? "<missing>";
    string On(PhoneCard c, string name) => c.FindControl<TextBlock>(name)?.Text ?? "<missing>";
    bool Shown(string name) => window.FindControl<Control>(name)!.IsVisible;
    void Show() { foreach (var p in engine.Phones) Alive(p); Invoke(window, "Poll"); Dispatcher.UIThread.RunJobs(); }
    void Picture(string name) => SaveRender(window, Path.Combine(outDir, name + ".png"), 96);
    PhoneCard Card(string id) => CardsOf(window).Single(c => c.Phone.Id == id);
    AudioDeviceInfo Dev(string id, string name, bool loop = false, int score = 0, bool def = false) => new() { Id = id, Name = name, IsLoopback = loop, Score = score, IsDefault = def };
    void Devices(params AudioDeviceInfo[] all) // the same on every machine
    {
        SetBacking(audio, "Outputs", all.Where(d => !d.IsLoopback && !d.Name.Contains("Output")).ToList());
        SetBacking(audio, "Inputs", all.Where(d => d.IsLoopback || d.Name.Contains("Output")).ToList());
    }
    var speaker = Dev("spk", "Speakers (Smoke Audio)", def: true); var speakerLoop = Dev("loopback:spk", "Speakers (Smoke Audio)", loop: true, score: 120, def: true);
    var cableIn = Dev("cin", "CABLE Input (VB-Audio Virtual Cable)", score: 100); var cableOut = Dev("cout", "CABLE Output (VB-Audio Virtual Cable)", score: 100);

    // -- one phone, streaming; this PC has no virtual sound card --
    Devices(speaker, speakerLoop);
    var one = Card("smoke-1");
    one.Phone.Stats.RttMs = 12;
    Show();
    var switches = window.GetLogicalDescendants().OfType<SwitchControl>().Select(s => (s.Name, s.IsChecked, Peer: ControlAutomationPeer.CreatePeerForElement(s))).ToList();
    var mute = switches.Where(s => string.IsNullOrWhiteSpace(s.Peer.GetName())
        || (s.Peer as IToggleProvider)?.ToggleState != (s.IsChecked ? ToggleState.On : ToggleState.Off)).Select(s => s.Name).ToList();
    Assert(switches.Count >= 9 && mute.Count == 0, $"{switches.Count} switches tell a screen reader what they are for and whether they are on " + string.Join(" ", mute));
    Assert(Text("devStatusWord") == Loc.Tr("传输中") && Text("sideConnTitle").Contains("Smoke Phone") && !Shown("cardNobody"), "connected: the page and the sidebar say so");
    Assert(On(one, "tvName") == "Smoke Phone" && On(one, "tvState").StartsWith("●") && On(one, "statLoss") != "--", "connected: its card has its name and live numbers");
    Assert(one.FindControl<Control>("btnGetCable")!.IsVisible && On(one, "outNote").Length > 0 && audio.OutputFor(one.Phone) is null, "no virtual sound card: the card says what is missing, and nothing plays out loud unasked");
    Assert(audio.InputFor(one.Phone) == speakerLoop && On(one, "pickInName").StartsWith("Speakers"), "but the phone plays what this PC plays");
    Assert(Shown("rowMore") && Text("tvMore").Length > 0, "and one more phone is welcome");
    Picture("state-connected");

    // -- its camera. Other apps get it through the system camera, which an administrator has to allow once.
    // Nothing of this PC is touched. --
    var otherApps = engine.DesktopCamera!;
    void CameraIs(bool canSetUp = false, bool settingUp = false, bool isSetUp = false)
    {
        SetBacking(otherApps, "CanSetUp", canSetUp); SetBacking(otherApps, "SettingUp", settingUp); SetBacking(otherApps, "IsSetUp", isSetUp);
        foreach (var camera in (Array)GetField(otherApps, "_system")!) SetField(camera!, "_listed", isSetUp);
        Show();
    }
    void Asking(PhoneCard c) { SetField(c.Phone, "_cameraRequest", "smoke"); SetField(c.Phone, "_cameraNumber", engine.Phones.ToList().IndexOf(c.Phone) + 1); }
    void Filming(PhoneCard c, int turned = 0)
    {
        Asking(c);
        SetField(c.Phone, "_latestFrame", TestPicture(640, 360)); SetField(c.Phone, "_latestFrameW", 640); SetField(c.Phone, "_latestFrameH", 360); SetField(c.Phone, "_latestFrameIndex", 1L);
        SetBacking(c.Phone, "CameraConfig", new VideoStreamConfig(640, 360, 15, turned, false, "back")); SetBacking(c.Phone, "CameraStreaming", true);
    }
    Button Press(PhoneCard c, string name) => c.FindControl<Button>(name)!;
    var remove = window.FindControl<Button>("btnSystemCam")!;
    Asking(one);
    CameraIs();
    Assert(Sw(one, "swCam").IsChecked && On(one, "camHint") == one.Phone.CameraStatus && On(one, "camHint").Length > 0, "camera asked for: the switch is on and the card says what to do on the phone");
    Picture("state-camera-asking");
    Filming(one);
    CameraIs(canSetUp: true);
    Assert(one.FindControl<CameraView>("camView")!.HasPicture && !one.FindControl<Control>("camEmpty")!.IsVisible, "camera on: the picture is in the card");
    Assert(Press(one, "btnCamSetUp") is { IsVisible: true, IsEnabled: true } && remove is { IsVisible: true, IsEnabled: true } && Equals(Press(one, "btnCamSetUp").Content, remove.Content),
        "virtual camera not installed: offered beside the picture and in the settings");
    Picture("state-camera-offer");
    string offered = On(one, "camHowTo");
    CameraIs(canSetUp: true, settingUp: true);
    Assert(!Press(one, "btnCamSetUp").IsEnabled && !remove.IsEnabled && On(one, "camHowTo") == Text("tvSystemCam") && On(one, "camHowTo") != offered,
        "while Windows asks for an administrator: both places say so, and there is nothing to press twice");
    CameraIs(isSetUp: true);
    Assert(!Press(one, "btnCamSetUp").IsVisible && On(one, "camHowTo").Contains("LisTalkCam") && remove.IsVisible && !Equals(Press(one, "btnCamSetUp").Content, remove.Content),
        "installed: the card names the camera to choose, and the settings can remove it");
    Picture("state-camera");
    window.Width = window.MinWidth;
    Dispatcher.UIThread.RunJobs();
    Picture("state-camera-narrow");
    var frame = one.FindControl<Border>("camFrame")!;
    Assert(Math.Abs(frame.Bounds.Width * 9 / 16 - frame.Bounds.Height) < 2, $"camera on: a 16:9 picture in a narrow window too ({frame.Bounds.Width:F0}x{frame.Bounds.Height:F0})");
    window.Width = 1160;
    var preview = new VideoPreviewWindow(one.Phone);
    preview.Show();
    Dispatcher.UIThread.RunJobs();
    SaveRender(preview, Path.Combine(outDir, "camera-window.png"), 96);
    Assert(preview.FindControl<CameraView>("view")!.HasPicture && preview.Title!.Contains("Smoke Phone"), "the separate window has the picture and the name");
    preview.Close();

    // -- a second phone beside the first; a virtual sound card is there now --
    Devices(speaker, speakerLoop, cableIn, cableOut);
    Come(window, "smoke-2", "Kitchen Tablet");
    var two = Card("smoke-2");
    two.Phone.Stats.RttMs = 46;
    Filming(two, turned: 90);
    Show();
    Assert(CardsOf(window).Select(c => c.Phone.Name).SequenceEqual(["Smoke Phone", "Kitchen Tablet"]) && Math.Abs(one.Bounds.Width - two.Bounds.Width) < 1 && one.Bounds.Y == two.Bounds.Y && two.Bounds.X > one.Bounds.Right,
        "two phones: a card each, side by side");
    Assert(On(one, "camHowTo").Contains("LisTalkCam") && !On(one, "camHowTo").Contains("LisTalkCam 2") && On(two, "camHowTo").Contains("LisTalkCam 2"), "each names its own virtual camera");
    Assert(On(one, "pickOutName") == cableIn.Name && On(one, "outNote").Contains(cableOut.Name) && On(two, "outNote") == On(one, "outNote"), "both microphones go to the virtual sound card, and the cards say what to pick and that they are mixed");
    Assert(Text("devStatusWord") == Loc.Tr("传输中") && Text("sideConnSub").Contains("Kitchen Tablet") && Text("sideConnTitle").Contains('2'), "the page and the sidebar count them");
    Picture("state-two-phones");
    var tray = ((TrayIcon)GetField(window, "_tray")!).Menu!.Items.OfType<NativeMenuItem>().ToList();
    Assert(tray.Count(m => m.Menu is not null) == 2 && tray.Single(m => m.Header == "Kitchen Tablet").Menu!.Items.Count == 5, "in the tray each has a menu of its own");
    Sw(two, "swSpk").Toggle();
    two.Phone.Choose(speaker, input: false);
    Show();
    Assert(one.Phone.SpeakerOn && !two.Phone.SpeakerOn && On(one, "pickOutName") == cableIn.Name && On(two, "pickOutName") == speaker.Name && AppConfig.Load().PairedPhones["smoke-2"].OutputDeviceId == "spk",
        "a switch and a device belong to one phone, and are remembered with it");
    Assert(audio.Conflict(speakerLoop) && On(one, "inNote").StartsWith("⚠"), "what one phone says out loud is not sent to the other one, and its card says so");
    two.Phone.Choose(cableIn, input: false);
    Sw(two, "swSpk").Toggle();

    // -- as many as there may be, on a big screen, and one too many --
    window.Width = 1920; window.Height = 1040;
    Come(window, "smoke-3", "Third"); Come(window, "smoke-4", "Fourth");
    Show();
    Assert(CardsOf(window).Count == 4 && CardsOf(window).Select(c => c.Bounds.Y).Distinct().Count() == 1 && !Shown("rowMore"), "four phones: all in one row on a big screen, and nobody else is invited");
    Assert((int)GetField(otherApps, "_count")! == 4, "and other apps list four cameras");
    Picture("state-four-phones");
    Knock(window, "smoke-5", "Fifth");
    Show();
    Assert(Shown("bannerAsk") && Text("tvAsk").Contains("Fifth") && !Shown("btnAskYes") && Shown("btnAskNo"), "the fifth: the window says that one has to go first");
    engine.DeclineKnock();
    engine.Disconnect(Card("smoke-3").Phone); engine.Disconnect(Card("smoke-4").Phone);
    window.Width = 1160; window.Height = 680;
    Show();

    // -- the camera goes off --
    one.Phone.StopVideo(); two.Phone.StopVideo();
    Show();
    Assert(!one.FindControl<CameraView>("camView")!.HasPicture && !Sw(one, "swCam").IsChecked, "camera off: no picture is left standing");

    // -- one of them loses its link, the other one goes on --
    Lose(engine, two.Phone);
    Show();
    Assert(Text("devStatusWord") == Loc.Tr("传输中") && On(two, "tvState") == Loc.Tr("重连中") && On(one, "tvState").StartsWith("●"), "one is reconnecting: only its own card says so");
    engine.Disconnect(two.Phone);
    Show();
    Assert(CardsOf(window) is [var left] && left == one, "disconnected: its card is gone, the other one stays");

    // -- paused (through the real TogglePause path) --
    Invoke(window, "TogglePause");
    Dispatcher.UIThread.RunJobs();
    Assert(Text("devStatusWord") == Loc.Tr("已暂停") && On(one, "tvState").StartsWith(Loc.Tr("已暂停")) && Text("sideConnTitle").Contains(Loc.Tr("已暂停")), "paused: said everywhere (B-03, B-06)");
    var btnPause = window.FindControl<Button>("btnPause")!;
    Assert((btnPause.Content as string) == Loc.Tr("恢复传输"), "paused: pause button offers resume (B-03)");
    Picture("state-paused");
    Invoke(window, "TogglePause"); // resume for the next state

    // -- the only one is reconnecting --
    Lose(engine, one.Phone);
    Show();
    Assert(Text("devStatusWord") == Loc.Tr("重连中") && On(one, "tvName") == "Smoke Phone" && !one.FindControl<Control>("latBadge")!.IsVisible
        && new[] { "statLoss", "statJitter", "statBuffer", "statUp", "statDown" }.All(n => On(one, n) == "--"), "reconnecting: its card stays, without numbers from before (B-06, B-07)");
    Picture("state-reconnecting");
    Come(window, "smoke-1", "Smoke Phone");
    Show();
    Assert(Card("smoke-1") == one && On(one, "tvState").StartsWith("●"), "back again: in the same card");

    // -- sound that nobody hears moves no meter, and the card says why --
    void Loud() { one.Phone.Stats.LevelIn = one.Phone.Stats.LevelOut = 0.6; SetField(one.Phone, "_listenedMs", Environment.TickCount64); SetField(one.Phone, "_playedMs", Environment.TickCount64); one.ShowMeters(); }
    double Level(string name) => one.FindControl<SegmentMeter>(name)!.Level;
    Loud();
    Assert(Level("meterMic") > 0.5 && Level("meterSpk") > 0.5, "both ends take part: the meters move");
    string usual = On(one, "spkNote");
    SetBacking(one.Phone, "SilentMic", "taken"); SetBacking(one.Phone, "SilentSpeaker", "off");
    Show(); Loud();
    Assert(Level("meterMic") == 0 && Level("meterSpk") == 0 && On(one, "spkNote") != usual, "silent at the phone: the meters rest and the card says why");
    Picture("state-phone-silent");
    one.Phone.SpeakerOn = false; Show();
    Assert(On(one, "spkNote") == usual, "switched off here: no remark about the phone");
    one.Phone.SpeakerOn = true;
    engine.RemovePhone("smoke-1"); engine.RemovePhone("smoke-2");

    // -- a new phone: nobody is in before both ends have confirmed the code --
    var (phoneEnd, link) = Exchange();
    void Greet(bool confirmed)
    {
        Hello(engine, link, new { deviceId = "smoke-new", name = "New Phone", appVersion = Protocol.AppVersion, protoVersion = Protocol.ProtoVersion, compare = confirmed });
        Show();
    }
    Greet(false);
    Assert(Shown("verifyBar") && Text("tvVerifyCode").Replace(" ", "") == phoneEnd.VerifyCode && Text("tvVerify").Contains("New Phone"),
        "new phone: its code is on this screen");
    Assert(Shown("btnVerifyOk") && Shown("btnVerifyNo") && !Shown("bannerAsk") && !engine.Connected && Shown("cardNobody"), "new phone: one question, and it is not in yet");
    Picture("state-codes");
    window.FindControl<Button>("btnVerifyOk")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Dispatcher.UIThread.RunJobs();
    Assert(Shown("verifyBar") && !Shown("btnVerifyOk") && !engine.Connected, "confirmed here only: the phone's turn, still not in");
    Picture("state-codes-phone");
    Greet(true);
    Assert(engine.Connected && configNow.PairedPhones.ContainsKey("smoke-new") && !Shown("verifyBar") && CardsOf(window) is [{ Phone.Id: "smoke-new" }],
        "confirmed at both ends: in, paired and nothing left to answer");
    engine.RemovePhone("smoke-new");

    // -- B-03 restart case: persisted Paused=true must label the buttons correctly in a FRESH window. --
    settingsNow.Paused = true; settingsNow.Save();
    var w2 = new MainWindow();
    w2.Show();
    Dispatcher.UIThread.RunJobs();
    Assert((w2.FindControl<Button>("btnPause")!.Content as string) == Loc.Tr("恢复传输") && (GetField(w2, "_trayPause") as NativeMenuItem)?.Header == Loc.Tr("恢复传输"),
        "restart(Paused=true): the button and the tray offer to resume (B-03)");
    w2.Hide();
    settingsNow.Paused = false; settingsNow.Save();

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
        void Menu(NativeMenu menu)
        {
            foreach (var item in menu.Items.OfType<NativeMenuItem>())
            {
                if (!string.IsNullOrEmpty(item.Header)) texts.Add(item.Header!);
                if (item.Menu is { } under) Menu(under);
            }
        }
        Menu(((TrayIcon)GetField(w, "_tray")!).Menu!);
        return texts;
    }
    void AssertNoCjk(MainWindow w, string label)
    {
        var texts = CollectTexts(w, w);
        var bad = texts.Where(t => HasCjk(t) && !cjkWhitelist.Any(x => t.Contains(x))).Distinct().ToList();
        foreach (var b in bad) Console.WriteLine($"SMOKE: lang-offender [{label}]: {b}");
        LAssert(bad.Count == 0, $"{label}: no CJK in {texts.Count} walked texts");
        LAssert(w.Title == "LisTalkCam", $"{label}: one name, LisTalkCam");
        AssertSettled(texts, label);
    }
    void AssertSettled(List<string> texts, string label) =>
        LAssert(!texts.Contains(Loc.Tr("正在检测…")) && !texts.Contains(Loc.Tr("检测中")), $"{label}: nothing is left at \"Detecting\"");
    void AssertNoEnglish(MainWindow w, string label)
    {
        var texts = CollectTexts(w, w);
        var bad = texts.Where(t => enValues.Contains(t)).Distinct().ToList();
        foreach (var b in bad) Console.WriteLine($"SMOKE: lang-offender [{label}]: {b}");
        LAssert(bad.Count == 0, $"{label}: no English Map values in {texts.Count} walked texts");
        // 听说看 is the app, 「LisTalkCam」 in quotes the camera other apps list (「LisTalkCam 2」 the next one). Nothing else may mix them.
        var mixed = texts.Where(t => System.Text.RegularExpressions.Regex.Replace(t, "「LisTalkCam( [2-4])?」", "").Contains("LisTalkCam", StringComparison.OrdinalIgnoreCase)
            && !t.StartsWith("github.com/")).Distinct().ToList();
        foreach (var m in mixed) Console.WriteLine($"SMOKE: name-offender [{label}]: {m}");
        LAssert(mixed.Count == 0 && w.Title == "听说看", $"{label}: one name, 听说看");
        AssertSettled(texts, label);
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
        File.WriteAllText(configPath, "{}"); // clean identity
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
        Come(wEn, "smoke-a", "Phone A"); Come(wEn, "smoke-b", "Phone B"); // their cards speak the language too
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
        Invoke(wEn, "SetLanguage", "zh");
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
        Come(wZh, "smoke-a", "Phone A"); Come(wZh, "smoke-b", "Phone B");
        AssertNoEnglish(wZh, "zh-fresh");
        SaveRender(wZh, Path.Combine(outDir, "window-zh-1x.png"), 96);
        ShowSettingsPage(wZh);
        SaveRender(wZh, Path.Combine(outDir, "settings-zh-1x.png"), 96);
        ScrollSettingsToBottom(wZh);
        SaveRender(wZh, Path.Combine(outDir, "settings-zh-bottom-1x.png"), 96);

        // -- live switch ZH -> EN, then the preview window in EN --
        Invoke(wZh, "SetLanguage", "en");
        Dispatcher.UIThread.RunJobs();
        AssertNoCjk(wZh, "zh-window-live-en");
        var preview2 = new VideoPreviewWindow(CardsOf(wZh)[0].Phone);
        preview2.Show();
        Dispatcher.UIThread.RunJobs();
        LAssert(preview2.Title == "Camera of Phone A - LisTalkCam", "preview window title is in English");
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

// ---- the inside of the app, for what only a real phone or device could bring about ----
static object? GetField(object obj, string name) => obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj);
static void SetField(object obj, string name, object? value) =>
    (obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new InvalidOperationException($"field {name} not found on {obj.GetType().Name}")).SetValue(obj, value);
static void SetBacking(object obj, string prop, object? value) =>
    ((obj.GetType().GetProperty(prop) ?? throw new InvalidOperationException($"property {prop} not found on {obj.GetType().Name}")).GetSetMethod(true)
        ?? throw new InvalidOperationException($"{prop} cannot be set")).Invoke(obj, [value]);
static object? Invoke(object obj, string method, params object?[] args) =>
    (obj.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new InvalidOperationException($"method {method} not found on {obj.GetType().Name}")).Invoke(obj, args);

static List<PhoneCard> CardsOf(MainWindow w) => w.GetLogicalDescendants().OfType<PhoneCard>().ToList();
static SwitchControl Sw(PhoneCard c, string name) => c.FindControl<SwitchControl>(name) ?? throw new InvalidOperationException(name + " not found");

/// <summary>A key exchange as between a phone and this PC.</summary>
static (SecureChannel Phone, object Link) Exchange()
{
    var phone = SecureChannel.Call();
    var pc = SecureChannel.Answer(phone.Sid, phone.First().AsSpan(Protocol.HeaderSize))!;
    phone.OnSecond(pc.Second().AsSpan(Protocol.HeaderSize));
    pc.OnThird(phone.Third([]).AsSpan(Protocol.HeaderSize), out _);
    return (phone, Activator.CreateInstance(typeof(BridgeEngine).GetNestedType("Link", BindingFlags.NonPublic)!, pc)!);
}

/// <summary>Its HELLO arrives.</summary>
static void Hello(BridgeEngine engine, object link, object hello)
{
    if (GetField(engine, "_udp") is null) SetField(engine, "_udp", new UdpClient(0)); // the usual port may be taken here
    SetBacking(engine, "Running", true);
    Invoke(engine, "HandleHello", JsonSerializer.SerializeToUtf8Bytes(hello), new IPEndPoint(IPAddress.Loopback, 9), link);
}

/// <summary>A paired phone asks to connect.</summary>
static void Knock(MainWindow w, string id, string name)
{
    var config = (AppConfig)GetField(w, "_config")!;
    if (!config.PairedPhones.ContainsKey(id)) config.SetPaired(id, new AppConfig.PairedPhone { Name = name, Key = Guid.NewGuid().ToString("N"), Camera = config.PairedPhones.Count + 1 });
    var (phone, link) = Exchange();
    Hello((BridgeEngine)GetField(w, "_engine")!, link, new
    {
        deviceId = id, name, appVersion = Protocol.AppVersion, protoVersion = Protocol.ProtoVersion, speakerVolume = 0.55,
        caps = new[] { Protocol.CapCamera }, proof = phone.Prove(config.PairedPhones[id].Key, "phone"),
    });
}

/// <summary>And gets in: this is its card.</summary>
static PhoneCard Come(MainWindow w, string id, string name)
{
    Knock(w, id, name);
    Invoke(w, "Poll");
    for (int i = 0; i < 12; i++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); Thread.Sleep(25); } // it fades in
    return CardsOf(w).Single(c => c.Phone.Id == id);
}

static void Alive(PhoneSession phone) => SetField(phone, "_lastRxUtc", DateTime.UtcNow); // it is not given up while this runs

/// <summary>Nothing has come from it for a while.</summary>
static void Lose(BridgeEngine engine, PhoneSession phone) { Invoke(phone, "Gone"); Invoke(engine, "Lost", phone); }
