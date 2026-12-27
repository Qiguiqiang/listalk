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

**Networks.** The phone keeps its Wi-Fi socket when a VPN comes up and opens a second one inside the VPN. A session belongs to a `deviceId`, not to an address, so it survives a change of access point or address.

## PC

C# with Avalonia, in `windows-native/LisTalkCam`.

| File | Job |
| --- | --- |
| `BridgeEngine.cs` | The PC end of the protocol, one phone at a time |
| `SecureChannel.cs` | The same as on the phone |
| `AudioService.cs`, `AudioRoutePolicy.cs` | Playing and recording through WASAPI; refuses a route that would send the phone's sound back to it |
| `CameraSession.cs`, `VirtualCameraChannel.cs`, `DesktopCamera.cs` | Receives pictures, puts them into shared memory, registers the virtual camera |
| `Firewall.cs` | Tells whether Windows Firewall lets phones in, and offers to allow it |
| `Loc.cs`, `Skin.cs` | Language and colours |

**Virtual camera.** `windows-native/DirectShowCamera` is a small DLL, 32 and 64 bit, inside the exe. Windows loads it into the app that uses the camera, where it reads the newest picture from shared memory. It is registered for the current user, without administrator rights.

**Microphone in other apps** needs a virtual sound card, for example VB-CABLE. The driver in [`driver/`](../driver/README.md) is unfinished.

## Tests

`pc/` is a third implementation, in Python. The tests let the phone's code, the PC's code and Python talk to each other, so a misunderstanding cannot hide in two copies of the same mistake. The windows of the PC app are drawn in both languages without a screen. [`checks.yml`](../.github/workflows/checks.yml) runs all of it. Real phones, sound cards and radio links are not covered.
