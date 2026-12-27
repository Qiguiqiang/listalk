**English** | [简体中文](README.zh-CN.md)

# LisTalkCam

**Turn a spare Android phone into your PC's camera, microphone and speaker.**

**[Download the latest version](https://github.com/Qiguiqiang/listalk/releases/latest)**: the APK for the phone and the Setup for Windows are in the same release. Use the same version on both.

- **Camera.** The phone's picture shows up on the PC as a camera called LisTalkCam, which every app can pick, from the Camera app of Windows to Teams, OBS and browsers. When you leave the app on the phone, the picture goes on in a small window.
- **Microphone and speaker, both at once.** The phone takes its own loudspeaker out of what its microphone hears, so the other side gets no echo.
- **Several phones, one PC.** Up to four at the same time, each with a camera, microphone and speaker of its own.
- **One phone, several PCs.** They all hear the microphone; their sound is mixed, each with its own volume.
- **Any network between the two.** Wi-Fi, mesh, cable, USB tethering, or a VPN such as OpenVPN, WireGuard or Tailscale.
- **Encrypted, without a server.** Phone and PC talk to each other directly.
- English and Chinese, light and dark, with the theme colour of the phone or PC or one of your own.

## Start

Needs Android 8.0 or later and 64-bit Windows 11.

1. **Phone:** install the APK and open LisTalkCam. Android asks for permission to install it, and later for the microphone and the camera.
2. **PC:** run the Setup. It installs LisTalkCam for your Windows user and needs no administrator. It has no publisher signature, so Windows may stop it first. Press **More info**, then **Run anyway**.
3. **Pair:** tap the PC in the phone's list. Both screens show the same six digits: compare them, then press **Same** on both. Sound and picture start after that. Instead of tapping you can type the PC's pairing code, or scan its QR code, where there is nothing to compare.

If the PC says that Windows Firewall blocks phones, press **Allow** there.

Both apps say when there is a new version. Press **Update now** on the PC and **Download & install** on the phone. Settings and pairings are kept.

To remove LisTalkCam from the PC, uninstall it in the settings of Windows. The virtual camera and the firewall rule go with it.

### Coming from an earlier version

- **3.2 or 3.3:** on the PC these were a ZIP. Run the Setup once, then delete the old folder. Settings and pairings are kept, and later versions update from inside the app. The phone does that already.
- **3.0 or 3.1:** the phone cannot update itself to 3.2 or later. Download the APK once and install it over the old one, run the Setup on the PC, then pair once more. Later versions update from inside the app.
- **2.x:** the new version installs next to it. Quit and uninstall the old one on both ends. If its setup also installed the audio driver, [remove its certificate](driver/README.md#if-listalkcam-2x-installed-its-driver-on-your-pc).

## Camera

The first time, press **Install** below the camera picture on the PC. Windows asks for an administrator once, and from then on every app lists the camera. Switch on **Camera → PC** on the phone, then pick **LisTalkCam** as the camera in the other app. A second phone is **LisTalkCam 2**, and so on. More in [Using the phone as a camera](docs/CAMERA.md).

## Several phones

Connect each phone the same way. Every phone has a card of its own on the PC, with switches, devices, volume and picture. The microphones of phones that go to the same output are mixed: whoever is spoken to is heard, and the sound the other phones play is taken out. To tell the phones apart in other apps, choose a different output for each.

## Microphone in other apps

Windows offers other apps a microphone only if there is a sound card for it. Install a virtual one, such as [VB-CABLE](https://vb-audio.com/Cable/), and choose it in LisTalkCam as the output for the phone's microphone. LisTalkCam then says what to pick in the other app. Without one you still hear the phone on the output you choose, and PC sound still plays on the phone.

## Networks

- **Same Wi-Fi, mesh, cable or USB tethering:** found by itself.
- **Another subnet at home:** enter it once under **Settings → Other subnets**.
- **VPN or tunnel:** with the VPN on, the phone also looks for the PC in the networks behind it, for example at home behind an OpenVPN router. The PC itself needs no VPN for that. If it is not found, scan its QR code or enter its address by hand. The VPN has to pass UDP 47731 to the PC, and if the PC is a VPN client as well, from client to client (in OpenVPN: `client-to-client`).

### If they do not connect

Look at the status below the list on the phone first; it names the likely reason. Then compare the two logs: on the phone **PC not listed? See the connection log** below the list, on the PC **Settings → Diagnostics → Open log folder**.

| In the log | Meaning |
| --- | --- |
| `HELLO_NOT_SENT`, `HELLO_SEND_FAILED` | The phone could not send: check its network or VPN |
| `HELLO_SENT`, but no `HELLO_ACK` | Nothing came back. If the PC's log shows nothing either, a firewall or the router is in the way |
| `HELLO_REJECTED` on the PC | The PC turned the phone away: pair again |
| `BIND_FAILED` on the PC | Another program uses UDP 47731, often an older version that is still running |

The logs contain network addresses. Look through them before you share them.

## Limits

- Some phones take the camera away from every app once the screen is off.
- Until the virtual camera is installed (see [Camera](#camera)), other apps can use the picture of one phone only.
- One app at a time can use the virtual camera, as with any webcam.
- Device names and addresses are visible on the network. The encryption uses standard parts (P-256, AES-256-GCM), but nobody outside the project has reviewed it.
- Echo removal, VPN routing, the camera and several phones at once were tested in simulations and on emulators, not yet on many real phones. The delay shown is that of the network, not of the whole way from microphone to loudspeaker.
- Sound over Bluetooth between phone and PC is not supported. Bluetooth headphones on the phone are.

Please [report problems](https://github.com/Qiguiqiang/listalk/issues) with the phone model, the versions and the kind of network.

## For developers

| Folder | Contents |
| --- | --- |
| [`app/`](app/) | Android app in Kotlin, without Gradle or AndroidX |
| [`windows-native/`](windows-native/) | Windows app (C#, compiled to machine code with .NET 10; Avalonia, NAudio), its virtual cameras (C++) and their tests |
| [`pc/`](pc/README.md) | The PC end in Python, for tests and Linux |
| [`driver/`](driver/README.md) | Unfinished virtual audio driver, not in any release |
| [`tools/`](tools/), [`release/`](release/README.md), [`distribution/`](distribution/) | Tests, signing and packaging |

[Architecture](docs/ARCHITECTURE.md) · [Protocol](PROTOCOL.md) · [Publishing a version](release/README.md)

```bash
bash build-android.sh                                       # JDK 17, Kotlin 1.9.24, Android SDK 34
dotnet publish windows-native/LisTalkCam -c Release -o out  # on Windows, .NET 10 SDK, C++ tools of Visual Studio
```

Run `windows-native/build-cameras.ps1` before the second one; without it the app has no virtual camera. [`package.py`](distribution/windows/package.py) makes the Setup out of it. All tests are in [`checks.yml`](.github/workflows/checks.yml).

## Licence

[Apache License 2.0](LICENSE)
