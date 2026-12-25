using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;

namespace AirBridge;

/// <summary>
/// Localization (v2.2): follows the OS UI culture — CultureInfo.CurrentUICulture.
/// zh* → Chinese (the XAML/code source strings), everything else → English (default).
/// The brand name 「听说 LisTalk」 is never translated.
/// Static XAML strings are translated by walking the visual tree (ApplyTo);
/// dynamic strings go through Tr/T/F at their assignment sites.
/// Board item #2: a persisted user override (AppSettings.Language —
/// "zh" / "en" / "" = follow system) wins over the OS culture. ApplyTo is
/// bidirectional (Map forward, ReverseMap back) so a live switch in
/// Settings re-renders static strings in both directions.
/// </summary>
public static class Loc
{
    /// <summary>User override: "zh" | "en" | null (follow system).</summary>
    public static string? Override { get; set; }

    /// <summary>Apply the persisted AppSettings.Language value;
    /// "" or anything unknown = follow system.</summary>
    public static void ApplySetting(string? setting) =>
        Override = setting switch { "zh" => "zh", "en" => "en", _ => null };

    public static bool IsZh => Override switch
    {
        "zh" => true,
        "en" => false,
        _ => CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase),
    };
    public static bool IsEn => !IsZh;

    /// <summary>Pick by current culture.</summary>
    public static string T(string zh, string en) => IsZh ? zh : en;

    /// <summary>Translate a known Chinese source string; unknown strings pass through.</summary>
    public static string Tr(string zh) => IsZh ? zh : (Map.TryGetValue(zh, out var en) ? en : zh);

    /// <summary>Localized string.Format.</summary>
    public static string F(string zhFormat, string enFormat, params object?[] args) =>
        string.Format(IsZh ? zhFormat : enFormat, args);

    public static readonly Dictionary<string, string> Map = new()
    {
        // ---- language setting (board item #2) ----
        ["外观与语言"] = "Appearance and language",
        ["深色与浅色"] = "Dark or light",
        ["跟随系统时，Windows 切换深浅色，这里也一起变"] = "Follow system switches together with Windows",
        ["主题色"] = "Theme colour",
        ["按钮、开关和提示的颜色。跟随系统时用 Windows 的强调色"] = "For buttons, switches and highlights. Follow system uses the Windows accent colour",
        ["界面语言"] = "Interface language",
        ["跟随系统"] = "Follow system",
        ["界面显示语言，切换后立即生效"] = "Interface language — takes effect immediately",
        // ---- product name ----
        ["听说看 LisTalkCam"] = "LisTalkCam",
        ["麦克风 · 扬声器 · 摄像头"] = "Mic · Speaker · Camera",
        // ---- title bar / window chrome ----
        ["最小化"] = "Minimize",
        ["最大化 / 还原"] = "Maximize / Restore",
        ["关闭到托盘"] = "Close to tray",
        // ---- sidebar / navigation ----
        ["设备"] = "Devices",
        ["添加手机"] = "Add phone",
        ["设置"] = "Settings",
        ["更新"] = "Updates",
        ["关于"] = "About",
        ["未连接"] = "Not connected",
        ["等待手机连接"] = "Waiting for phone",
        ["有新版本"] = "Update available",
        // ---- device page: status bar / hero ----
        ["断线会自动重连"] = "Reconnects automatically",
        ["打开更新检查"] = "Open update check",
        ["● 已连接手机"] = "● Phone connected",
        ["已暂停 · 已连接手机"] = "Paused · Phone connected",
        ["重连中 · 连接中断"] = "Reconnecting · Connection lost",
        ["连接中断 · 正在重连，手机回来会自动续连"] = "Connection lost · Reconnecting — resumes automatically when the phone returns",
        ["已运行"] = "running",
        ["未运行"] = "not running",
        ["一键修复防火墙"] = "Repair firewall rule",
        ["采样率 "] = "Sample rate ",
        ["回声消除 "] = "Echo cancellation ",
        ["手机端"] = "On phone",
        [" 帧"] = " frame",
        ["端口 "] = "Port ",
        ["两端版本不一致"] = "Versions differ",
        ["断开连接"] = "Disconnect",
        ["在手机上打开听说看即可自动找到这台电脑"] = "Open LisTalkCam on your phone and it will find this PC automatically",
        ["启动服务"] = "Start service",
        ["停止服务"] = "Stop service",
        // ---- camera ----
        ["摄像头"] = "Camera",
        ["手机摄像头 → 电脑"] = "Phone camera → PC",
        ["在会议、直播软件里使用"] = "Use it in meeting and streaming apps",
        ["单独窗口显示"] = "Open in a window",
        ["给其他软件当摄像头用"] = "Use as a camera in other apps",
        ["第一次打开手机摄像头后，会议、直播软件的摄像头列表里会多出「LisTalkCam」。关掉这一项会把它从列表里移除，画面只在听说看里显示。Windows 自带的「相机」和以管理员身份运行的软件看不到它"] = "Once the phone camera has been used, “LisTalkCam” appears in the camera lists of meeting and streaming apps. Turning this off removes it there, and the picture is only shown in LisTalkCam. The Windows Camera app and apps run as administrator cannot see it",
        // ---- stats strip / sparkline ----
        ["连接详情"] = "Connection details",
        ["丢包率"] = "Packet loss",
        ["抖动"] = "Jitter",
        ["抖动缓冲"] = "Jitter buffer",
        ["上行（麦克风）"] = "Uplink (mic)",
        ["下行（扬声器）"] = "Downlink (speaker)",
        [" ms · 自适应"] = " ms · Adaptive",
        [" ms · 固定"] = " ms · Fixed",
        ["延迟 · 近 60 秒"] = "Latency · Last 60 s",
        ["当前 -- ms"] = "Now -- ms",
        // ---- channel cards ----
        ["音频通道"] = "Audio channels",
        ["两条通道可独立开关"] = "Each channel can be toggled separately",
        ["麦克风 → 电脑"] = "Microphone → PC",
        ["手机的声音送到电脑，当麦克风用"] = "Phone audio goes to the PC as a microphone",
        ["手机的声音送到哪个设备"] = "Send the phone's sound to",
        ["听说看设备"] = "LisTalkCam device",
        ["麦克风音量"] = "Microphone level",
        ["电脑声音音量"] = "PC sound level",
        ["电脑 → 扬声器"] = "PC → Speaker",
        ["电脑的声音送到手机播放"] = "PC audio plays on the phone",
        ["把电脑上哪里的声音送到手机"] = "PC sound to send to the phone",
        ["手机音量"] = "Phone volume",
        ["关闭窗口将最小化到系统托盘，传输不会中断 · 在手机上也能断开这台电脑"] = "Closing the window minimizes to the tray — streaming continues · You can also disconnect this PC from the phone",
        ["会与麦克风通道形成回路"] = "Would form a loop with the microphone channel",
        // ---- virtual device status ----
        ["正常工作"] = "Working",
        ["未安装"] = "Not installed",
        // ---- connect-page virtual-device hint (board item #1) ----
        ["打开声音设置"] = "Open Sound settings",
        ["正在检测…"] = "Detecting…",
        ["检测中"] = "Detecting",
        // ---- discover page ----
        ["手机和电脑连同一个 Wi-Fi，自动找到，不用输 IP"] = "Phones on the same Wi-Fi are found automatically, no IP address needed",
        ["重新扫描"] = "Rescan",
        ["正在扫描附近的手机…"] = "Scanning for nearby phones…",
        ["在手机上打开听说看，它就会出现在下面"] = "Open LisTalkCam on the phone and it appears below",
        ["已配对设备"] = "Paired devices",
        ["配对过一次，之后自动识别 · 是否自动连接，在「设置」里改"] = "Pair once, recognized from then on · Auto-connect is set in Settings",
        ["还没有配对过的手机"] = "No paired phones yet",
        ["附近的新设备"] = "New devices nearby",
        ["还没有发现新手机"] = "No new phones found yet",
        ["手机没有出现？"] = "Phone not listed?",
        ["在手机的听说看里点「扫码配对」扫这个二维码，或者点「输入配对码」。"] = "In LisTalkCam on the phone, tap “Scan QR code” and scan this one, or tap “Enter pairing code”.",
        ["配对码"] = "Pairing code",
        ["配对时两边会显示同一个 6 位验证码，核对一致后在手机上确认"] = "While pairing, both screens show the same 6-digit code. Check that they match, then confirm on the phone",
        ["连接"] = "Connect",
        ["自动连接"] = "Auto-connect",
        ["配对"] = "Pair",
        ["已发起…"] = "Requested…",
        ["传输中"] = "Streaming",
        ["在线"] = "Online",
        ["离线"] = "Offline",
        ["未配对"] = "Not paired",
        ["未知手机"] = "Unknown phone",
        [" · 蓝牙近感已确认在附近"] = " · Bluetooth proximity confirmed nearby",
        // ---- settings page ----
        ["修改即时生效，无需重启"] = "Changes apply immediately — no restart needed",
        ["连接与重连"] = "Connection & reconnect",
        ["手机回到附近时"] = "When the phone comes back nearby",
        ["短暂掉线（60 秒内）总会自动续连，不受此项影响"] = "Brief drops (under 60 s) always resume automatically, whatever is set here",
        ["每次询问"] = "Ask every time",
        ["总是自动连接"] = "Always connect",
        ["从不自动"] = "Never",
        ["开机自动启动"] = "Start on login",
        ["登录 Windows 后在托盘静默启动，不弹窗"] = "Starts silently in the tray after Windows login — no window pops up",
        ["关闭窗口时最小化到托盘"] = "Minimize to tray when the window closes",
        ["关掉窗口不退出，服务和传输继续；从托盘菜单可彻底退出"] = "Closing the window does not quit — service and streaming continue; quit fully from the tray menu",
        ["跨网段发现"] = "Cross-subnet discovery",
        ["家里有多个网段时（如 192.168.88.0/24、192.168.99.0/24），广播无法跨网段；填入后将逐个单播探测这些网段，多个用逗号分隔。本机网段与已配对手机的历史网段会自动探测"] = "On multi-subnet home networks (e.g. 192.168.88.0/24, 192.168.99.0/24) broadcast cannot cross subnets; subnets entered here are probed host-by-host by unicast (comma-separated). This PC's own subnet and paired phones' past subnets are probed automatically",
        ["音频"] = "Audio",
        ["回声消除"] = "Echo cancellation",
        ["手机外放电脑声音时，消除被手机麦克风收回去的回声（手机端处理）"] = "Removes the echo the phone mic picks up when PC sound plays aloud on the phone (handled on the phone)",
        ["手机端处理 · 已启用"] = "On phone · Enabled",
        ["采样率策略"] = "Sample-rate policy",
        ["自适应"] = "Adaptive",
        ["锁定 48 kHz"] = "Lock 48 kHz",
        ["锁定 24 kHz"] = "Lock 24 kHz",
        ["锁定 16 kHz"] = "Lock 16 kHz",
        ["网络变差时自动降低采样率保流畅，恢复后自动升回"] = "Lowers the sample rate automatically when the network degrades, and raises it again when it recovers",
        ["听说看虚拟音频设备"] = "LisTalkCam Virtual Audio Device",
        ["自动检查更新"] = "Check for updates automatically",
        ["当前版本 v2.3.2 · 发现新版本时在侧边栏提醒"] = "Current version v2.3.2 · New versions are flagged in the sidebar",
        ["检查更新"] = "Check for updates",
        ["更新状态"] = "Update status",
        ["尚未检查"] = "Not checked yet",
        ["手机与电脑版本一致性"] = "Phone / PC version match",
        ["手机和电脑最好用同一个版本，不一致时会提示先更新哪一端"] = "Phone and PC work best on the same version. If they differ, LisTalkCam says which one to update first",
        ["通知"] = "Notifications",
        ["连接状态通知"] = "Connection status notifications",
        ["手机连接、断开、重连成功时更新托盘提示"] = "Updates the tray hint when the phone connects, disconnects or reconnects",
        ["手机想连接时显示窗口"] = "Show the window when a phone wants to connect",
        ["「手机回到附近时」选了每次询问、窗口又收在托盘里时，自动显示窗口来询问"] = "With “Ask every time” chosen above and the window hidden in the tray, the window opens to ask",
        ["诊断"] = "Diagnostics",
        ["听说看服务"] = "LisTalkCam service",
        ["服务运行中 · 关闭窗口将最小化到托盘（可在设置里关掉）"] = "Service running · Closing the window minimizes to the tray (can be changed in Settings)",
        ["服务已停止 · 手机无法发现这台电脑"] = "Service stopped · Phones cannot discover this PC",
        ["查找手机的状态"] = "Phone discovery status",
        ["刷新设备列表"] = "Refresh device list",
        ["运行日志"] = "Log",
        ["打开日志文件夹"] = "Open log folder",
        ["听说看 LisTalkCam · 设置保存在本机，不上传任何数据"] = "LisTalkCam · Settings are stored locally — nothing is uploaded",
        // ---- about page ----
        ["手机和电脑共用麦克风、扬声器和摄像头"] = "One microphone, speaker and camera for phone and PC",
        ["传输协议"] = "Transport",
        ["局域网 UDP 直连，不经任何服务器，声音数据不出本地网络"] = "Direct LAN UDP — no server in between; audio never leaves the local network",
        ["虚拟音频设备"] = "Virtual audio device",
        ["本机"] = "This PC",
        ["开源许可"] = "Open-source license",
        ["Apache License 2.0 · 免费供所有人使用"] = "Apache License 2.0 · Free for everyone",
        // ---- tray menu ----
        ["听说看 LisTalkCam · 未连接"] = "LisTalkCam · Not connected",
        ["打开主窗口"] = "Open main window",
        ["暂停传输"] = "Pause streaming",
        ["恢复传输"] = "Resume streaming",
        ["断开"] = "Disconnect",
        ["设置…"] = "Settings…",
        ["退出听说看"] = "Exit LisTalkCam",
        ["听说看 LisTalkCam · 重连中"] = "LisTalkCam · Reconnecting",
        ["听说看 LisTalkCam · 等待手机连接"] = "LisTalkCam · Waiting for phone",
        // ---- connection states (dynamic) ----
        ["已暂停"] = "Paused",
        ["重连中"] = "Reconnecting",
        ["服务未启动"] = "Service not running",
        ["在托盘或设置 → 诊断里恢复"] = "Resume from the tray or Settings → Diagnostics",
        ["连接中断，正在重连…"] = "Connection lost — reconnecting…",
        ["手机回来会自动续连"] = "Resumes automatically when the phone returns",
        [" · 重连中"] = " · Reconnecting",
        ["等待手机打开听说看"] = "Waiting for the phone to open LisTalkCam",
        ["服务已停止"] = "Service stopped",
        ["等待手机连接"] = "Waiting for phone",
        ["流畅"] = "Smooth",
        ["一般"] = "Fair",
        ["偏高"] = "High",
        ["未知"] = "unknown",
        ["听说看服务已停止，手机无法发现这台电脑"] = "The LisTalkCam service is stopped — phones cannot discover this PC",
        // ---- update modal / four states ----
        ["发现新版本"] = "Update available",
        ["正在获取更新清单…"] = "Fetching the update manifest…",
        ["正在检查更新…"] = "Checking for updates…",
        ["取消"] = "Cancel",
        ["关闭"] = "Close",
        ["知道了"] = "OK",
        [" · 下载后校验 SHA-256"] = " · SHA-256 verified after download",
        ["本次更新"] = "What's new",
        ["手机端会同步提示更新，两端同版本才能继续连接。"] = "The phone will also prompt to update — both ends must be on the same version to stay connected.",
        ["电脑端已是最新，只需更新手机"] = "This PC is up to date — only the phone needs updating",
        ["用手机扫描下方二维码打开更新页。"] = "Scan the QR code below with your phone to open the update page.",
        ["用手机扫码打开手机端更新页"] = "Scan with your phone to open the phone update page",
        ["已是最新版本"] = "You are up to date",
        ["检查更新失败"] = "Update check failed",
        ["正在下载…"] = "Downloading…",
        ["稍后提醒"] = "Remind me later",
        ["下载并安装"] = "Download & install",
        ["已暂缓更新（点「检查更新」可再次下载）"] = "Update postponed (use \"Check for updates\" to download again)",
        ["更新清单无效（内容无法解析）"] = "Invalid update manifest (could not be parsed)",
        ["下载完成，正在校验 SHA-256…"] = "Download complete — verifying SHA-256…",
        ["校验不通过，已删除下载文件"] = "Verification failed — download deleted",
        ["安装包 SHA-256 校验不通过，文件已删除，不会运行未经验证的安装包。请稍后重试。"] = "The installer's SHA-256 does not match — the file was deleted and no unverified installer will be run. Please try again later.",
        ["更新包校验失败（SHA-256 不一致），已中止安装"] = "Update package failed verification (SHA-256 mismatch) — install aborted",
        ["下载完成，校验通过 · 即将启动安装…"] = "Download complete, verified · Starting the installer…",
        ["校验通过，正在启动安装程序…"] = "Verified — starting the installer…",
        // ---- audio routing warnings (AudioService, surfaced in UI) ----
        ["采集源是手机麦克风输出设备的环回——手机的声音会被原样发回手机"] = "The capture source is a loopback of the phone-mic output device — the phone's own audio would be sent straight back to it",
        ["采集源与手机麦克风共用同一条虚拟线缆（CABLE Output ← CABLE Input）——手机麦克风会混入电脑声音被发回"] = "The capture source shares one virtual cable with the phone microphone (CABLE Output ← CABLE Input) — the phone mic would be mixed into PC audio and sent back",
        ["未启动"] = "Not started",
        ["非 Windows，跳过"] = "Not Windows — skipped",
        // ---- board item #2 coverage additions ----
        ["已停止"] = "Stopped",
        ["UDP · 47731 · PCM16 · 协议 v2"] = "UDP · 47731 · PCM16 · Protocol v2",
        // NOTE: version-baked like the 当前版本 v… entry above — the release
        // checklist's version-literal sweep must update this key too.
        ["版本 v2.3.2 · Windows 版"] = "Version v2.3.2 · Windows",
    };

    // en → zh, built from Map for live switch-back. Entries whose English
    // text is itself a Chinese source string are skipped (ambiguous), as
    // are identity pairs; the first zh wins on duplicate English values.
    private static Dictionary<string, string>? _reverse;
    private static Dictionary<string, string> ReverseMap
    {
        get
        {
            if (_reverse is not null) return _reverse;
            var r = new Dictionary<string, string>();
            foreach (var (zh, en) in Map)
            {
                if (string.IsNullOrEmpty(en) || en == zh) continue;
                if (Map.ContainsKey(en)) continue;
                r.TryAdd(en, zh);
            }
            return _reverse = r;
        }
    }

    /// <summary>Translate a known English string back to its Chinese source;
    /// unknown strings pass through.</summary>
    public static string ReverseTr(string en) =>
        ReverseMap.TryGetValue(en, out var zh) ? zh : en;

    /// <summary>Translate every static string in the window's LOGICAL tree
    /// (TextBlock text + inline Runs, string Button contents, tooltips)
    /// into the currently selected language. The logical tree is walked,
    /// not the visual tree: hidden pages and not-yet-scrolled ScrollViewer
    /// content have no visual descendants until shown, and a visual walk
    /// silently misses them (found by the board #2 smoke renders — the
    /// lower Settings cards stayed Chinese in EN mode). At startup in
    /// Chinese this is a no-op — XAML already carries the Chinese source;
    /// after a live language switch it converts in either direction.</summary>
    public static void ApplyTo(Control root)
    {
        string X(string s) => IsZh ? ReverseTr(s) : Tr(s);
        foreach (var v in root.GetLogicalDescendants())
        {
            if (v is TextBlock tb)
            {
                if (!string.IsNullOrEmpty(tb.Text)) tb.Text = X(tb.Text!);
                if (tb.Inlines is not null)
                    foreach (var inline in tb.Inlines)
                        if (inline is Run run && !string.IsNullOrEmpty(run.Text))
                            run.Text = X(run.Text);
            }
            if (v is Button btn && btn.Content is string s && s.Length > 0)
                btn.Content = X(s);
            if (v is Control c)
            {
                var tip = ToolTip.GetTip(c);
                if (tip is string ts && ts.Length > 0) ToolTip.SetTip(c, X(ts));
            }
        }
    }
}
