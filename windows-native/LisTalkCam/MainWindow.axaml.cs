using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QRCoder;
using System.Runtime.InteropServices;

namespace LisTalkCam;

public partial class MainWindow : Window
{
    public static Action? ExitAction;
    private bool _reallyExit;

    private readonly AppConfig _config;
    private readonly AppSettings _settings;
    private readonly BridgeEngine _engine;
    private readonly AudioService _audio;
    private readonly MdnsAdvertiser _mdns;

    private TrayIcon? _tray;
    private NativeMenuItem? _trayStatus, _trayOpen, _trayPause, _traySettings, _trayExit;
    private readonly List<TrayPhone> _trayPhones = new();

    private readonly List<string> _logLines = new();
    private string _lastQrPayload = "";
    private bool _uiReady;

    private enum Page { Device, Discover, Settings, About }
    private Page _page = Page.Device;
    private DateTime _discoverShownAt = DateTime.UtcNow;
    private string _lastListSig = "";

    // The token brushes themselves, not copies: Skin recolours them while they are in use.
    private static readonly IBrush Accent = Tokens.B("AccentText"), AccentDim = Tokens.B("AccentDim"), Warn = Tokens.B("Warn"), WarnDim = Tokens.B("WarnDim"),
        SurfaceInB = Tokens.B("SurfaceIn"), Text1B = Tokens.B("Text1"), Text2 = Tokens.B("Text2");

    private DateTime _pairHintUntilUtc, _verifySeenUtc;
    private string _codeShown = ""; // in the bar on top, waiting for an answer

    public MainWindow()
    {
        _config = AppConfig.Load();
        if (_config.EnsureIdentity()) _config.Save();
        if (_config.EnsurePairCode()) _config.Save();
        _settings = AppSettings.Load();
        Loc.ApplySetting(_settings.Language); // board item #2: persisted language override, before any UI string renders
        Skin.Start(_settings);
        Skin.Changed += () =>
        {
            accentPicker.Show(_settings.AccentColor);
            foreach (var c in this.GetVisualDescendants().OfType<Control>()) c.InvalidateVisual();
        };
        StartupLog.Stage("MainWindow: config + settings loaded");
        _engine = new BridgeEngine(_config, _settings);
        _engine.DesktopCamera = new DesktopCamera(_settings.DesktopCamera);
        _audio = new AudioService(_engine);
        _mdns = new MdnsAdvertiser(_config.DeviceId);

        InitializeComponent();
        StartupLog.Stage("MainWindow: XAML loaded");
        Title = Loc.T("听说看", "LisTalkCam");
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LisTalkCam/listalkcam.ico"))); } catch { }

        _engine.Log += msg => Dispatcher.UIThread.Post(() => AppendLog(msg));
        _audio.Log += msg => Dispatcher.UIThread.Post(() => AppendLog(msg));
        _mdns.Log += msg => Dispatcher.UIThread.Post(() => AppendLog(msg));

        // Switched on at the phone: show it where the user will look next.
        _engine.CameraOffered += phone => Dispatcher.UIThread.Post(() => ShowCardOf(phone));
        _engine.PhonesChanged += () => Dispatcher.UIThread.Post(Poll);
        _audio.DevicesChanged += () => Dispatcher.UIThread.Post(Rearrange);

        SetupTray();
        StartupLog.Stage("MainWindow: tray ready");
        InitControls();
        Loc.ApplyTo(this); // static XAML strings -> selected language
        // The ctor-time walk only reaches the part of the visual tree that
        // exists before the window is shown (ScrollViewer content, overlay
        // layers and templated subtrees attach on show) — re-apply once
        // the window opens so EVERY static string is translated. (This
        // also fixes the shipped v2.2 EN mode, whose ctor walk silently
        // missed those subtrees.)
        Opened += (_, _) => Loc.ApplyTo(this);
        _uiReady = true;
        StartupLog.Stage("MainWindow: controls ready");

        // Background-first: engine, discovery and audio start immediately and keep
        // running in the tray when the window is closed-to-tray.
        // FB-2 hardening: each subsystem start is individually guarded — a
        // UDP bind conflict (e.g. a previous version still holding the port)
        // or a broken audio stack must degrade to the in-app "service not
        // running" state, never kill the window before it appears.
        try { _engine.Start(); StartupLog.Stage("MainWindow: bridge engine started"); }
        catch (Exception ex)
        {
            StartupLog.Error("BridgeEngine.Start", ex);
            AppendLog(Loc.T($"[服务] 启动失败：{Loc.Reason(ex)}（启动日志：{StartupLog.FilePath}）", $"[Service] Could not start: {Loc.Reason(ex)} (log: {StartupLog.FilePath})"));
        }
        // FB-2 hardening, same rule as the engine start above (B-13):
        // mDNS is an optional discovery transport — a start failure
        // degrades discovery (its Status keeps saying 未启动 in
        // the diagnostics row), it must never kill window construction.
        try { if (!AppConfig.IsTestProfile) _mdns.Start(); StartupLog.Stage("MainWindow: mDNS started"); }
        catch (Exception ex)
        {
            StartupLog.Error("MdnsAdvertiser.Start", ex);
            AppendLog(Loc.T($"[发现] mDNS 启动失败（不影响广播发现）：{ex.Message}", $"[Discovery] mDNS did not start (broadcast still works): {ex.Message}"));
        }
        AutoStart.Apply(_settings.StartOnLogin);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => Poll();
        timer.Start();
        var meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        meterTimer.Tick += (_, _) => { if (pageDevice.IsSeen()) foreach (var card in Cards) card.ShowMeters(); };
        meterTimer.Start();
        try { Poll(); StartupLog.Stage("MainWindow: first poll done"); }
        catch (Exception ex) { StartupLog.Error("first Poll", ex); }
        StartupLog.StartupCompleted = true;
        StartupLog.Stage("MainWindow: startup complete");

        _ = Task.Run(UpdateInstaller.Tidy);
        // Online update: background check a few seconds after startup, non-blocking;
        // the user is only prompted when a newer version actually exists.
        if (_settings.LookForUpdates && !AppConfig.IsTestProfile)
        {
            UpdateChecker.ScheduleStartupCheck(() => !_reallyExit && _settings.LookForUpdates,
                () => CheckForUpdatesAsync(manual: false), TimeSpan.FromSeconds(4));
        }
    }

