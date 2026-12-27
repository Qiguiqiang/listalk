[English](README.md) | **简体中文**

# 听说看

**把闲置的安卓手机变成电脑的摄像头、麦克风和扬声器。**

**[下载最新版](https://github.com/Qiguiqiang/listalk/releases/latest)**：手机用的 APK 和 Windows 用的 ZIP 在同一个发布里，两端请用同一个版本。

- **摄像头。** 手机的画面在电脑上是一个名叫 LisTalkCam 的摄像头，Windows 的「相机」、Teams、腾讯会议、OBS、浏览器等软件都能选。
- **麦克风和扬声器同时用。** 手机会把自己喇叭放出来的声音从麦克风里去掉，对方听不到回声。
- **一台手机，多台电脑。** 每台电脑都能听到麦克风；各台电脑的声音混在一起播放，音量分开调。
- **两端怎么连网都行。** Wi-Fi、mesh 组网、网线、USB 网络共享，或者 OpenVPN、WireGuard、Tailscale 这类 VPN。
- **全程加密，不经过服务器。** 手机和电脑直接连接。
- 中英文界面，深色浅色，主题色可以跟随手机或电脑，也可以自己选。

## 开始使用

需要 Android 8.0 以上，电脑是 64 位 Windows 11。

1. **手机：** 安装 APK，打开听说看。安卓会先请求安装权限，之后再请求麦克风和相机权限。
2. **电脑：** 把 ZIP 解压到单独的文件夹，运行 `LisTalkCam.exe`，不用安装。程序没有发布者签名，Windows 可能会先询问。
3. **配对：** 在手机的列表里点这台电脑。两边屏幕会显示同样的六位数，核对后**两边都点「一样」**，之后才有声音和画面。也可以输入电脑上的配对码，或者扫电脑上的二维码，扫码不用核对。

电脑提示防火墙没有放行手机时，在那条提示上点**「放行」**。

### 从旧版本过来

- **3.0 或 3.1：** 手机没法在应用里升到 3.2，请下载一次 APK 直接覆盖安装；电脑换用新的 ZIP；然后重新配对一次。以后的版本可以在应用里更新。
- **2.x：** 新版会和它并存，请把两端的旧版退出并卸载。当时如果装过音频驱动，请[删除它留下的证书](driver/README.zh-CN.md#如果-2x-版本在电脑上装过驱动)。

## 摄像头

第一次用时，在电脑上点摄像头画面下方的**「安装」**。Windows 会请求一次管理员同意，之后所有软件都能选到它。手机上打开**「摄像头 → 电脑」**，再到别的软件的摄像头列表里选 **LisTalkCam**。详见[把手机当摄像头用](docs/CAMERA.zh-CN.md)。

## 在别的软件里当麦克风

Windows 上要有对应的声卡，别的软件才能选到这个麦克风。请装一个虚拟声卡，例如 [VB-CABLE](https://vb-audio.com/Cable/)，再在听说看里把它选为手机麦克风的输出，听说看会告诉你在别的软件里该选哪一项。不装也能从选定的输出设备听到手机的声音，电脑的声音也照样能在手机上播放。

## 网络

- **同一个 Wi-Fi、mesh 组网、网线、USB 网络共享：** 自动找到。
- **家里分了多个网段：** 在**「设置 → 跨网段查找」**里填一次。
- **VPN 或隧道：** 配对过后，手机记得电脑的全部地址，在家在外都能找到。第一次请扫二维码，或手动输入电脑的 VPN 地址。VPN 要允许两台设备互相访问 UDP 47731（OpenVPN 里是 `client-to-client`）。

### 连不上时

先看手机列表下面的状态，那里会写最可能的原因。再对照两边的日志：手机点列表下面的**「找不到电脑？查看连接日志」**，电脑在**「设置 → 诊断 → 打开日志文件夹」**。

| 日志里的内容 | 意思 |
| --- | --- |
| `HELLO_NOT_SENT`、`HELLO_SEND_FAILED` | 手机没发出去，检查手机的网络或 VPN |
| 有 `HELLO_SENT`，没有 `HELLO_ACK` | 没有收到回应。电脑的日志里也没有记录时，多半是被防火墙或路由器拦住了 |
| 电脑上有 `HELLO_REJECTED` | 电脑拒绝了这台手机，请重新配对 |
| 电脑上有 `BIND_FAILED` | 别的程序占用了 UDP 47731，常见的是旧版本还在运行 |

日志里有网络地址，发给别人之前请先看一遍。

## 目前的限制

- 共享摄像头时，手机上的听说看要留在屏幕上。
- 和普通摄像头一样，同一时间只能有一个软件使用这个虚拟摄像头。
- 设备名和地址在网络里是可见的。加密用的是标准算法（P-256、AES-256-GCM），但没有经过项目以外的人审查。
- 回声消除、VPN 选路和摄像头目前在仿真和模拟器上测试过，还没有在很多真机上测试。界面上的延迟是网络延迟，不是从麦克风到喇叭的全程延迟。
- 手机和电脑之间不支持用蓝牙传声音；手机连蓝牙耳机没有问题。

遇到问题请[反馈](https://github.com/Qiguiqiang/listalk/issues)，写上手机型号、两端版本和网络类型。

## 给开发者

| 目录 | 内容 |
| --- | --- |
| [`app/`](app/) | 安卓应用，Kotlin，不用 Gradle 和 AndroidX |
| [`windows-native/`](windows-native/) | Windows 应用（.NET 10、Avalonia、NAudio）、它的虚拟摄像头（C++）和测试 |
| [`pc/`](pc/README.md) | 电脑端的 Python 参考实现，用于测试和 Linux |
| [`driver/`](driver/README.zh-CN.md) | 未完成的虚拟声卡驱动，不在任何发布里 |
| [`tools/`](tools/)、[`release/`](release/README.md)、[`distribution/`](distribution/) | 测试、签名和打包 |

[架构](docs/ARCHITECTURE.zh-CN.md) · [协议（英文）](PROTOCOL.md) · [发布流程（英文）](release/README.md)

```bash
bash build-android.sh                                       # JDK 17、Kotlin 1.9.24、Android SDK 34
dotnet publish windows-native/LisTalkCam -c Release -o out  # 在 Windows 上，.NET 10 SDK
```

第二条之前先运行 `windows-native/build-cameras.ps1`，否则应用没有虚拟摄像头。全部测试见 [`checks.yml`](.github/workflows/checks.yml)。

## 许可证

[Apache License 2.0](LICENSE)
