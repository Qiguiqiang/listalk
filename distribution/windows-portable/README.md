# LisTalk 3.0.0 · Windows Portable Preview

**Windows 11 x64 · for Android LisTalk 3.0.0 · user-mode ZIP, not an installer.** This preview tests LAN pairing, two-way audio with endpoints you already have, and phone video **inside LisTalk**. It does not install a virtual microphone, a system camera, a service or a firewall rule. You do not need to install .NET or FFmpeg.

1. Download the ZIP from the project's GitHub release, compare its SHA-256 with the release note, then extract it into a private folder. On the PC, **exit the old LisTalk from its tray menu**. On the phone, stop the old app's service and open **LisTalk 3** ([Android release](https://github.com/Qiguiqiang/listalk/releases/tag/android-v3.0.0)).
2. On a trusted private LAN, run **LisTalk-Portable-Preview.exe** as your normal user. This build does not carry a Windows publisher signature. If company policy blocks it, stop and ask your administrator; do not disable security protections. Windows may ask for network permission: only use a trusted Private network, never a Public network.
3. Pair again with the new PC QR code/pairing code or explicitly select the phone in **Add phone**. The preview and installed client cannot run together. Check both screens, then check both directions separately using headphones at low volume. Seeing “connected” is not proof of audio. Without an existing virtual audio route, you can hear playback on the selected output, but this ZIP will not add a microphone for other Windows apps.
4. For video, choose **Phone camera** on the PC, open **Camera** on LisTalk 3 and confirm the correct PC on the phone. The picture appears in the LisTalk preview window, not in Windows Camera, OBS or Teams as a new system device.
5. Quit via the tray. Settings, new pairing identity and diagnostic logs are under **%LOCALAPPDATA%\LisTalk-Windows-Preview-v3** (logs are in the **logs** subfolder). The installed 2.x profile is not imported or edited. To remove the preview, exit, delete the extracted folder and, if desired, delete **only** its preview-profile folder. Windows/.NET may retain ordinary temporary/cache files. No in-app update or autostart: download any future preview manually.

**Test boundary:** candidate built for x64, with .NET 10.0.16 included. Windows 10, ARM64, Bluetooth-only links, all sound hardware and all Android models have not been certified. Windows’ firewall, Wi-Fi client isolation and VPNs can prevent LAN communication. On failure note the time and stage (not discovered / won't pair / connected but no audio / no picture), and review logs on both ends. Do not share config.json, QR codes, pairing codes or raw unredacted logs publicly.

## 中文快速开始

**这是 Windows 11 x64 的独立免安装预览，不是正式安装包。** 可测试局域网配对、用已有音频端点双向收听，以及在 LisTalk 窗口里看手机摄像头。**不安装虚拟声卡、系统摄像头、服务或防火墙规则**，也不用装 .NET 或 FFmpeg。

1. 从项目的 GitHub 预发布下载 ZIP，按发布说明核对 SHA-256，再完整解压。电脑先从托盘**退出旧 LisTalk**；手机停止旧版服务，打开 **LisTalk 3**。
2. 手机与电脑连同一受信任的专用局域网，以普通用户运行 **LisTalk-Portable-Preview.exe**。本版没有 Windows 发布者签名。若公司策略阻止运行，请找管理员，不要关闭安全防护。若 Windows 询问网络权限，仅在可信专用网络允许。
3. 重新扫电脑二维码、输入配对码，或在电脑「添加手机」明确点选对应手机；两个版本不能同时运行。核对两端后戴耳机、调低音量，分别听“手机→电脑”“电脑→手机”。看到“已连接”不等于声音已通。没有现成虚拟路由时可在选定输出听到声音，但其他录音软件里不会凭空多出麦克风。
4. 在电脑点「手机摄像头」，手机点「摄像头」并确认电脑名称。视频只显示在 LisTalk 窗口，不会成为系统相机、OBS 或 Teams 的新设备。
5. 从托盘退出。新配对、设置和日志单独保存在 **%LOCALAPPDATA%\LisTalk-Windows-Preview-v3**，日志在其中的 **logs**。不会沿用或覆盖旧版配置，也不会触发旧版自动更新或修改开机项。要移除，退出后删除解压目录；如须清除预览设置，只删上述预览配置目录。Windows/.NET 的普通缓存可能仍在。

未认证 Windows 10/ARM64 或所有真实声卡和手机；此包也不是正式驱动的验收凭据。遇到问题先记下具体时间与环节：找不到设备、配不上、已连无声，还是无画面。请勿公开配对码、二维码、配置文件或未脱敏日志。
