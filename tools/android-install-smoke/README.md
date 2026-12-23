# Android 3.0.0 installation check (isolated API 34)

This workflow is for the `qa/android-v3-emulator` branch only. A push there starts the job; registering it on the default branch would additionally allow manual dispatch. No signing environment, private key, publication or feed edit is involved. The job uses the official SDK emulator and Google AOSP API 34 x86_64 image on a fresh GitHub-hosted Ubuntu runner with KVM. No account, physical phone, camera, microphone or real PC is used.

It verifies published v2.3.2, the signed 3.0.0 preview, and the independently signed 3.0.0 from GitHub run 51371595784 (artifact 17679690695) against pinned hashes, package metadata and certificates. The cloud artifact has limited retention. If unavailable, the job must fail; do not substitute the public APK for the third file.

1. Install and launch v2.3.2. Grant only notification permission as a harmless OS-owned state marker; force-stop the old app.
2. Install and launch public v3. Confirm both actual Android registrations, distinct UIDs/data directories/provider authorities, and that the new install did not inherit the old app's notification grant. The test never opens the data directories.
3. On v3 set its separate notification marker. Replace it with the other same-signer, same-version APK via `adb install -r`. Check the SHA of Android's installed `base.apk` **actually changed to the cloud candidate**, while v3's UID, initial install time, authority and notification state persist; last update time advances. Confirm v2.3.2's installed bytes, identity, timestamps and grant have not changed. Launch v3, stop it, and launch the original once more.
4. An `evidence/install-smoke.json` report is written **only on success**. If setup or boot fails, the run stays red; host-only preflight is not presented as a successful runtime test.

Passing verifies package-manager coexistence and same-version replacement on one real Android OS image, **not** a higher-version update, user-facing installer flow, data transfer, physical phone compatibility, or live Windows/LAN/audio behavior. Neither test nor workflow promotes the preview or enables automatic updates.

References: [GitHub-hosted Linux hardware acceleration](https://github.blog/changelog/2024-04-02-github-actions-hardware-accelerated-android-virtualization-now-available/), [Android emulator CLI](https://developer.android.com/studio/run/emulator-commandline).
