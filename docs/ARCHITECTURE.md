**English** | [简体中文](ARCHITECTURE.zh-CN.md)

# Architecture

```text
Android phone                                    Windows PC (one or several)
microphone ─ echo removal ─ encrypt ──▶ UDP ──▶ output you choose ─▶ virtual sound card ─▶ other apps
loudspeaker ◀─ mix of all PCs ◀─────── 47731 ◀── sound of the PC, or of one device
camera ─ JPEG ────────────────────────▶      ──▶ shared memory ─▶ LisTalkCam camera ─▶ other apps
```

Phone and PC talk directly, over a single UDP port and without a server. The packets are described in the [protocol](../PROTOCOL.md).

## Phone

Kotlin on plain Android APIs, in `app/src/main/java/com/qi/phoneaudiobridge`.

| File | Job |
| --- | --- |
| `AudioEngine.kt` | Sessions, discovery, pairing, sending, receiving and mixing |
| `SecureChannel.kt` | Key exchange and encryption |
| `EchoProcessor.kt`, `EchoCanceller.kt` | Takes the phone's own loudspeaker out of the microphone |
| `ConsentCamera.kt`, `VideoPace.kt` | Takes pictures and compresses them, after a tap; no more than the network carries |
| `SubnetSweep.kt`, `MdnsDiscovery.kt`, `BleDiscovery.kt` | Ways to find a PC |
| `MainActivity.kt`, `Skin.kt`, `AppLocale.kt` | The screen, its colours and its language |
| `BridgeService.kt` | Keeps everything running in the background |

**Echo removal.** Android's own canceller works first, where the phone has one. Then the app measures the delay between loudspeaker and microphone, subtracts what the loudspeaker is playing with an adaptive filter, lowers what is left per frequency band, and guards against howling. The reference is exactly what is written to the loudspeaker: the finished mix of all PCs.

**Networks.** The phone keeps its Wi-Fi socket when a VPN comes up and opens a second one inside the VPN. A session belongs to a `deviceId`, not to an address, so it survives a change of access point or address. When the network has taken nothing for two seconds, the phone closes its socket and opens it again (`SendWatch.kt`), and the session goes on.

## PC

C# with Avalonia, in `windows-native/LisTalkCam`.

| File | Job |
| --- | --- |
| `BridgeEngine.cs` | The PC end of the protocol, one phone at a time |
| `SecureChannel.cs` | The same as on the phone |
| `AudioService.cs`, `AudioRoutePolicy.cs` | Playing and recording through WASAPI; refuses a route that would send the phone's sound back to it |
| `CameraSession.cs`, `VirtualCameraChannel.cs` | Receives pictures and puts them into shared memory |
| `DesktopCamera.cs`, `SystemCamera.cs`, `DirectShowCamera.cs` | The virtual camera for other apps |
| `Firewall.cs` | Tells whether Windows Firewall lets phones in, and offers to allow it |
| `Loc.cs`, `Skin.cs` | Language and colours |

**Virtual camera.** The app asks Windows 11 for one with `MFCreateVirtualCamera`. It exists while the app runs, and every app lists it. The camera service of Windows gets the pictures from a small DLL, `windows-native/SystemCamera`, which it loads only if it is registered for the whole PC. For that `SystemCamera.cs` starts the program a second time as administrator, once. The service cannot see the memory of a user's session, so the DLL makes the shared memory, lets nobody but that user open it, and the app asks its own camera for the name.

Until this has been set up there is `windows-native/DirectShowCamera`, 32 and 64 bit. It is registered for the current user, without administrator rights, and Windows loads it into the app that uses the camera. Fewer apps see it. Only one of the two is registered at a time, and both are inside the exe.

**Microphone in other apps** needs a virtual sound card, for example VB-CABLE. The driver in [`driver/`](../driver/README.md) is unfinished.

## Tests

`pc/` is a third implementation, in Python. The tests let the phone's code, the PC's code and Python talk to each other, so a misunderstanding cannot hide in two copies of the same mistake. The windows of the PC app are drawn in both languages without a screen. [`checks.yml`](../.github/workflows/checks.yml) runs all of it. Real phones, sound cards and radio links are not covered.
