**English** | [简体中文](ARCHITECTURE.zh-CN.md)

# Architecture

```text
Android phone (one or several)                   Windows PC (one or several)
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
| `SubnetSweep.kt`, `MdnsDiscovery.kt` | Ways to find a PC |
| `MainActivity.kt`, `Skin.kt`, `AppLocale.kt` | The screen, its colours and its language |
| `BridgeService.kt` | Keeps everything running in the background |

**Echo removal.** Android's own canceller works first, where the phone has one. Then the app measures the delay between loudspeaker and microphone, subtracts what the loudspeaker is playing with an adaptive filter, lowers what is left per frequency band, and guards against howling. The reference is exactly what is written to the loudspeaker: the finished mix of all PCs.

**In the background.** With the camera on, leaving the app shrinks it to a small window (picture-in-picture). The foreground service carries the camera type, so the camera also goes on with the screen locked. Closing the window ends sharing.

**Networks.** The phone keeps its Wi-Fi socket when a VPN comes up and opens a second one inside the VPN. No beacon gets through a VPN, so the phone asks every address of the networks its routes lead to. If the VPN takes everything, the routes name no network. Then the phone pings the usual addresses of home routers, and those that answer show where to look. A session belongs to a `deviceId`, not to an address, so it survives a change of access point or address. When the network has taken nothing for two seconds, the phone closes its socket and opens it again (`SendWatch.kt`), and the session goes on.

## PC

C# with Avalonia, in `windows-native/LisTalkCam`. A release is compiled to machine code (.NET Native AOT). Only what the program uses goes in, so the Setup is about a third of the size it would have with .NET inside, and the window opens in under a second. The price is that nothing may look into its own classes at run time: the code for JSON and for COM is generated during the build, and whatever would not work is an error there.

| File | Job |
| --- | --- |
| `BridgeEngine.cs` | The PC end of the protocol: finds phones and decides who gets in |
| `PhoneSession.cs`, `CameraSession.cs` | One phone: its link, switches, devices and camera |
| `SecureChannel.cs` | The same as on the phone |
| `AudioService.cs`, `AudioRoutePolicy.cs` | Playing and recording through WASAPI, each device once for all phones; refuses a route that would send the phone's sound back to it |
| `PhoneSound.cs`, `EchoRemoval.cs` | Mixes the microphones and takes the other phones' loudspeakers out of them |
| `DesktopCamera.cs`, `SystemCamera.cs`, `DirectShowCamera.cs`, `VirtualCameraChannel.cs` | The virtual cameras for other apps |
| `UdpFrom.cs` | Answers from the address a phone has asked |
| `MainWindow.axaml.cs`, `PhoneCard.axaml.cs` | The window, with a card for every phone |
| `Firewall.cs` | Tells whether Windows Firewall lets phones in, and offers to allow it |
| `Discovery.cs` | Has Windows announce the PC with mDNS |
| `Update.cs` | Looks for a new version, downloads its Setup, checks it and starts it |
| `Loc.cs`, `Skin.cs` | Language and colours |

**Several phones.** Up to four are connected at the same time. Each has a `PhoneSession` with everything that is its own, and only the sound cards are shared. Phones in the same room hear the same voice, one a little later than the other, so in the mix each counts as much as its share of the loudness. A phone removes only its own loudspeaker. What the others play is removed on the PC, with the same kind of filter as on the phone.

**Answers through a VPN.** A phone that comes in through the VPN of the router belongs to none of the PC's networks, so Windows would answer it by the default route. A proxy or VPN program on the PC may have taken that over. `UdpFrom.cs` names the address that was asked as the source, and the answer leaves through the adapter that has it.

**Virtual camera.** The app asks Windows 11 for one with `MFCreateVirtualCamera`, and for another one for each further phone. It exists while the app runs, and every app lists it. The camera service of Windows gets the pictures from a small DLL, `windows-native/SystemCamera`, which it loads only if it is registered for the whole PC. For that `SystemCamera.cs` starts the program a second time as administrator, once. The service cannot see the memory of a user's session, so the DLL makes the shared memory, lets nobody but that user open it, and the app asks its own camera for the name.

Until this has been set up there is `windows-native/DirectShowCamera`, 32 and 64 bit, for one phone. It is registered for the current user, without administrator rights, and Windows loads it into the app that uses the camera. Fewer apps see it. Only one of the two is registered at a time, and both are inside the exe.

**Setup and updates.** `distribution/windows/setup.iss` (Inno Setup) installs for the current user, always into the same folder, because the firewall rule and *Start on login* name the program by its path. For an update the app downloads the new Setup from the release in small parts, many at a time and each continued where it broke off, compares the SHA-256 with `update-v3.json` and starts it. The Setup asks the running app to quit, replaces it and opens the new one. If it is stopped before that, the old one opens again.

**Microphone in other apps** needs a virtual sound card, for example VB-CABLE. The driver in [`driver/`](../driver/README.md) is unfinished.

## Tests

`pc/` is a third implementation, in Python. The tests let the phone's code, the PC's code and Python talk to each other, so a misunderstanding cannot hide in two copies of the same mistake. The windows of the PC app are drawn in both languages without a screen. [`checks.yml`](../.github/workflows/checks.yml) runs all of it. Real phones, sound cards and radio links are not covered.
