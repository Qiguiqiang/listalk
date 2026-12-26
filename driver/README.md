**English** | [简体中文](README.zh-CN.md)

# Virtual audio driver (unfinished)

**Not part of any release, and of no use to users yet.** It adds a speaker and a microphone called LisTalkCam to Windows, but no sound passes between them and the app: what is played goes nowhere, and the microphone gives a test tone. To use the phone as a microphone in other apps, install a virtual sound card such as VB-CABLE.

It is Microsoft's Simple Audio Sample with new names; see [CHANGES.md](CHANGES.md).

## If LisTalkCam 2.x installed its driver on your PC

Its setup put a certificate called *AirBridge Test Driver Signing (TEST ONLY)* among the certificates Windows trusts. The private key to it was public in this repository, so anybody could sign programs that such a PC trusts. Remove it: run `uninstall.bat`, or as administrator

```bat
certutil -delstore Root 42199589f0508b240cf91799d38b2c2b809f7f6b
certutil -delstore TrustedPublisher 42199589f0508b240cf91799d38b2c2b809f7f6b
```

Versions from 3.0 on install neither a driver nor a certificate.

## Trying it out

Only on a PC you can afford to break, best a virtual machine. Windows loads a driver without Microsoft's signature only in test mode with Secure Boot off, which lowers the protection of the whole PC.

1. Install Visual Studio 2022 with the C++ workload and the Windows Driver Kit 10.0.26100.
2. Switch off Secure Boot in the firmware settings. Have the BitLocker recovery key at hand.
3. Run `install.bat`. It builds the driver, signs it with a key made on this PC, turns on test mode, restarts once and carries on by itself.

`uninstall.bat` removes the device, the driver and the certificates, and offers to turn test mode off.

| File | Purpose |
| --- | --- |
| `src/` | The driver. Where it comes from: `src/UPSTREAM.txt` |
| `devnode/` | Small tool that creates and removes the device |
| `build-and-sign.bat`, `make-test-cert.ps1` | Used by `install.bat` |
