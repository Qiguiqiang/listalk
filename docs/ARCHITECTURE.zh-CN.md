[English](ARCHITECTURE.md) | **简体中文**

# 架构

```text
安卓手机（一台或多台）                           Windows 电脑（一台或多台）
麦克风 ─ 去回声 ─ 加密 ──────────────▶ UDP ──▶ 选定的输出 ─▶ 虚拟声卡 ─▶ 其他软件
喇叭 ◀─ 各台电脑的混音 ◀───────────── 47731 ◀── 电脑的声音，或某个设备的声音
摄像头 ─ JPEG ───────────────────────▶      ──▶ 共享内存 ─▶ LisTalkCam 摄像头 ─▶ 其他软件
```

手机和电脑直接连接，只用一个 UDP 端口，不经过服务器。数据包格式见[协议（英文）](../PROTOCOL.md)。

## 手机端

Kotlin，只用安卓自带的接口，在 `app/src/main/java/com/qi/phoneaudiobridge`。

| 文件 | 作用 |
| --- | --- |
| `AudioEngine.kt` | 会话、发现、配对、收发和混音 |
| `SecureChannel.kt` | 密钥交换和加密 |
| `EchoProcessor.kt`、`EchoCanceller.kt` | 从麦克风里去掉手机自己喇叭的声音 |
| `ConsentCamera.kt`、`VideoPace.kt` | 点过允许之后拍摄并压缩画面，按网络能承受的量发送 |
| `SubnetSweep.kt`、`MdnsDiscovery.kt` | 几种找电脑的方式 |
| `MainActivity.kt`、`Skin.kt`、`AppLocale.kt` | 界面、颜色和语言 |
| `BridgeService.kt` | 让一切在后台继续运行 |

**去回声。** 手机自带的回声消除先处理一遍（有的话）。然后应用测出喇叭到麦克风的延迟，用自适应滤波减去喇叭正在放的声音，按频段压低剩下的部分，并防止啸叫。参考信号就是实际写进喇叭的内容，也就是各台电脑混好的声音。

**后台。** 摄像头开着时离开应用，应用会缩成小窗（画中画）。前台服务带有相机类型，所以锁屏后摄像头也能继续。关掉小窗就结束共享。

**网络。** 连上 VPN 时，手机保留 Wi-Fi 上的连接，同时在 VPN 里另开一条。广播穿不过 VPN，所以手机会逐个询问 VPN 路由指向的网段。VPN 接管全部流量时，路由里看不出有哪些网段，手机就去 ping 家用路由器的常见地址，有回应的就说明该去哪里找。会话认的是 `deviceId`，不是地址，所以切换路由节点或地址变了也不会断。发送被网络卡住满两秒时，手机会关掉端口再重新打开（`SendWatch.kt`），会话照常继续。

## 电脑端

C# 和 Avalonia，在 `windows-native/LisTalkCam`。发布的版本编译成机器码（.NET Native AOT），只带用得到的部分，所以安装包大约是带着整个 .NET 时的三分之一，窗口不到一秒就能打开。代价是程序运行时不能再查看自己的类，JSON 和 COM 用到的代码都在构建时生成，用不了的写法在构建时就会报错。

| 文件 | 作用 |
| --- | --- |
| `BridgeEngine.cs` | 协议的电脑这一端，负责找手机、决定谁能连进来 |
| `PhoneSession.cs`、`CameraSession.cs` | 一台手机的连接、开关、设备和摄像头 |
| `SecureChannel.cs` | 和手机端相同 |
| `AudioService.cs`、`AudioRoutePolicy.cs` | 通过 WASAPI 播放和录音，同一个设备只打开一次，由所有手机共用；会把手机声音原样送回去的接法会被拒绝 |
| `PhoneSound.cs`、`EchoRemoval.cs` | 混合各台手机的麦克风，并去掉别的手机喇叭放出来的声音 |
| `DesktopCamera.cs`、`SystemCamera.cs`、`DirectShowCamera.cs`、`VirtualCameraChannel.cs` | 给其他软件用的虚拟摄像头 |
| `UdpFrom.cs` | 从手机询问的那个地址回应它 |
| `MainWindow.axaml.cs`、`PhoneCard.axaml.cs` | 主窗口，每台手机一张卡片 |
| `Firewall.cs` | 检查 Windows 防火墙有没有放行手机，并提供放行 |
| `Discovery.cs` | 让 Windows 用 mDNS 广播这台电脑 |
| `Update.cs` | 检查新版本，下载安装包，核对后启动它 |
| `Loc.cs`、`Skin.cs` | 语言和颜色 |

**多台手机。** 最多同时连四台。每台手机有一个 `PhoneSession`，属于它的一切都在里面，只有声卡是共用的。同一个房间里的几台手机会先后听到同一个人的声音，所以混音时按各自音量占的比例来算。手机只会去掉自己喇叭的声音，别的手机放出来的声音由电脑去掉，用的是和手机上同一类滤波。

**通过 VPN 回应。** 从路由器的 VPN 连进来的手机不属于电脑所在的任何网段，Windows 会按默认路由回应它，而默认路由可能已经被电脑上的代理或 VPN 软件接管。`UdpFrom.cs` 把手机询问的那个地址写成来源地址，回应就会从拥有这个地址的网卡发出去。

**虚拟摄像头。** 应用用 `MFCreateVirtualCamera` 向 Windows 11 申请虚拟摄像头，每多一台手机就多申请一个，应用运行时它们就在，所有软件都能看到。Windows 的相机服务从一个小 DLL（`windows-native/SystemCamera`）取画面，但只载入登记给整台电脑的 DLL，所以 `SystemCamera.cs` 会以管理员身份再启动一次本程序来登记，只需一次。相机服务看不到用户会话里的内存，因此共享内存由这个 DLL 创建，只允许这一个用户打开，应用再向自己的摄像头询问它的名字。

登记之前用的是 `windows-native/DirectShowCamera`，只供一台手机使用，有 32 位和 64 位两份。它只登记在当前用户名下，不需要管理员权限，由 Windows 载入正在用摄像头的软件，看得到它的软件少一些。两者同一时间只登记一个，都打包在 exe 里。

**安装和更新。** `distribution/windows/setup.iss`（Inno Setup）只装给当前用户，并且总是装到同一个文件夹，因为防火墙规则和「开机自动启动」都按路径认程序。更新时，应用从发布页把新的安装包分成很多小段同时下载，断了就从断的地方接着下，再和 `update-v3.json` 里的 SHA-256 核对，然后启动它。安装包会请正在运行的应用退出，换成新版本后再打开。中途停下的话，会重新打开旧版本。

**在别的软件里当麦克风**需要虚拟声卡，例如 VB-CABLE。[`driver/`](../driver/README.zh-CN.md) 里的驱动还没有完成。

## 测试

`pc/` 是用 Python 写的第三份实现。测试让手机端代码、电脑端代码和 Python 互相通信，这样同一个误解不会因为两边写错得一样而藏起来。电脑端的窗口会在没有屏幕的情况下用两种语言各画一遍。全部由 [`checks.yml`](../.github/workflows/checks.yml) 运行。真实的手机、声卡和无线环境不在覆盖范围内。
