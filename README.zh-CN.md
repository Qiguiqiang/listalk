[English](README.md) | **简体中文**

# 听说看 LisTalkCam

**把闲置的安卓手机变成电脑的摄像头、麦克风和扬声器。**

手机的画面会变成电脑上的虚拟摄像头 **LisTalkCam**，会议和直播软件都能选。麦克风和扬声器可以同时用，手机不会把自己放出来的声音又收进去。一台手机可以同时连多台电脑。

[下载最新版](https://github.com/Qiguiqiang/listalk/releases/latest) · [通信协议](PROTOCOL.md) · [系统架构](docs/ARCHITECTURE.md)

**3.2.0 版：** [安卓 APK](https://github.com/Qiguiqiang/listalk/releases/tag/android-v3.2.0) · [Windows 便携版](https://github.com/Qiguiqiang/listalk/releases/tag/windows-portable-v3.2.0)。用摄像头需要两端都是 3.2.0。手机新版和 2.x 可以并存，先停掉旧版，再重新配对电脑。Windows 版没有签名，运行时系统可能会先询问。 3.2.0 起声音、画面和控制全部加密，两端都要更新，旧版连不上，手机需要重新配对一次。

## 主要功能

- **双向音频：** 全双工 PCM，每帧 10 ms，包含系统及软件回声消除、双讲保护与反馈抑制。
- **一台手机连接多台电脑：** 麦克风扇出、独立会话、多路返听混音，每台电脑独立音量和静音。
- **发现与配对：** 局域网广播和 mDNS，支持设备上的 BLE 辅助近感；可通过二维码、六位配对码或手动 IP 配对。
- **自适应：** 独立抖动缓冲、48/24/16 kHz 采样率调整、已配对设备重连。
- **设备路由：** 手机扬声器、听筒、蓝牙或有线耳机；Windows WASAPI 与虚拟音频设备。
- **后台运行：** Android 前台服务、Windows 系统托盘，实际效果取决于手机权限和电池策略。
- **更新及语言：** Android 与 Windows 支持在线更新和中英双语界面，默认跟随系统语言；更新下载按清单中的 SHA-256 校验。

蓝牙用于耳机与手机的连接，以及辅助近感发现；手机直接通过蓝牙向电脑传输音频不是当前已发布功能。USB 网络共享可承载同一局域网协议。

## 手机当摄像头

连接后，在手机上打开 **「摄像头 → 电脑」**，或在电脑上点「打开摄像头」再到手机上允许，然后在会议或直播软件里选 **LisTalkCam**。它是 DirectShow 摄像头，Windows 自带的「相机」和以管理员身份运行的软件看不到它。共享时手机上的听说看要留在屏幕上。详见[使用说明](docs/PHONE-CAMERA-zh.md)。

## 组网：局域网、mesh、VPN、隧道

- 同一个 Wi-Fi、mesh 组网、网线、USB 网络共享：自动发现。
- 家里分了多个网段：在「设置 → 跨网段查找」填一次电脑所在的网段。
- OpenVPN、WireGuard、Tailscale 等：手机保留 Wi-Fi 连接，同时在 VPN 里另开一条。配对后会记住电脑的全部地址，在家、在外都能找到。第一次没出现在列表里时，用「手动输入 IP」填电脑的 VPN 地址，或者扫电脑上的二维码。
- VPN 要允许两台设备互相访问 UDP 47731（OpenVPN 是 client-to-client），并且没有把听说看排除在外。Windows 常把 VPN 网卡算作「公用网络」，防火墙可能拦住进来的数据；电脑端会提示一键放行。

## 快速开始

### Android 与 Windows

1. 如使用两端均为 2.x 的版本，在 [Releases](https://github.com/Qiguiqiang/listalk/releases/tag/v2.3.2) 下载同版本 Android APK 和 Windows 安装包。Android 需要允许安装 APK，并授予麦克风权限。
2. 安装并启动两端，将电脑和手机连接到同一个可信 WiFi 网络，或者使用 USB 网络共享。
3. 手机点击「配对新电脑」，选择附近电脑或通过配对二维码/配对码连接，核对两端验证码一致后确认。
4. 手机作为麦克风时，在电脑会议或录制软件中选择对应虚拟麦克风；电脑声音回手机时，在电脑端选择相应声音采集源，手机端选择期望的输出设备。
5. 分别检测两个方向，再播放电脑音频并对手机说话检查回声消除。连接第二台电脑即可测试混音与扇出。

Windows 安装包在包含驱动组件时，提供可选的听说虚拟音频驱动。该驱动是测试签名版，对 Windows 安全模式有前置要求，暂非正式签名驱动。一般使用场景可用已安装的 VB-CABLE 作为替代。详见[驱动文档](driver/README.md)。仅枚举到虚拟设备不代表音频通路已验证，仍应实际测试录放音；安装包本身未签名也可能触发 Windows SmartScreen。

### Linux（参考实现）

Python 版是以源码提供的 Linux 工具及参考端，不是现行 Windows 原生客户端，功能并不完全一致。需 Python、PortAudio 与兼容 PulseAudio 的音频服务（PulseAudio 或启用 `pipewire-pulse` 的 PipeWire）。在仓库根目录运行：

```bash
bash pc/setup_linux_virtual.sh    # 可选：创建虚拟音频设备
bash pc/start_linux.sh --gui
```

`bash pc/start_linux.sh --list-devices` 可列举音频设备，不加 `--gui` 为控制台模式。详见 [Linux 启动脚本](pc/start_linux.sh)和[虚拟音频配置](pc/setup_linux_virtual.sh)。

### 电脑和手机偶发连不上时

安卓打开「添加电脑／附近设备 → 连接日志」，在失败后点「复制」。Windows 打开「设置 → 诊断 → 打开日志文件夹」，对照同次尝试的 `engine.log`。安卓仅在本机保留最近 120 条，时间为 UTC；Windows 使用本地时间。日志含局域网地址，分享前请检查。

- `HELLO_NOT_SENT` 或 `HELLO_SEND_FAILED`：手机未成功发出握手，先查手机网络、套接字，不要直接认定是电脑防火墙。
- `HELLO_SENT` 后没有 `HELLO_ACK`：对照电脑日志。`HELLO_REJECTED` 说明请求已抵达电脑，可在电脑重新点选手机或明确重新配对；`HELLO_ACK_SENT` 仅表示电脑已发回，不等于手机收到。
- `BIND_FAILED`：检查是不是另一个实例或辅助程序正占用 UDP 47731。不要直接关闭系统防火墙。

## 系统架构

```text
Android 手机                         PC 1 / PC 2 / ...
麦克风 ── 独立会话 ─────────────────▶ 虚拟麦克风
扬声器 ◀─ 多路电脑音频混音 ─────────── WASAPI / 音频采集
               UDP 47731（10 ms PCM16 单声道帧）
```

发现、配对、音频及保活共用 UDP 47731；手机全部会话统一调整采样率，各会话独立抖动缓冲。回声处理使用最终播放混音作为参考信号。包格式见 [PROTOCOL.md](PROTOCOL.md)，实现概述见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 源码构建

| 组件 | 源码与工具 |
| --- | --- |
| Android | [`app/`](app/) — Kotlin、原生 Android 框架，无 Gradle 或 AndroidX；JDK 17、Kotlin 1.9.24、Android SDK platform/build-tools 34 |
| Windows | [`windows-native/AirBridge/`](windows-native/AirBridge/) — .NET 8、Avalonia、NAudio；win-x64，NSIS 安装包 |
| Linux | [`pc/`](pc/) — Python + sounddevice |
| 虚拟音频驱动 | [`driver/`](driver/) — VS 2022 + WDK，测试签名 |
| 虚拟摄像头 | [`windows-native/VirtualCamera/`](windows-native/VirtualCamera/) — Windows Media Foundation 开发源码 |
| 测试 | [`tools/`](tools/) 和 [`pc/test_protocol.py`](pc/test_protocol.py) |

Android：按 `build-android.sh` 配置 SDK 与编译器路径，然后运行：

```bash
bash build-android.sh
```

脚本以 aapt2、Kotlin、d8、zipalign、apksigner 构建；本地生成的调试密钥仅供开发，不能替代已有发布签名密钥进行覆盖升级。

Windows：在 Windows 上使用 .NET 8 构建/发布 [AirBridge 项目](windows-native/AirBridge/AirBridge.csproj)，再通过 [installer.nsi](installer.nsi) 打包。可选驱动需另行构建，参考[安装包集成说明](driver/INTEGRATION-IN-SETUP.md)。

在仓库根目录运行不依赖音频硬件的测试：

```bash
python3 pc/test_protocol.py
bash tools/run_jvm_tests.sh
python3 tools/check_protocol_consistency.py
```

JVM 测试需 Java 和 Kotlin。源码仓库不包含 APK 或 EXE；发布前应对实际构建产物执行 `python3 tools/check_protocol_consistency.py --require-release-artifacts --artifact-dir releases`，通过后再更新 `update.json`。

## 当前状态与限制

当前版本是 **3.2.0**；2.x 的更新渠道停在 **v2.3.2**。实际延迟、回声消除和音频路由因手机、耳机、系统和网络而异；低延迟是设计目标，界面延迟徽章显示网络往返时间，而非完整音频链路延迟。

- 手机和电脑之间的声音、画面和控制已加密（P-256 密钥交换、AES-256-GCM）。设备名和地址在网络里仍然可见；加密部分没有经过第三方审查。
- Android 音频焦点、采集、设备切换与 Mesh 漫游仍需真机验证。
- 回声消除、VPN 选路和摄像头目前只在仿真和模拟器上验证过，还没有在多种真机上测试。
- 手机电脑间蓝牙直接传音频、非网络 USB 音频直连、Opus 压缩仍属未来功能，协议预留字段不代表已经实现。
- Windows 驱动正式签名以及跨平台可复现发布构建仍是开发目标。

反馈问题时请提供设备型号、操作系统/应用版本、网络与受影响的音频方向：[Issues](https://github.com/Qiguiqiang/listalk/issues)。

## 许可证

[Apache License 2.0](LICENSE)。
