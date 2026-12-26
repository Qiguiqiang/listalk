**English** | [简体中文](README.zh-CN.md)

# LisTalkCam (听说看)

**Turn a spare Android phone into your PC's webcam, microphone and speaker.**

The phone's picture becomes a virtual camera called **LisTalkCam** that meeting and streaming apps on the PC can pick. Its microphone and loudspeaker work both ways at once, and the phone keeps its own loudspeaker out of its microphone. One phone can serve several PCs.

[Download the latest release](https://github.com/Qiguiqiang/listalk/releases/latest) · [Protocol](PROTOCOL.md) · [Architecture](docs/ARCHITECTURE.md)

**Version 3.2.0:** [Android APK](https://github.com/Qiguiqiang/listalk/releases/tag/android-v3.2.0) · [Windows portable ZIP](https://github.com/Qiguiqiang/listalk/releases/tag/windows-portable-v3.2.0). Both ends need 3.2.0: sound, picture and control are now encrypted, older versions cannot connect, and every phone has to be paired once more. The phone app installs next to 2.x under its own name; stop the old one and pair the PC again. The Windows build is not signed, so Windows may ask before it runs.

## Features

- **Two-way audio:** full-duplex PCM audio in 10 ms frames, with platform and software echo cancellation, double-talk protection, and feedback safeguards.
- **One phone, multiple PCs:** microphone fan-out, independent sessions, and a mixed return signal with per-PC volume and mute controls.
- **Discovery and pairing:** nearby devices over LAN broadcast and mDNS, with BLE-assisted presence detection on supported devices; QR code, six-digit pairing code, and manual IP alternatives.
- **Adaptive streaming:** per-session jitter buffers, 48/24/16 kHz rate adaptation, and reconnection for previously paired devices.
- **Device routing:** phone speakers, earpiece, Bluetooth or wired headphones; Windows WASAPI and virtual audio devices.
- **Background use:** Android foreground service and Windows system tray. Behaviour depends on the phone's permissions and battery policies.
- **Updates and language:** Android and Windows offer online updates and English/Chinese interfaces that follow the system language by default. Update downloads are checked against the manifest's SHA-256 hash.

Bluetooth connects the headset to the phone; BLE assists device discovery. Direct Bluetooth audio streaming between phone and PC is not a released feature. USB network tethering can carry the same LAN protocol.

## Phone as webcam

Connect, then switch on **Camera → PC** on the phone (or press **Open camera** on the PC and allow it on the phone). Pick **LisTalkCam** in the meeting or streaming app. It is a DirectShow camera: Windows' own Camera app and programs run as administrator do not list it. The app has to stay on the phone's screen while it shares.

## Networks: Wi-Fi, mesh, VPN, tunnels

- Same Wi-Fi, mesh Wi-Fi, cable or USB tethering: found by itself.
- Another subnet at home: enter it once under Settings → Other subnets.
- OpenVPN, WireGuard, Tailscale and the like: the phone keeps its Wi-Fi connection and opens a second one inside the VPN. After pairing it remembers every address the PC has, so it finds the PC at home and away. If a PC does not show up the first time, use **Enter IP manually** with its VPN address, or scan its QR code.
- The VPN must let the two devices reach each other over UDP 47731 (client-to-client in OpenVPN), and must not exclude LisTalkCam. On Windows, VPN adapters often count as a *public* network, where the firewall may block incoming packets; the Windows app offers to allow itself through.

## Get started

### Android and Windows

1. For the 2.x pair, download the matching Android APK and Windows setup EXE from [Releases](https://github.com/Qiguiqiang/listalk/releases/tag/v2.3.2). Android needs permission to install the APK and grant microphone access.
2. Install and start both applications. Put the phone and PC on the same trusted Wi-Fi network, or connect them through USB network tethering.
3. On the phone, select **Pair a new PC**, choose the nearby PC or use its pairing QR/code, and confirm that the verification code matches on both screens.
4. To send phone microphone audio to a meeting or recording application, select the appropriate virtual microphone on the PC. To listen to PC audio on the phone, select the corresponding PC capture source and the phone's desired output device.
5. Verify both directions independently, then play PC audio while speaking into the phone to check echo cancellation. Pair another PC to enable mixing and fan-out.

The Windows installer offers an optional LisTalk virtual audio driver when the build includes it. This driver is test-signed and has Windows security-mode prerequisites; it is not a production-signed driver. For ordinary use, an already-installed VB-CABLE can serve as the fallback. See [driver documentation](driver/README.md) for details. Device enumeration alone does not establish that the virtual driver passes audio; verify the actual recording/playback path. The installer itself may also trigger Windows SmartScreen because it is unsigned.

### Linux (reference implementation)

The Python implementation is a source-only Linux utility/reference peer, not the current Windows-native product and not feature-equivalent. It requires Python, PortAudio and a PulseAudio-compatible audio server (PulseAudio or PipeWire with `pipewire-pulse`). Run from the repository root:

```bash
bash pc/setup_linux_virtual.sh    # optional virtual sinks/sources
bash pc/start_linux.sh --gui
```

Use `bash pc/start_linux.sh --list-devices` to inspect audio devices, or omit `--gui` for console mode. See the [Linux launcher](pc/start_linux.sh) and [virtual-audio setup](pc/setup_linux_virtual.sh).

### When a PC and phone intermittently fail to connect

On Android, open **Add computer / nearby discovery → Connection log**, then tap **Copy** after a failed attempt. On Windows, open **Settings → Diagnostics → Open log folder** and compare `engine.log` for the same attempt. The Android history stores the latest 120 entries locally; times are UTC (Windows logs use local time). Reports contain LAN addresses; review them before sharing.

- `HELLO_NOT_SENT` / `HELLO_SEND_FAILED`: the phone did not send the handshake. Check its socket/network, not the Windows firewall first.
- `HELLO_SENT` without `HELLO_ACK`: compare the PC log. `HELLO_REJECTED` means the request reached the PC; reselect the phone on the PC or explicitly pair again if required. `HELLO_ACK_SENT` only means Windows submitted the reply, not that the phone received it.
- `BIND_FAILED`: check for another instance/helper already listening on UDP 47731. Do not disable the firewall globally.

## Architecture

```text
Android phone                       PC 1 / PC 2 / ...
Microphone -- independent sessions -> virtual microphone
Speaker    <- mixed PC audio       -- WASAPI / audio capture
           UDP 47731 (10 ms PCM16 mono frames)
```

The protocol shares UDP port 47731 for discovery, pairing, audio and keepalive packets. Sample-rate adjustment is global across the phone's active sessions; the jitter buffer is separate for each session. Echo processing uses the final playback mix as the reference. See [PROTOCOL.md](PROTOCOL.md) for packet formats and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the implementation overview.

## Build from source

| Component | Source and tooling |
| --- | --- |
| Android | [`app/`](app/) — Kotlin, Android framework APIs, no Gradle or AndroidX; JDK 17, Kotlin 1.9.24, Android SDK platform/build-tools 34 |
| Windows | [`windows-native/AirBridge/`](windows-native/AirBridge/) — .NET 8, Avalonia and NAudio; `win-x64` deployment, NSIS installer |
| Linux | [`pc/`](pc/) — Python + sounddevice |
| Virtual audio driver | [`driver/`](driver/) — VS 2022 + WDK; test signing |
| Virtual camera | [`windows-native/VirtualCamera/`](windows-native/VirtualCamera/) — Windows Media Foundation development source |
| Tests | [`tools/`](tools/) and [`pc/test_protocol.py`](pc/test_protocol.py) |

Android: set up the SDK and compiler paths documented in `build-android.sh`, then run:

```bash
bash build-android.sh
```

The script uses aapt2, Kotlin, d8, zipalign and apksigner. Its local debug signing key is for local development; it cannot replace an existing release signing key for an in-place update.

Windows: build/publish the [AirBridge project](windows-native/AirBridge/AirBridge.csproj) using .NET 8 on Windows, then build the installer with [installer.nsi](installer.nsi). The optional driver is built separately; see the [installer integration notes](driver/INTEGRATION-IN-SETUP.md).

Run the hardware-independent checks from the repository root:

```bash
python3 pc/test_protocol.py
bash tools/run_jvm_tests.sh
python3 tools/check_protocol_consistency.py
```

The JVM harness needs Java and Kotlin. A source checkout does not contain the APK or EXE; release validation must also run `python3 tools/check_protocol_consistency.py --require-release-artifacts --artifact-dir releases` against the actual build outputs before updating `update.json`.

## Project status and limitations

The current version is **3.2.0**; the 2.x update feed stays at **v2.3.2**. Real-world latency, echo cancellation and audio routing vary by phone, headphones, operating system and network. The source targets low latency; it is not a guarantee of measured end-to-end latency. The latency badge measures round-trip network time, not complete audio-path latency.

- Sound, picture and control are encrypted between phone and PC (P-256 key exchange, AES-256-GCM). Device names and addresses are still visible on the network, and the encryption has not had an outside review.
- Android audio focus/capture behaviour, device switching and Mesh roaming require device testing.
- Echo removal, VPN routing and the camera were tested in simulation and on an emulator, not yet on a range of real phones.
- Direct Bluetooth audio, direct non-network USB audio, and Opus compression remain future work. Reserved protocol fields do not mean these features are shipped.
- Production-signed Windows drivers and reproducible, cross-platform release builds remain development goals.

Please include device models, OS/app versions, network setup and the affected audio direction in a bug report. See [Issues](https://github.com/Qiguiqiang/listalk/issues).

## License

[Apache License 2.0](LICENSE).
