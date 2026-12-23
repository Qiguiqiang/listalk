# LisTalk Audio · Windows native virtual device

**Source candidate, not a released or field-verified driver.** This branch implements an independent LisTalk virtual microphone and speaker. It does not require a separately installed virtual cable. It uses Microsoft's PortCls/WaveRT and KMDF, the Windows audio engine, and Microsoft's MS-PL sample as a starting point; [MS-PL and copyright notice](production/MS-PL.txt) is included.

| Direction | What to select |
|---|---|
| Phone mic → Windows app | Bridge render output: **LisTalk Mic Feed**. In the receiving Windows app select **LisTalk Microphone**. |
| Windows app → phone/headphones | In the source Windows app select **LisTalk Speaker**. In LisTalk choose its loopback as the PC sound source. |
| Both at once | The mic feed is a separate render endpoint, never the public speaker. It cannot be the Windows default. Do not capture the phone's own mic feed as the return. |

Only unprotected, shared-mode Windows audio is in scope. Dedicated per-adapter FIFO, bounded copy, zero on underrun and flush on session change, protection transitions and power changes; no audio file logging. New endpoints use a role property rather than matching a translated or renamed device. Seeing endpoints does not establish signal flow.

**Platforms:** candidate for Windows 11 client x64, build 22000+ (test currently serviced versions before claiming support). The Windows desktop application can target other versions; that does not mean this driver supports them. Windows 10, Windows Server, ARM64 and exclusive-mode routing are not covered.

**Installation:** use only a production release that explicitly includes Microsoft's hardware-dashboard-signed driver and the trusted publisher's signed setup. Under the per-user application's *interactive* setup choose **LisTalk 虚拟声卡**, then confirm the independent machine-wide installation. Silent app updates do not install drivers. The machine-wide uninstall entry is **LisTalk Audio**. As of this candidate, no signed production package or verified self-update exists. Do not run a legacy script, install a test certificate, or change Windows security settings.

**Old v2.3.2:** its public installer contains the older AirBridge test-signed sample. It used a different hardware ID and is not proof the phone microphone works. This candidate leaves its device, trust stores, policy and user selections alone. A pending legacy installation must be reviewed by the machine owner before trying a production install.

[Build, verify, release and acceptance checklist](INTEGRATION-IN-SETUP.md) · [Microsoft hardware signing](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings) · [Software volume in shared mode](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/software-volume-control-support).
