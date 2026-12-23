# Android 3.0.0 → unpublished 3.0.1 upgrade check (isolated API 34)

This workflow is for the `qa/android-v3-emulator` branch only. A push there starts the job; registering it on the default branch would additionally allow manual dispatch. No signing environment, private key, publication or feed edit is involved. The job uses the official SDK emulator and Google AOSP API 34 x86_64 image on a fresh GitHub-hosted Ubuntu runner with KVM. No account, physical phone, camera, microphone or real PC is used.

It verifies published v2.3.2, the published signed 3.0.0 (300), and a qualification-only 3.0.1 (301) candidate from signing run `51375683222`, artifact `17679523435`. All three APKs are checked against pinned file hashes, package metadata and signing certificates. The cloud artifact has limited retention. If unavailable, the job must fail; do not substitute the public APK for the third file.

1. Install and launch v2.3.2. Grant only notification permission as a harmless OS-owned state marker; force-stop the old app.
2. Install and launch public v3. Confirm both actual Android registrations, distinct UIDs/data directories/provider authorities, and that the new install did not inherit the old app's notification grant. The test never opens the data directories.
3. On v3 set its separate notification marker. Replace it with the unpublished same-signer 3.0.1 candidate via `adb install -r`. Check the SHA of Android's installed `base.apk` **actually changed to the cloud candidate**, and PackageManager reports versionCode **300 → 301**, while v3's UID, initial install time, authority and notification state persist; last update time advances. Confirm v2.3.2's installed bytes, identity, timestamps and grant have not changed. Launch v3, stop it, and launch the original once more.
4. An `evidence/install-smoke.json` report is written **only on success**. If setup or boot fails, the run stays red; host-only preflight is not presented as a successful runtime test.

Passing verifies package-manager coexistence and increasing-version replacement on one real Android OS image. The earlier [same-version replacement check](https://github.com/Qiguiqiang/listalk/actions/runs/51373743303) remains separate. Neither test proves a live feed offer, user-facing installer flow, preservation of pairing data, physical phone compatibility, or Windows/LAN/audio behavior. Nothing publishes the 3.0.1 candidate or modifies the real update feed.

References: [GitHub-hosted Linux hardware acceleration](https://github.blog/changelog/2024-04-02-github-actions-hardware-accelerated-android-virtualization-now-available/), [Android emulator CLI](https://developer.android.com/studio/run/emulator-commandline).
