# Windows driver laboratory handoff (not a release)

Use **Check experimental audio driver and INF** on branch `qa/experimental-devices`;
select **handoff** only if an authorized driver lab needs the bytes.
False (default), push, tags, other refs and reruns never publish a lab artifact.
An opted-in dispatch on an ineligible ref or rerun is rejected rather than pretending to export.
A lab export is an Actions artifact, not private storage. Do not add confidential data or symbols.

The job must first compile the actual x64 kernel driver with signing off, generate a catalog
and pass standalone WDK InfVerif `/w` and `/h`. Each mode must reject an invalid control and pass
the actual packaged INF. Only then does it stage three byte-identical outputs, rechecking their
SHA-256 against the pre-verification hashes. The source commit must match the checked-out commit.
The manifest includes the actual stamped date and DriverVer, source and run URLs, hardware ID,
x64 architecture, minimum INF build and file lengths. The artifact expires after **3 days**.
There are no private keys, PFX files, symbols, executable installer, CAB, .hlkx, release or update feed.

Hand the archive and its independent Actions log to the authorized lab. Compare its three hashes
and source commit before preserving the original names in controlled staging; never install the
renamed lab artifact on user PCs. Retain the verified input and provenance before artifact expiry.

**Before production:** choose supported Windows 11 editions/releases and a monotonic product
DriverVer; test those exact product bytes with the matching HLK and real devices. A new build
is not automatically identical to this lab input. Complete organization/EV enrollment and have
an authorized signer package actual HLK tests in .hlkx for Partner Center, then independently verify
the returned Microsoft catalog, certification type and exact package. Exercise normal fresh
install/upgrade/uninstall and phone/PC duplex audio before release. Attestation for testing is
not WHCP/WHQL certification; this QA workflow performs neither kind of submission.

Microsoft: [Hardware program registration](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/hardware-program-register),
[signing offerings](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings),
[create a hardware submission](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/hardware-submission-create),
[validate a signature](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-validate).