    // ---------------- title bar / navigation ----------------
    private void InitTitleBar()
    {
        tbMachine.Text = "· " + Environment.MachineName;
        btnMin.Click += (_, _) => WindowState = WindowState.Minimized;
        btnMax.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        btnCloseWin.Click += (_, _) => Close();
        // FB-5 (v2.2.3): maximize button shows the restore glyph while maximized.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                bool max = WindowState == WindowState.Maximized;
                pathMaxIcon.IsVisible = !max;
                pathRestoreIcon.IsVisible = max;
            }
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
                UpdateDiscoveryActive();
        };
        titleBar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            for (var v = e.Source as Visual; v is not null; v = v.Parent as Visual)
                if (v is Button) return; // clicks on the window buttons are not drags
            BeginMoveDrag(e);
        };
        navDevice.Click += (_, _) => ShowPage(Page.Device);
        navPair.Click += (_, _) => ShowPage(Page.Discover);
        navSettings.Click += (_, _) => ShowPage(Page.Settings);
        navAbout.Click += (_, _) => ShowPage(Page.About);
        navUpdate.Click += (_, _) => OpenUpdateEntry();
        btnSideUpdate.Click += (_, _) => OpenUpdateEntry();
    }

    /// <summary>Full-rate sweep hint: since the discovery hardening
    /// (§5.5) the engine keeps sweeping at a reduced rate in the
    /// background whenever a paired phone is unconnected, so page
    /// navigation must not gate it any more — DiscoveryActive only
    /// selects the full rate while the window is actually up.</summary>
    private void UpdateDiscoveryActive()
    {
        _engine.DiscoveryActive = IsVisible && WindowState != WindowState.Minimized;
    }

    private void ShowPage(Page p)
    {
        bool turned = _page != p && IsVisible;
        _page = p;
        pageDevice.IsVisible = p == Page.Device;
        pageDiscover.IsVisible = p == Page.Discover;
        pageSettings.IsVisible = p == Page.Settings;
        pageAbout.IsVisible = p == Page.About;
        UpdateDiscoveryActive();
        SetNav(navDevice, navDeviceBar, p == Page.Device);
        SetNav(navPair, navPairBar, p == Page.Discover);
        SetNav(navSettings, navSettingsBar, p == Page.Settings);
        SetNav(navUpdate, navUpdateBar, false);
        SetNav(navAbout, navAboutBar, p == Page.About);
        if (p == Page.Discover) { _discoverShownAt = DateTime.UtcNow; _lastListSig = ""; }
        if (turned) Motion.Enter(p switch { Page.Discover => pageDiscover, Page.Settings => pageSettings, Page.About => pageAbout, _ => pageDevice });
    }

    private static void SetNav(Button btn, Border bar, bool on)
    {
        if (on) { if (!btn.Classes.Contains("on")) btn.Classes.Add("on"); }
        else btn.Classes.Remove("on");
        bar.IsVisible = on;
    }

    // ---------------- controls ----------------
    private void InitControls()
    {
        InitTitleBar();
        sideVersion.Text = UpdateChecker.CurrentVersion;
        navAboutVer.Text = UpdateChecker.CurrentVersion;
        SetLocalIdentityTexts();
        tbPortRun.Text = _config.Port.ToString();

        btnRefreshDevices.Click += (_, _) => { _audio.Look(); Rearrange(); };
        groupCam.IsVisible = DesktopCamera.Available;
        swDesktopCam.IsChecked = _settings.DesktopCamera;
        swDesktopCam.CheckedChanged += (_, v) =>
        {
            _settings.DesktopCamera = v; _settings.Save();
            _engine.DesktopCamera!.SetEnabled(v);
            ShowCameras();
        };
        btnSystemCam.Click += async (_, _) => await SetUpCamera(install: !_engine.DesktopCamera!.IsSetUp);
        bannerInfo.PointerPressed += (_, _) => { bannerInfo.IsVisible = false; OpenUpdateEntry(); };
        btnAskYes.Click += (_, _) => { _engine.AcceptKnock(); Poll(); };
        btnAskNo.Click += (_, _) => { _engine.DeclineKnock(); Poll(); };
        btnVerifyOk.Click += (_, _) => AnswerCodes(same: true);
        btnVerifyNo.Click += (_, _) => AnswerCodes(same: false);
        btnReconnect.Click += (_, _) => ConnectNearby(btnReconnect);
        btnMore.Click += (_, _) => ConnectNearby(btnMore);
        btnStartService.Click += (_, _) => SetServiceRunning(true);
        btnGotoDiscover.Click += (_, _) => ShowPage(Page.Discover);
        btnOpenLogs.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(StartupLog.DirPath);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(StartupLog.DirPath) { UseShellExecute = true });
            }
            catch (Exception ex) { AppendLog(Loc.T($"[日志] {ex.Message}", $"[Log] {ex.Message}")); }
        };
        btnToggleService.Click += (_, _) => SetServiceRunning(!_engine.Running);
        btnPause.Click += (_, _) => TogglePause();
        SyncPauseLabels(); // B-03: labels mirror the persisted Paused from the start
        btnFirewallLater.Click += (_, _) => { _firewallLater = true; Poll(); };
        btnFirewallFix.Click += async (_, _) =>
        {
            btnFirewallFix.IsEnabled = false;
            bool ok = await _engine.Firewall.RepairAsync();
            AppendLog(ok ? Loc.T("[防火墙] 入站规则已修复", "[Firewall] Inbound rule repaired") : Loc.T($"[防火墙] 修复未完成：{_engine.Firewall.Detail}", $"[Firewall] Not repaired: {_engine.Firewall.Detail}"));
            btnFirewallFix.IsEnabled = true; Poll();
        };
        btnRepairFirewall.Click += async (_, _) =>
        {
            btnRepairFirewall.IsEnabled = false;
            AppendLog(Loc.T("[防火墙] 正在修复入站规则（将弹出 UAC 提权）…", "[Firewall] Repairing the inbound rule (Windows asks for permission)…"));
            bool ok = await _engine.Firewall.RepairAsync();
            AppendLog(ok ? Loc.T("[防火墙] 入站规则已修复", "[Firewall] Inbound rule repaired") : Loc.T($"[防火墙] 修复未完成：{_engine.Firewall.Detail}", $"[Firewall] Not repaired: {_engine.Firewall.Detail}"));
            btnRepairFirewall.IsEnabled = true;
            Poll();
        };
        btnRescan.Click += (_, _) =>
        {
            _discoverShownAt = DateTime.UtcNow;
            AppendLog(Loc.T("[发现] 已重新扫描（广播信标每秒一轮，三路发现持续运行）", "[Discovery] Searching again"));
        };

        // settings: reconnect segmented (ask / always / never)
        segReconnect.SetItems(new[] { Loc.Tr("每次询问"), Loc.Tr("总是自动连接"), Loc.Tr("从不自动") }, ReconnectModeIndex());
        segReconnect.SelectionChanged += (_, idx) => SetReconnectMode(idx switch { 0 => "ask", 1 => "always", _ => "never" });
        segRate.SetItems(new[] { Loc.Tr("自适应"), Loc.Tr("锁定 48 kHz"), Loc.Tr("锁定 24 kHz"), Loc.Tr("锁定 16 kHz") },
            _settings.SampleRatePreference switch { "48000" => 1, "24000" => 2, "16000" => 3, _ => 0 });
        segRate.SelectionChanged += (_, idx) =>
        {
            _settings.SampleRatePreference = idx switch { 1 => "48000", 2 => "24000", 3 => "16000", _ => "auto" };
            _settings.Save();
            _engine.ApplyRatePreference();
        };
        segAppearance.SetItems(AppearanceItems(), AppearanceIndex());
        segAppearance.SelectionChanged += (_, idx) =>
        {
            _settings.Appearance = idx switch { 1 => "light", 2 => "dark", _ => "" };
            _settings.Save();
            Skin.Apply();
        };
        accentPicker.Show(_settings.AccentColor);
        accentPicker.Picked += (value, done) =>
        {
            _settings.AccentColor = value;
            if (done) _settings.Save();
            Skin.Apply();
        };
        // settings: language segmented （跟随系统 / 中文 / English), board item #2
        segLanguage.SetItems(new[] { Loc.Tr("跟随系统"), "中文", "English" }, LanguageIndex());
        segLanguage.SelectionChanged += (_, idx) => SetLanguage(idx switch { 1 => "zh", 2 => "en", _ => "" });
        swAutoStart.IsChecked = _settings.StartOnLogin;
        swCloseToTray.IsChecked = _settings.CloseToTray;
        swNotifications.IsChecked = _settings.Notifications;
        swReturnAsk.IsChecked = _settings.ReturnAskNotify;
        swAutoCheck.IsChecked = _settings.LookForUpdates;
        swAutoStart.CheckedChanged += (_, v) => { _settings.StartOnLogin = v; _settings.Save(); AutoStart.Apply(v); AppendLog(v ? Loc.T("[设置] 开机自动启动：开", "[Settings] Start with Windows: on") : Loc.T("[设置] 开机自动启动：关", "[Settings] Start with Windows: off")); };
        swCloseToTray.CheckedChanged += (_, v) => { _settings.CloseToTray = v; _settings.Save(); };
        swNotifications.CheckedChanged += (_, v) => { _settings.Notifications = v; _settings.Save(); };
        swReturnAsk.CheckedChanged += (_, v) => { _settings.ReturnAskNotify = v; _settings.Save(); };
        swAutoCheck.CheckedChanged += (_, v) => { _settings.LookForUpdates = v; _settings.Save(); };

        // Every log line moves the caret; without this the whole settings page jumps to the log.
        txtLog.AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        txtExtraSubnets.Text = _settings.ExtraSubnets;
        txtExtraSubnets.TextChanged += (_, _) =>
        {
            if (!_uiReady) return;
            _settings.ExtraSubnets = (txtExtraSubnets.Text ?? "").Trim();
            _settings.Save();
        };
        btnCheckUpdate.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);

        // update modal buttons
        modalLater.Click += (_, _) => // after a failed update this one leads to the download page
        {
            if (modalError.IsVisible && _pendingWin is { } next) OpenPage(UpdateChecker.ReleasePage(next.Version));
            HideUpdateModal();
        };
        modalClose.Click += (_, _) => { _activeUpdateCheck?.Cancel(); HideUpdateModal(); };
        modalGo.Click += (_, _) => GoUpdate();
        updateScrim.PointerPressed += (_, e) =>
        {
            if (e.Source == updateScrim && (!_updateBusy || _downloading is not null)) HideUpdateModal();
        };
    }

    private string ReconnectMode()
    {
        if (_settings.ReconnectMode is "ask" or "always" or "never") return _settings.ReconnectMode;
        return _settings.AllowPairedAutoReconnect ? "always" : "never";
    }
    private int ReconnectModeIndex() => ReconnectMode() switch { "ask" => 0, "always" => 1, _ => 2 };

    /// <summary>"ask" and "never" both hold the phone back; with "ask" the engine reports it
    /// as KnockingPhoneId, and UpdateAsk shows the question.</summary>
    private void SetReconnectMode(string mode)
    {
        _settings.ReconnectMode = mode;
        _settings.AllowPairedAutoReconnect = mode == "always";
        _settings.Save();
        AppendLog(Loc.T("[设置] 手机回到附近时：", "[Settings] When a phone comes back: ") + Loc.Tr(mode switch { "ask" => "每次询问", "always" => "总是自动连接", _ => "从不自动" }));
    }

    /// <summary>One-shot formatted identity/version labels (About page,
    /// settings footer, local-PC chip). They are formatted once, so the
    /// ApplyTo walk cannot re-translate them — a live language switch
    /// re-runs this instead. Called from InitControls and ApplyLanguageToUi.</summary>
    private void SetLocalIdentityTexts()
    {
        tbAboutVer.Text = Loc.F("版本 {0}", "Version {0}", UpdateChecker.CurrentVersion);
        tbSetFoot.Text = Loc.F("听说看 {0} · 设置保存在本机，不上传任何数据", "LisTalkCam {0} · Settings are stored locally — nothing is uploaded", UpdateChecker.CurrentVersion);
        if (_updateCheckedAt.Length == 0) tvUpdDesc.Text = Loc.F("当前版本 {0} · 发现新版本时在侧边栏提醒", "Current version {0} · New versions are flagged in the sidebar", UpdateChecker.CurrentVersion);
        tbLocalChip.Text = Loc.F("本机 {0} · {1}", "This PC {0} · {1}", Environment.MachineName, BridgeEngine.LocalIp());
        tbAboutProto.Text = Loc.F("UDP {0} · 协议 {1}", "UDP {0} · protocol {1}", _config.Port, Protocol.ProtoVersion);
        tvAboutLocal.Text = Loc.F("{0} · {1} · 设备 ID {2}…", "{0} · {1} · Device ID {2}…", Environment.MachineName, BridgeEngine.LocalIp(), _config.DeviceId[..Math.Min(6, _config.DeviceId.Length)]);
    }

    private static string[] AppearanceItems() => new[] { Loc.Tr("跟随系统"), Loc.T("浅色", "Light"), Loc.T("深色", "Dark") };
    private int AppearanceIndex() => _settings.Appearance switch { "light" => 1, "dark" => 2, _ => 0 };

    // ---------------- language (board item #2) ----------------
    private int LanguageIndex() => _settings.Language switch { "zh" => 1, "en" => 2, _ => 0 };

    private void SetLanguage(string lang)
    {
        if (_settings.Language == lang) return;
        _settings.Language = lang;
        _settings.Save();
        Loc.ApplySetting(lang);
        ApplyLanguageToUi();
    }

    /// <summary>Re-render everything a language switch touches: static XAML
    /// strings (bidirectional ApplyTo), the segmented controls whose items
    /// were baked at InitControls time, and the tray items created once in
    /// SetupTray. Poll() then re-renders all dynamic labels + tray
    /// status/pause headers in the new language on its next tick — it is
    /// called directly here so the flip is visible immediately.</summary>
    private void ApplyLanguageToUi()
    {
        Loc.ApplyTo(this);
        Title = Loc.T("听说看", "LisTalkCam");
        foreach (var render in _liveTexts.Values.ToList()) render();
        segReconnect.SetItems(new[] { Loc.Tr("每次询问"), Loc.Tr("总是自动连接"), Loc.Tr("从不自动") }, ReconnectModeIndex());
        segRate.SetItems(new[] { Loc.Tr("自适应"), Loc.Tr("锁定 48 kHz"), Loc.Tr("锁定 24 kHz"), Loc.Tr("锁定 16 kHz") },
            _settings.SampleRatePreference switch { "48000" => 1, "24000" => 2, "16000" => 3, _ => 0 });
        segLanguage.SetItems(new[] { Loc.Tr("跟随系统"), "中文", "English" }, LanguageIndex());
        segAppearance.SetItems(AppearanceItems(), AppearanceIndex());
        accentPicker.Show(_settings.AccentColor);
        if (_trayOpen is not null) _trayOpen.Header = Loc.Tr("打开主窗口");
        if (_traySettings is not null) _traySettings.Header = Loc.Tr("设置…");
        if (_trayExit is not null) _trayExit.Header = Loc.Tr("退出听说看");
        SyncPauseLabels(); // pause labels are event-driven, not Poll-driven
        SetLocalIdentityTexts(); // one-shot formatted labels cannot be re-translated by the walk
        _lastListSig = ""; // discover rows / device lists rebuild in the new language on the next Poll
        Poll();
    }

    // Status lines are written once, when something happens. Keeping the recipe
    // instead of the finished string lets a language switch redraw them.
    private readonly Dictionary<Control, Action> _liveTexts = new();
    private void Live(TextBlock target, Func<string> text) => SetLive(target, () => target.Text = text());
    private void Live(Button target, Func<string> text) => SetLive(target, () => target.Content = text());
    private void SetLive(Control target, Action render) { _liveTexts[target] = render; render(); }

    // ---------------- the phones, one card each ----------------
    private IEnumerable<PhoneCard> Cards => phoneCards.Children.OfType<PhoneCard>();

    /// <summary>A switch or a device was changed on a card, or a device came or went.</summary>
    internal void Rearrange()
    {
        _audio.Rearrange();
        foreach (var card in Cards) card.Show(); // what one phone uses matters to the others
    }

    private void ShowCards(IReadOnlyList<PhoneSession> phones)
    {
        foreach (var gone in Cards.Where(c => !phones.Contains(c.Phone)).ToList()) { phoneCards.Children.Remove(gone); gone.Close(); }
        foreach (var phone in phones)
        {
            if (Cards.FirstOrDefault(c => c.Phone == phone) is { } card) { card.Show(); continue; }
            phoneCards.Children.Add(card = new PhoneCard(this, _engine, _audio, phone));
            Motion.Enter(card);
        }
    }

    private void ShowCardOf(PhoneSession phone)
    {
        ShowPage(Page.Device);
        Poll();
        Cards.FirstOrDefault(c => c.Phone == phone)?.BringIntoView();
    }

    /// <summary>All phones in a few words: on top of the page, in the sidebar and in the tray.</summary>
    private void ShowStatus(IReadOnlyList<PhoneSession> phones, DateTime now)
    {
        var here = phones.Where(p => p.Connected).ToList();
        bool any = phones.Count != 0, running = _engine.Running;
        string Names(IEnumerable<PhoneSession> of) => string.Join(Loc.T("、", ", "), of.Select(p => p.Name));
        // With several, the one that does best speaks for all.
        var first = here.FirstOrDefault(p => PhoneCard.StateOf(p, _engine.Paused).Flows) ?? here.FirstOrDefault() ?? phones.FirstOrDefault();
        string word = first is not null ? PhoneCard.StateOf(first, _engine.Paused).Word : running ? Loc.Tr("未连接") : Loc.Tr("服务未启动");
        string who = phones.Count == 1 ? phones[0].Name : Loc.F("{0} 台手机", here.Count == 1 ? "{0} phone" : "{0} phones", here.Count == 0 ? phones.Count : here.Count);

        devStatusWord.Text = word;
        devStatusWord.Foreground = any && here.Count == 0 ? Warn : Text1B;
        devPulse.IsActive = sidePulse.IsActive = any;
        if (!any)
        {
            devStatusInfo1.Text = running ? Loc.Tr("等待手机打开听说看") : Loc.Tr("服务已停止");
            devStatusInfo2.Text = Loc.F("本机 IP {0}", "This PC IP {0}", BridgeEngine.LocalIp());
            sideConnTitle.Text = Loc.Tr("未连接");
            sideConnSub.Text = running ? Loc.Tr("等待手机连接") : Loc.Tr("服务未启动");
        }
        else
        {
            var since = now - first!.SinceUtc;
            devStatusInfo1.Text = here.Count == 0 ? Loc.Tr("连接中断，正在重连…")
                : phones.Count == 1 ? Loc.F("已连接 {0}:{1:D2}", "Connected {0}:{1:D2}", (int)since.TotalMinutes, since.Seconds)
                : here.Count == phones.Count ? Loc.F("已连接 {0}", "{0} connected", who) : Loc.F("已连接 {0}，还有 {1} 台正在重连", "{0} connected, {1} reconnecting", who, phones.Count - here.Count);
            devStatusInfo2.Text = _settings.Paused ? Loc.Tr("在托盘或设置 → 诊断里恢复") : Loc.Tr("断线会自动重连");
            sideConnTitle.Text = $"{word} · {who}";
            sideConnSub.Text = here.Count == 0 ? Loc.Tr("连接中断，正在重连…") : phones.Count > 1 ? Names(here)
                : (first.Stats.RttMs >= 0 ? $"UDP · {first.Stats.RttMs:F0} ms" : "UDP") + $" · {Protocol.RateHz(first.RateCode) / 1000} kHz";
        }

        // A phone of ours is right here but not connected: offer that first.
        var near = running ? _engine.NearbySnapshot().FirstOrDefault(d => d.Paired && d.Online && _engine.Phone(d.DeviceId) is null) : null;
        void Offer(Button connect, bool wanted)
        {
            connect.Tag = near;
            if (connect.IsEnabled) connect.Content = wanted ? Loc.F("连接 {0}", "Connect {0}", near!.Name) : Loc.Tr("添加手机");
        }
        cardNobody.IsVisible = !any;
        tvNobody.Text = !running ? Loc.Tr("服务已停止") : near is null ? Loc.Tr("等待手机连接") : Loc.F("{0} 在附近，还没有连接", "{0} is nearby, not connected", near.Name);
        tvNobodyHint.Text = !running ? Loc.Tr("听说看服务已停止，手机无法发现这台电脑")
            : near is null ? Loc.F("在手机上打开听说看即可自动找到这台电脑 · 本机 IP：{0}", "Open LisTalkCam on your phone and it will find this PC automatically · This PC IP: {0}", BridgeEngine.LocalIp())
            : Loc.T("点「连接」，或在手机的听说看里点这台电脑。手机上可能会先问一下", "Press Connect, or tap this PC in LisTalkCam on the phone. The phone may ask first");
        btnStartService.IsVisible = !running;
        btnGotoDiscover.IsVisible = running;
        btnGotoDiscover.Classes.Set("pri", near is null);
        btnReconnect.IsVisible = near is not null;
        if (near is not null) Offer(btnReconnect, true);
        rowMore.IsVisible = any && running && phones.Count < BridgeEngine.MaxPhones;
        tvMore.Text = near is not null ? Loc.F("{0} 在附近，还没有连接", "{0} is nearby, not connected", near.Name)
            : Loc.F("可以同时用 {0} 台手机，每台都有自己的摄像头、麦克风和扬声器", "Up to {0} phones work at the same time, each with its own camera, microphone and speaker", BridgeEngine.MaxPhones);
        Offer(btnMore, near is not null);

        if (_tray is not null && _settings.Notifications)
            _tray.ToolTipText = !any ? Loc.Tr("听说看 · 等待手机连接") : here.Count == 0 ? Loc.Tr("听说看 · 重连中") : Loc.F("听说看 · 已连接 {0}", "LisTalkCam · Connected to {0}", Names(here));
        if (_trayStatus is not null)
            _trayStatus.Header = !any ? Loc.Tr("听说看 · 未连接")
                : $"{Loc.Tr("听说看")} · {word} · {who}" + (here.Count == 1 && phones.Count == 1 && first!.Stats.RttMs >= 0 ? $" · {first.Stats.RttMs:F0} ms" : "");
        ShowTrayPhones(here);
    }

    private void ConnectNearby(Button b)
    {
        if (b.Tag is not NearbyDevice d) { ShowPage(Page.Discover); return; }
        _engine.TapConnect(d);
        DeviceRowInteraction.ShowRequested(b, TimeSpan.FromSeconds(3), () => Loc.F("连接 {0}", "Connect {0}", d.Name));
    }

    /// <summary>Settings and About: is there a virtual sound card for other apps to record from?</summary>
    private void UpdateVdevStatus()
    {
        string desc, pill;
        IBrush pillBg, pillFg;
        if (_audio.Outputs.Any(AudioRoutePolicy.IsVirtual))
        {
            desc = Loc.T("已检测到虚拟声卡，其他软件可以把手机当麦克风用", "A virtual audio device is installed, so other apps can use the phone as a microphone");
            pill = Loc.T("可用", "Available"); pillBg = AccentDim; pillFg = Accent;
        }
        else
        {
            desc = Loc.T("没有检测到虚拟声卡。装一个（例如 VB-CABLE）以后，其他软件才能把手机当麦克风用；用手机听电脑的声音不受影响", "No virtual audio device found. Other apps can use the phone as a microphone only after one, such as VB-CABLE, is installed. Hearing PC sound on the phone works without it");
            pill = Loc.T("未检测到", "Not detected"); pillBg = WarnDim; pillFg = Warn;
        }
        tvVdevDesc.Text = desc;
        tvAboutVdev.Text = desc;
        pillVdev.Background = pillBg;
        pillVdevText.Text = pill;
        pillVdevText.Foreground = pillFg;
    }

    private void SetServiceRunning(bool run)
    {
        if (run && !_engine.Running)
        {
            try { _engine.Start(); }
            catch (Exception ex)
            {
                StartupLog.Error("BridgeEngine.Start", ex);
                AppendLog(Loc.T($"[服务] 监听 UDP {_config.Port} 失败：{Loc.Reason(ex)}", $"[Service] Could not listen on UDP {_config.Port}: {Loc.Reason(ex)}"));
                Poll();
                return;
            }
            AppendLog(Loc.T("[服务] 听说看服务已启动", "[Service] Started"));
        }
        else if (!run && _engine.Running)
        {
            _engine.Stop();
            AppendLog(Loc.T("[服务] 听说看服务已停止（已通知手机断开）", "[Service] Stopped (the phone was told)"));
        }
        Poll();
    }

    // ---------------- online update (modal overlay, spec §3.11) ----------------
    private bool _updateBusy;
    private CancellationTokenSource? _activeUpdateCheck;
    private bool _checkWasRequested;
    private UpdateChecker.UpdateInfo? _pendingWin;
    private UpdateChecker.UpdateInfo? _pendingAndroid;
    private string _updateCheckedAt = "";

    private void OpenUpdateEntry()
    {
        if (_updateBusy) { _ = CheckForUpdatesAsync(manual: true); return; }
        if (_pendingWin is not null) ShowFoundModal(_pendingWin);
        else if (_pendingAndroid is not null) ShowPhoneOnlyModal(_pendingAndroid);
        else _ = CheckForUpdatesAsync(manual: true);
    }

    /// <summary>One window for everything about updates. What is not named is not shown.</summary>
    private void ShowModal(string title, string? from = null, string to = "", string notes = "", string error = "", bool progress = false,
        Bitmap? qr = null, string? later = null, string? close = null, string? go = null)
    {
        modalTitle.Text = title;
        modalVerFrom.Text = from ?? UpdateChecker.CurrentVersion;
        modalVerTo.Text = to; modalVerArrow.IsVisible = to.Length > 0;
        modalNotes.Text = notes; modalNotesBox.IsVisible = notes.Length > 0;
        modalError.Text = error; modalError.IsVisible = error.Length > 0;
        modalProgress.IsVisible = progress;
        modalQr.Source = qr; modalQr.IsVisible = modalQrCap.IsVisible = qr is not null;
        foreach (var (button, text) in new[] { (modalLater, later), (modalClose, close), (modalGo, go) })
        {
            button.Content = text;
            button.IsVisible = text is not null;
        }
        updateScrim.IsVisible = true;
    }
    private void HideUpdateModal() => updateScrim.IsVisible = false;
    private void ShowChecking() => ShowModal(Loc.Tr("正在检查更新…"), close: Loc.Tr("取消"));

    private void ShowFoundModal(UpdateChecker.UpdateInfo info) => ShowModal(Loc.Tr("发现新版本"), to: info.Version,
        notes: (info.Notes.Length > 0 ? info.Notes + "\n\n" : "") + (info.CanInstall
            ? Loc.T("更新时听说看会关闭一下，装好后自己打开。设置和配对都会保留。手机也请更新到同一个版本。",
                "LisTalkCam closes for a moment during the update and opens again by itself. Settings and pairings are kept. Update the phone to the same version too.")
            : Loc.T("到下载页下载安装包，运行它就行，设置和配对都会保留。手机也请更新到同一个版本。",
                "Get the Setup from the download page and run it. Settings and pairings are kept. Update the phone to the same version too.")),
        later: Loc.Tr("稍后提醒"), go: info.CanInstall ? Loc.T("立即更新", "Update now") : Loc.Tr("打开下载页"));

    private void ShowPhoneOnlyModal(UpdateChecker.UpdateInfo android)
    {
        Bitmap? qr = null;
        try
        {
            var code = new QRCodeGenerator().CreateQrCode(UpdateChecker.AndroidPackage(android.Version), QRCodeGenerator.ECCLevel.M);
            qr = new Bitmap(new MemoryStream(new PngByteQRCode(code).GetGraphic(8)));
        }
        catch { /* the notes alone, then */ }
        ShowModal(Loc.F("手机端有新版本 {0}", "New version for the phone: {0}", android.Version),
            from: Loc.F("这台电脑已经是 {0}", "This PC is already on {0}", UpdateChecker.CurrentVersion),
            notes: android.Notes, qr: qr, close: Loc.Tr("知道了"));
    }

    private void GoUpdate()
    {
        HideUpdateModal();
        if (_pendingWin is not { } next) return;
        if (next.CanInstall) _ = InstallUpdateAsync(next); else OpenPage(UpdateChecker.ReleasePage(next.Version));
    }

    private UpdateChecker.UpdateInfo? _downloading;
    private void ShowDownloading(UpdateChecker.UpdateInfo next) => ShowModal(Loc.F("正在下载 {0}", "Downloading {0}", next.Version),
        to: next.Version, progress: true, later: Loc.T("放到后台", "Hide"), close: Loc.Tr("取消"));

    /// <summary>Downloads the new version and hands over to its Setup, which closes this one and opens the new one.
    /// Whoever has put the download aside is not interrupted at its end: the next click installs it.</summary>
    private async Task InstallUpdateAsync(UpdateChecker.UpdateInfo next)
    {
        if (_updateBusy) return;
        _updateBusy = true; _downloading = next;
        using var cancel = new CancellationTokenSource();
        _activeUpdateCheck = cancel;
        var progress = new UpdateInstaller.Progress();
        void Tell()
        {
            double share = progress.Size > 0 ? (double)progress.Done / progress.Size : 0;
            modalBar.IsIndeterminate = progress.Size == 0;
            modalBar.Value = share;
            modalProgressText.Text = progress.Size == 0 ? Loc.T("正在连接…", "Connecting…") : $"{progress.Done / 1e6:F1} / {progress.Size / 1e6:F1} MB";
            btnSideUpdate.Content = Loc.F("正在下载 {0}%", "Downloading {0}%", (int)(share * 100));
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => Tell();
        string error = "";
        try
        {
            ShowDownloading(next);
            Tell(); timer.Start();
            AppendLog(Loc.T($"[更新] 下载 {next.Version}", $"[Update] Downloading {next.Version}"));
            string setup = await Task.Run(() => UpdateInstaller.DownloadAsync(UpdateChecker.WindowsSetup(next.Version), next.WindowsSha256, progress, cancel.Token));
            timer.Stop(); _downloading = null;
            AppendLog(Loc.T("[更新] 下载完成，内容和发布的一致", "[Update] Downloaded, and it is the published file"));
            if (updateScrim.IsVisible)
            {
                ShowModal(Loc.F("正在安装 {0}", "Installing {0}", next.Version), to: next.Version, progress: true);
                modalBar.IsIndeterminate = true;
                modalProgressText.Text = Loc.T("听说看会关闭一下，装好后自己打开", "LisTalkCam closes for a moment and opens again by itself");
                int code = await UpdateInstaller.InstallAsync(setup);
                error = Loc.F("安装程序没有完成（{0}）", "The Setup did not finish ({0})", code);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status) { error = Loc.F("服务器返回 HTTP {0}", "Server returned HTTP {0}", (int)status); }
        catch (HttpRequestException ex) { error = Loc.F("网络不可达：{0}", "Network unreachable: {0}", ex.Message); }
        catch (Exception ex) { error = ex.Message; }
        finally { timer.Stop(); _activeUpdateCheck = null; _downloading = null; _updateBusy = false; }
        if (_reallyExit) return;
        Live(btnSideUpdate, () => Loc.F("有新版本 {0}", "Update {0} available", next.Version));
        if (error.Length == 0) return;
        AppendLog(Loc.T("[更新] 没有成功：", "[Update] Failed: ") + error);
        ShowModal(Loc.T("没有更新成功", "The update did not work"), to: next.Version, error: error,
            later: Loc.Tr("打开下载页"), close: Loc.Tr("关闭"), go: Loc.T("重试", "Try again"));
    }

    internal void OpenPage(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AppendLog(Loc.T($"[更新] 打不开 {url}：{ex.Message}", $"[Update] Could not open {url}: {ex.Message}")); }
    }

    internal void LookForUpdate() => _ = CheckForUpdatesAsync(manual: true);

    /// <summary>Look for a new version. When the user asked, exactly one outcome shows: found, only the
    /// phone has one, up to date, or failed and why. By itself (after starting) it speaks up only
    /// when there is something new.</summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateBusy)
        {
            if (!manual || _activeUpdateCheck is not { IsCancellationRequested: false }) return;
            if (_downloading is { } now) ShowDownloading(now); else { _checkWasRequested = true; ShowChecking(); }
            return;
        }
        _updateBusy = true;
        _checkWasRequested = manual;
        using var cancel = new CancellationTokenSource();
        _activeUpdateCheck = cancel;
        try
        {
            if (manual) { Live(tvUpdateStatus, () => Loc.Tr("正在检查更新…")); ShowChecking(); }
            var report = await UpdateChecker.FetchReportAsync(UpdateChecker.UpdateManifestUrl, cancel.Token);
            if (cancel.IsCancellationRequested || _reallyExit) return;
            manual = _checkWasRequested;
            AppendLog(Loc.T("[更新] ", "[Update] ") + report.Summary);
            if (report.Latest is not { } latest)
            {
                string reason = report.Error ?? Loc.Tr("更新信息无法识别");
                Live(tvUpdateStatus, () => Loc.F("检查失败：{0}", "Check failed: {0}", reason));
                if (manual) ShowModal(Loc.Tr("检查更新失败"), error: reason, close: Loc.Tr("关闭"));
                return;
            }
            _updateCheckedAt = DateTime.Now.ToString("HH:mm");
            Live(tvUpdDesc, () => Loc.F("当前版本 {0} · 上次检查 {1}", "Current version {0} · Last checked {1}", UpdateChecker.CurrentVersion, _updateCheckedAt));
            _pendingWin = UpdateChecker.IsNewer(latest.Version) ? latest : null;
            var phones = _engine.Phones.Where(p => p.Connected && p.AppVersion.Length > 0).Select(p => p.AppVersion).DefaultIfEmpty(UpdateChecker.CurrentVersion);
            _pendingAndroid = phones.Any(v => UpdateChecker.IsNewerThan(latest.Version, v)) ? latest : null;
            navUpdateDot.IsVisible = btnSideUpdate.IsVisible = _pendingWin is not null || _pendingAndroid is not null;
            if (_pendingWin is { } next)
            {
                Live(btnSideUpdate, () => Loc.F("有新版本 {0}", "Update {0} available", next.Version));
                Live(tvUpdateStatus, () => Loc.F("发现新版本 {0}", "Version {0} is available", next.Version));
                ShowFoundModal(next);
            }
            else if (_pendingAndroid is { } forPhone)
            {
                Live(btnSideUpdate, () => Loc.F("手机端更新 {0}", "Phone update {0}", forPhone.Version));
                Live(tvUpdateStatus, () => Loc.F("手机端有新版本 {0}", "New version for the phone: {0}", forPhone.Version));
                if (manual) ShowPhoneOnlyModal(forPhone);
                else
                {
                    Live(tvBanner, () => Loc.F("手机端有新版本 {0}，点这里扫码下载", "Version {0} is out for the phone. Click here to scan and download", forPhone.Version));
                    bannerInfo.IsVisible = true;
                }
            }
            else
            {
                bannerInfo.IsVisible = false;
                Live(tvUpdateStatus, () => Loc.Tr("已是最新版本"));
                if (manual) ShowModal(Loc.Tr("已是最新版本"), close: Loc.Tr("知道了"));
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Live(tvUpdateStatus, () => Loc.T("已取消检查更新", "Update check cancelled"));
        }
        finally { _activeUpdateCheck = null; _updateBusy = false; }
    }

    // ---------------- tray / background ----------------
    private void SetupTray()
    {
        _trayStatus = new NativeMenuItem(Loc.Tr("听说看 · 未连接")) { IsEnabled = false };
        _trayOpen = new NativeMenuItem(Loc.Tr("打开主窗口"));
        _trayOpen.Click += (_, _) => ShowFromTray();
        _trayPause = new NativeMenuItem(Loc.Tr("暂停传输"));
        _trayPause.Click += (_, _) => TogglePause();
        _traySettings = new NativeMenuItem(Loc.Tr("设置…"));
        _traySettings.Click += (_, _) => { ShowFromTray(); ShowPage(Page.Settings); };
        _trayExit = new NativeMenuItem(Loc.Tr("退出听说看"));
        _trayExit.Click += (_, _) => RequestExit();
        // What concerns one phone comes in between, see ShowTrayPhones.
        var menu = new NativeMenu { Items = { _trayStatus, new NativeMenuItemSeparator(), _trayOpen, _trayPause, new NativeMenuItemSeparator(), _traySettings, new NativeMenuItemSeparator(), _trayExit } };
        _tray = new TrayIcon { ToolTipText = Loc.T("听说看", "LisTalkCam"), Menu = menu };
        try { _tray.Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LisTalkCam/listalkcam.ico"))); } catch { }
        _tray.Clicked += (_, _) => ShowFromTray();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _tray });
    }

    /// <summary>What the tray menu offers for one phone. With several, that is in a menu of its own under the phone's name.</summary>
    private sealed record TrayPhone(PhoneSession Phone, NativeMenuItem Mic, NativeMenuItem Speaker, NativeMenuItem Camera, NativeMenuItem Off, List<NativeMenuItemBase> Shown);

    private void ShowTrayPhones(List<PhoneSession> here)
    {
        if (_tray?.Menu is not { } menu) return;
        if (!_trayPhones.Select(t => t.Phone).SequenceEqual(here))
        {
            foreach (var old in _trayPhones.SelectMany(t => t.Shown)) menu.Items.Remove(old);
            _trayPhones.Clear();
            foreach (var phone in here)
            {
                static NativeMenuItem Switch() => new() { ToggleType = NativeMenuItemToggleType.CheckBox };
                NativeMenuItem mic = Switch(), speaker = Switch(), camera = Switch(), off = new();
                mic.Click += (_, _) => { phone.MicOn = !phone.MicOn; Rearrange(); };
                speaker.Click += (_, _) => { phone.SpeakerOn = !phone.SpeakerOn; Rearrange(); };
                camera.Click += (_, _) =>
                {
                    Cards.FirstOrDefault(c => c.Phone == phone)?.ToggleCamera();
                    if (phone.CameraRequested) { ShowFromTray(); ShowCardOf(phone); } // it says what to do on the phone
                };
                off.Click += (_, _) => _engine.Disconnect(phone);
                NativeMenuItemBase[] own = [mic, speaker, camera, new NativeMenuItemSeparator(), off];
                List<NativeMenuItemBase> shown;
                if (here.Count == 1) shown = [.. own, new NativeMenuItemSeparator()];
                else
                {
                    var under = new NativeMenu();
                    foreach (var item in own) under.Items.Add(item);
                    shown = [new NativeMenuItem(phone.Name) { Menu = under }];
                    if (phone == here[^1]) shown.Add(new NativeMenuItemSeparator());
                }
                foreach (var item in shown) menu.Items.Insert(menu.Items.IndexOf(_traySettings!), item);
                _trayPhones.Add(new TrayPhone(phone, mic, speaker, camera, off, shown));
            }
        }
        foreach (var t in _trayPhones)
        {
            t.Mic.Header = Loc.Tr("麦克风 → 电脑"); t.Mic.IsChecked = t.Phone.MicOn;
            t.Speaker.Header = Loc.Tr("电脑 → 扬声器"); t.Speaker.IsChecked = t.Phone.SpeakerOn;
            t.Camera.Header = Loc.Tr("摄像头 → 电脑"); t.Camera.IsChecked = t.Phone.CameraRequested;
            t.Camera.IsEnabled = t.Phone.CameraRequested || t.Phone.CameraCapable;
            t.Off.Header = here.Count == 1 ? Loc.F("断开 {0}", "Disconnect {0}", t.Phone.Name) : Loc.Tr("断开");
        }
    }

    /// <summary>Also runs when the app is started a second time (see Program).</summary>
    public void ShowFromTray()
    {
        ShowActivated = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int how);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    /// <summary>Someone at the phone waits for an answer here: out of the tray, up from the taskbar and in
    /// front of other windows, but without taking the keyboard away from whatever it is used for.</summary>
    private void ComeIntoView()
    {
        if (!IsVisible) { ShowActivated = false; Show(); }
        if (TryGetPlatformHandle() is not { HandleDescriptor: "HWND", Handle: var h }) return;
        if (WindowState == WindowState.Minimized) ShowWindow(h, 4 /* as it was, not activated */);
        // Above everything for a moment, then an ordinary window again: that leaves it in front.
        foreach (nint place in (nint[])[-1, -2]) SetWindowPos(h, place, 0, 0, 0, 0, 0x13 /* no move, no size, not activated */);
    }

    public void RequestExit()
    {
        _reallyExit = true;
        _activeUpdateCheck?.Cancel();
        _settings.Save(); _config.Save();
        try { _engine.Stop(); } catch { }
        try { _engine.DesktopCamera!.Dispose(); } catch { }
        try { _audio.Dispose(); } catch { }
        try { _mdns.Dispose(); } catch { }
        if (_tray is not null) _tray.IsVisible = false;
        ExitAction?.Invoke();
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_reallyExit && _settings.CloseToTray)
        {
            e.Cancel = true;
            Hide(); // beacon + connection acceptance keep running in the tray
            return;
        }
        if (!_reallyExit) RequestExit();
        base.OnClosing(e);
    }

    private void TogglePause()
    {
        _settings.Paused = !_settings.Paused;
        _settings.Save();
        SyncPauseLabels();
        AppendLog(_settings.Paused ? Loc.T("[传输] 已暂停（仍会发现和配对手机，只是没有声音）", "[Streaming] Paused (phones are still found and paired, there is just no sound)") : Loc.T("[传输] 已恢复", "[Streaming] Resumed"));
        Poll();
    }

    /// <summary>B-03: the pause labels live in two places (Settings button,
    /// tray item) and must always mirror the persisted state — including
    /// at startup, where TogglePause never ran and the XAML/tray constants
    /// previously claimed "pause" while already paused.</summary>
    private void SyncPauseLabels()
    {
        btnPause.Content = _settings.Paused ? Loc.Tr("恢复传输") : Loc.Tr("暂停传输");
        if (_trayPause is not null) _trayPause.Header = _settings.Paused ? Loc.Tr("恢复传输") : Loc.Tr("暂停传输");
    }

    // ---------------- virtual camera ----------------
    internal async Task SetUpCamera(bool install)
    {
        var work = _engine.DesktopCamera!.SetUpAsync(install);
        ShowCameras(); // says to look out for the question that Windows asks
        await work;
        ShowCameras();
    }

    internal static string SettingUpText() => Loc.T("请在 Windows 的提示里选「是」，几秒钟就好…", "Choose Yes when Windows asks. It takes a few seconds…");

    /// <summary>The virtual cameras as such, in Settings, and what the cards say about them.</summary>
    private void ShowCameras()
    {
        foreach (var card in Cards) card.ShowCamera();
        var cam = _engine.DesktopCamera!;
        btnSystemCam.IsVisible = cam.CanSetUp || cam.IsSetUp;
        btnSystemCam.IsEnabled = !cam.SettingUp;
        btnSystemCam.Content = cam.IsSetUp ? Loc.T("卸载", "Remove") : Loc.T("安装", "Install");
        tvSystemCam.Text = cam.SettingUp ? SettingUpText() : cam.SetUpError
            ?? (cam.CanSetUp ? Loc.T("安装后，相机、Teams、腾讯会议、浏览器等所有软件都能选到「LisTalkCam」。Windows 会请求一次管理员同意", "Once it is installed, every app lists “LisTalkCam”, from the Camera app of Windows to Teams and browsers. Windows asks for an administrator once")
            : !cam.IsSetUp ? Loc.T("需要 Windows 11。在这台电脑上，只有一部分软件能选到「LisTalkCam」，而且只有一台手机的画面", "Needs Windows 11. On this PC, only some apps list “LisTalkCam”, and only for one phone")
            : !cam.Enabled ? Loc.T("已安装。上面的开关关着，其他软件现在看不到它", "Installed. The switch above is off, so other apps do not see it now")
            : cam.Error(1) ?? Loc.T("已安装。听说看运行时，所有软件都能选到「LisTalkCam」", "Installed. While LisTalkCam is running, every app lists “LisTalkCam”"));
    }

    private bool _firewallLater;
    /// <summary>Without a rule Windows drops what phones send, and nothing here would show why.</summary>
    private void UpdateFirewall()
    {
        firewallBar.IsVisible = !_firewallLater && !_engine.Connected && !AppConfig.IsTestProfile
            && _engine.Firewall.CurrentState == FirewallGuard.State.RuleMissing;
        if (!firewallBar.IsVisible) return;
        tvFirewall.Text = Loc.T("Windows 防火墙还没有放行听说看，手机可能连不上。点「放行」后需要管理员确认，只放行这个程序。",
            "Windows Firewall does not let LisTalkCam through yet, so phones may fail to connect. Allowing it needs an administrator and covers this program only.");
        btnFirewallFix.Content = Loc.T("放行", "Allow");
        btnFirewallLater.Content = Loc.T("以后再说", "Later");
    }

    /// <summary>A phone wants to connect or to pair, and waits for the answer here.</summary>
    private void UpdateAsk()
    {
        bool ask = _engine.KnockingPhoneId.Length != 0 && !_engine.KnockCompares;
        if (ask)
        {
            bool pair = _engine.KnockIsPairing, full = _engine.KnockIsFull;
            string name = _engine.KnockingPhoneName;
            tvAsk.Text = full ? Loc.F("{0} 想连接，但已经连着 {1} 台手机了。断开其中一台，它就会连上", "{0} wants to connect, but {1} phones are connected already. Disconnect one of them, and it comes in", name, BridgeEngine.MaxPhones)
                : pair ? Loc.F("{0} 想和这台电脑配对", "{0} wants to pair with this PC", name)
                : Loc.F("{0} 想连接这台电脑", "{0} wants to connect to this PC", name);
            btnAskYes.IsVisible = !full;
            btnAskYes.Content = pair ? Loc.Tr("配对") : Loc.Tr("连接");
            btnAskNo.Content = pair ? Loc.T("不配对", "Don't pair") : Loc.T("这次不连", "Not now");
            if (!bannerAsk.IsVisible && _settings.ReturnAskNotify) ComeIntoView();
        }
        bannerAsk.IsVisible = ask;
    }

    /// <summary>A new phone shows the same six digits as this bar. Nothing goes either way until someone
    /// has confirmed them at both ends, so the bar must not be missed.</summary>
    private void UpdateCodes(DateTime now)
    {
        var asked = _engine.Comparing;
        // A 3.2.0 phone that scanned the QR code puts the question to its own user; here is what to compare with.
        bool there = asked is null && _engine.LastVerifyCode.Length != 0 && _engine.LastPairUtc != _verifySeenUtc && now - _engine.LastPairUtc < TimeSpan.FromMinutes(2);
        string code = asked?.Code ?? (there ? _engine.LastVerifyCode : "");
        bool agreed = asked is { Agreed: true };
        if (code.Length != 0) _pairHintUntilUtc = default;
        verifyBar.IsVisible = code.Length != 0 || now < _pairHintUntilUtc;
        tvVerifyCode.IsVisible = code.Length != 0;
        tvVerifyCode.Text = code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
        tvVerify.Text =
            agreed ? Loc.F("电脑这边已经确认。再到 {0} 上点「一样」，就开始传声音和画面", "Confirmed here. Tap Same on {0} as well, and sound and picture start", asked!.Phone)
            : asked is not null ? Loc.F("{0} 上显示的也是这六位数吗？两边都点了「一样」，才会有声音和画面", "Does {0} show the same six digits? Sound and picture start once Same is pressed at both ends", asked.Phone)
            : there ? Loc.F("{0} 上显示的也是这个码的话，在手机上点确认。不一样就点取消", "If {0} shows the same code, confirm on the phone. If not, cancel there", _engine.LastPairPhone)
            : Loc.T("现在到手机上的听说看里点「配对」，再核对两边显示的六位数", "Now tap Pair in LisTalkCam on the phone, then compare the six digits on both screens");
        btnVerifyOk.Content = asked is null ? Loc.Tr("知道了") : Loc.T("一样", "Same");
        btnVerifyOk.IsVisible = !agreed;
        btnVerifyNo.Content = agreed ? Loc.Tr("取消") : Loc.T("不一样", "Different");
        btnVerifyNo.IsVisible = asked is not null;
        if (asked is not null && code != _codeShown && _settings.ReturnAskNotify) ComeIntoView();
        _codeShown = asked is null ? "" : code;
    }

    private void AnswerCodes(bool same)
    {
        if (_codeShown.Length != 0) _engine.AnswerCodes(_codeShown, same);
        _verifySeenUtc = _engine.LastPairUtc; _pairHintUntilUtc = default;
        Poll();
    }

    // ---------------- periodic UI ----------------
    private void Poll()
    {
        // pair-code rotation (10 min) + QR refresh
        if (_config.EnsurePairCode()) _config.Save();
        tvPairCode.Text = _config.PairCode;
        int left = _config.PairCodeSecondsLeft;
        tvPairCountdown.Text = Loc.F("{0} 分 {1} 秒后自动更换", "Changes in {0} min {1} s", left / 60, left % 60);
        string payload = _engine.PairingQrPayload();
        if (payload != _lastQrPayload)
        {
            _lastQrPayload = payload;
            try
            {
                var gen = new QRCodeGenerator();
                var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.L);
                var png = new PngByteQRCode(data).GetGraphic(8);
                imgQr.Source = new Bitmap(new MemoryStream(png));
            }
            catch (Exception ex) { AppendLog(Loc.T($"[二维码] 生成失败：{ex.Message}", $"[QR code] Could not be made: {ex.Message}")); }
        }
        var now = DateTime.UtcNow;
        UpdateCodes(now);
        var phones = _engine.Phones;
        _audio.Rearrange();
        ShowCards(phones);
        ShowStatus(phones, now);

        // one version for all of them
        var versions = phones.Where(p => p.Connected).Select(p => p.AppVersion.Length > 0 ? p.AppVersion : "?").Distinct().ToList();
        bool mismatch = phones.Any(p => p.VersionMismatch);
        pillVersions.Background = mismatch ? WarnDim : AccentDim;
        pillVersionsText.Foreground = mismatch ? Warn : Accent;
        pillVersionsText.Text = versions.Count == 0 ? Loc.Tr("未连接")
            : versions is [var same] && same == Protocol.AppVersion ? Loc.F("两端都是 {0}", "Both on {0}", same)
            : Loc.F("手机 {0} · 电脑 {1}", "Phone {0} · PC {1}", string.Join(Loc.T("、", ", "), versions), Protocol.AppVersion);

        btnToggleService.Content = _engine.Running ? Loc.Tr("停止服务") : Loc.Tr("启动服务");
        tvSvcDesc.Text = _engine.Running ? _settings.CloseToTray ? Loc.Tr("服务运行中 · 关闭窗口将最小化到托盘（可在设置里关掉）") : Loc.T("服务运行中", "Service running") : Loc.Tr("服务已停止 · 手机无法发现这台电脑");
        // R-W10 (first half): the UDP claim follows the engine state
        // instead of being a constant, and the wave-1 health line
        // (per-channel counters + verdict + firewall state) rides along
        // so "why is nothing found" is answerable from this row.
        tvDiscoveryStatus.Text = Loc.F("发现层：UDP 广播/信标 {0} · mDNS {1}", "Discovery: UDP broadcast/beacon {0} · mDNS {1}",
                _engine.Running ? Loc.Tr("已运行") : Loc.Tr("未运行"), _mdns.Status)
            + "\n" + _engine.DiscoveryHealthText;
        btnRepairFirewall.IsVisible = _engine.Firewall.CurrentState != FirewallGuard.State.Ok;
        tbScanInfo.Text = Loc.F("在手机上打开听说看，它就会出现在下面 · 已找 {0} 秒", "Open LisTalkCam on the phone and it appears below · {0} s so far", (int)(now - _discoverShownAt).TotalSeconds);

        tvTrayHint.IsVisible = _settings.CloseToTray;
        ShowCameras();
        UpdateVdevStatus();
        UpdateAsk();
        UpdateFirewall();
        RebuildDeviceLists();
    }

    // ---------------- discover page rows ----------------
    private void RebuildDeviceLists()
    {
        var nearby = _engine.NearbySnapshot();
        var sig = new System.Text.StringBuilder();
        foreach (var kv in _config.PairedPhones) sig.Append($"P{kv.Key}|{kv.Value.Name}|{kv.Value.LastSeen}|{kv.Value.LastIp}|");
        foreach (var d in nearby) sig.Append($"N{d.Key}|{d.Name}|{d.Ip}|{d.Online}|{d.Paired}|");
        foreach (var p in _engine.Phones.Where(p => p.Connected)) sig.Append($"C{p.Id}|");
        if (sig.ToString() == _lastListSig) return;
        _lastListSig = sig.ToString();

        // paired rows (config is the source of truth; nearby adds live state)
        pairedList.Children.Clear();
        foreach (var kv in _config.PairedPhones)
        {
            var live = nearby.FirstOrDefault(d => d.DeviceId == kv.Key);
            var phone = _engine.Phone(kv.Key);
            bool isCurrent = phone is { Connected: true };
            // v2.2.3 FB-6: fall back to the learned/stored IP when the phone
            // is not currently visible (e.g. on another subnet).
            string ip = live?.Ip ?? (string.IsNullOrEmpty(kv.Value.LastIp) ? "—" : kv.Value.LastIp);
            string transport = live is not null ? "Wi-Fi" : "—";
            var seen = DateTimeOffset.FromUnixTimeSeconds((long)kv.Value.LastSeen).LocalDateTime;
            string seenText = seen.Date == DateTime.Today ? Loc.F("今天 {0}", "Today {0}", seen.ToString("HH:mm"))
                : seen.Date == DateTime.Today.AddDays(-1) ? Loc.F("昨天 {0}", "Yesterday {0}", seen.ToString("HH:mm")) : seen.ToString("MM-dd HH:mm");
            string sub = Loc.F("{0} · {1} · 上次连接 {2}", "{0} · {1} · Last connected {2}", ip, transport, seenText);
            var action = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            if (live is not null && live.Online && !isCurrent)
            {
                var connect = new Button { Content = Loc.Tr("连接"), Classes = { "btn", "sm", "ghost" } };
                var dev = live;
                connect.Click += (_, _) => { _engine.TapConnect(dev); ConnectRequested(connect); AppendLog(Loc.T($"[发现] 已请求 {dev.Name} 连接", $"[Discovery] Asked {dev.Name} to connect")); };
                action.Children.Add(connect);
            }
            else if (!isCurrent && !string.IsNullOrEmpty(kv.Value.LastIp))
            {
                // offline but we know its last address (v2.2.3 FB-6): poke it
                // directly by unicast — the only way to reach it across subnets.
                var connect = new Button { Content = Loc.Tr("连接"), Classes = { "btn", "sm", "ghost" } };
                var id = kv.Key; var nm = kv.Value.Name;
                connect.Click += (_, _) => { _engine.TapConnectStored(id); ConnectRequested(connect); AppendLog(Loc.T($"[发现] 已向 {nm} 的上次地址发起连接", $"[Discovery] Trying the last known address of {nm}")); };
                action.Children.Add(connect);
            }
            if (isCurrent)
            {
                var off = new Button { Content = Loc.Tr("断开"), Classes = { "btn", "sm", "ghost" } };
                off.Click += (_, _) => _engine.Disconnect(phone!);
                action.Children.Add(off);
            }
            else
            {
                string gone = kv.Key, goneName = kv.Value.Name;
                action.Children.Add(DeviceRowInteraction.Confirmed(Loc.T("移除", "Remove"), Loc.T("确定移除？", "Remove it?"), () =>
                {
                    _engine.RemovePhone(gone);
                    AppendLog(Loc.T($"[配对] 已移除 {goneName}，再次使用需要重新配对", $"[Pairing] Removed {goneName}. It has to be paired again to be used"));
                    Poll();
                }));
            }
            string pillText = isCurrent ? Loc.T("已连接", "Connected") : live is not null && live.Online ? Loc.Tr("在线") : Loc.Tr("离线");
            pairedList.Children.Add(BuildDeviceRow(kv.Value.Name, sub, paired: true,
                tablet: kv.Value.Name.Contains("Tab"), pillText, pillKind: isCurrent ? 0 : 1, action));
        }
        pairedEmpty.IsVisible = _config.PairedPhones.Count == 0;

        // nearby unpaired rows
        nearbyList.Children.Clear();
        int newCount = 0;
        foreach (var d in nearby.Where(d => !d.Paired))
        {
            newCount++;
            string sub = $"{d.Ip} · Wi-Fi";
            var pair = new Button { Content = Loc.Tr("配对"), Classes = { "btn", "sm", "pri" } };
            var dev = d;
            pair.Click += (_, _) =>
            {
                _engine.TapPair(dev);
                DeviceRowInteraction.ShowPairRequested(pair, TimeSpan.FromSeconds(3));
                _pairHintUntilUtc = DateTime.UtcNow.AddSeconds(120); // as long as the engine lets this phone in
                Poll();
            };
            nearbyList.Children.Add(BuildDeviceRow(
                string.IsNullOrEmpty(d.Name) ? Loc.Tr("未知手机") : d.Name, sub, paired: false,
                tablet: d.Name.Contains("Tab"), Loc.Tr("未配对"), pillKind: 2, pair));
        }
        nearbyEmpty.IsVisible = newCount == 0;
    }

    private static void ConnectRequested(Button b) =>
        DeviceRowInteraction.ShowRequested(b, TimeSpan.FromSeconds(3), () => Loc.Tr("连接"));

    private Border BuildDeviceRow(string name, string sub, bool paired, bool tablet, string pillText, int pillKind, Control action)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        var iconBorder = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(10),
            Background = SurfaceInB, BorderBrush = Tokens.B("Stroke"), BorderThickness = new Thickness(1),
        };
        this.TryFindResource(tablet ? "IconTablet" : "IconPhone", out var iconRes);
        iconBorder.Child = new Avalonia.Controls.Shapes.Path
        {
            Data = iconRes as Avalonia.Media.StreamGeometry,
            Stroke = pillKind == 0 ? Accent : Text2, StrokeThickness = 1.7, Stretch = Stretch.Uniform,
            Width = 20, Height = 20, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        grid.Children.Add(iconBorder);
        var texts = new StackPanel { Margin = new Thickness(13, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Text1B, TextTrimming = TextTrimming.CharacterEllipsis });
        texts.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = Text2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 12, 0) });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(999), Padding = new Thickness(9, 2.5), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Background = pillKind == 0 ? AccentDim : pillKind == 2 ? WarnDim : SurfaceInB,
            Child = new TextBlock
            {
                Text = pillText, FontSize = 10.5, FontWeight = FontWeight.SemiBold,
                Foreground = pillKind == 0 ? Accent : pillKind == 2 ? Warn : Text2,
            },
        };
        Grid.SetColumn(pill, 2);
        grid.Children.Add(pill);
        action.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(action, 3);
        grid.Children.Add(action);
        return new Border
        {
            Background = paired ? Tokens.B("HeroGradient") : Tokens.B("Surface"),
            BorderBrush = Tokens.B(paired ? "StrokeHi" : "Stroke"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(16, 13),
            Child = grid,
        };
    }

    private void AppendLog(string msg)
    {
        _logLines.Add($"{DateTime.Now:HH:mm:ss} {msg}");
        while (_logLines.Count > 200) _logLines.RemoveAt(0);
        txtLog.Text = string.Join("\n", _logLines);
        txtLog.CaretIndex = txtLog.Text?.Length ?? 0;
    }
}
