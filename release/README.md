# Publishing a version

One version is one release for both ends: tag `vX.Y.Z`, title `LisTalkCam X.Y.Z`, and in it

| File | From |
| --- | --- |
| `LisTalkCam-X.Y.Z-Android.apk` | workflow *Sign the Android package* |
| `LisTalkCam-X.Y.Z-Windows-Setup.exe` | workflow *Build and test* |
| `SHA256SUMS.txt` | both |

**Numbers.** Fixes raise Z. New features, and anything that needs both ends updated, raise Y. X stays unless pairing, app ID or signing key can no longer be carried over. The number is written once, in [`VERSION`](../VERSION); the phone and the PC only work together when X.Y agree.

1. Set `VERSION`, push the commit to `main` and to `release/android-v3`, and wait for both workflows.
2. Download the unsigned APK of *Sign the Android package*, check it, and start the same workflow again on `release/android-v3` with `sign`, the run ID and the SHA-256 of that APK. The key exists only there.
3. Create the release with the three files. The notes have an English and a Chinese section.
4. Download the files from the release and compare the SHA-256.
5. Last, put version, both SHA-256 and notes into [`update-v3.json`](../update-v3.json) on `main`, and the same version and the SHA-256 of the APK into the part for 3.0 and 3.1 below them (its notes say that these have to be updated by hand once). `tools/test_update_feed.sh` checks the file. From then on the apps offer the new version, download these files and check them against the SHA-256. Without `windowsSha256` the PC only opens the download page.

[`update.json`](../update.json) belongs to 2.x, which has another app ID and signing key. It stays as it is, and so do the tags and files of old releases.
