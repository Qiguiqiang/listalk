# Python reference peer: diagnostics and capture

Run `python3 pc/phone_audio_pc.py --help` from the repository root. This is not the Windows native client.

* For normal audio use, start without camera options. No camera stream is advertised for recording and no video file is written.
* For a controlled camera interoperability test, pass `--record-video-dir DIR` with an existing, private directory. This enables the experimental H.264 capture **receiver**. Programmatic callers may use `Bridge.start_video()` after both peers have negotiated video; there is no camera UI or virtual webcam in this reference peer. A distinct raw H.264 file is saved for each received stream/configuration. These are **not** MP4s; rotation, mirroring and frame timestamps are not encoded in the container. Record only with the participants’ permission.
* Pairing codes and pairing QR are shown on the local interactive terminal/GUI, not when normal console output is redirected to a file. Do not share QR screenshots or the JSON configuration file; it contains credentials. Local configuration is written by atomic replacement; a damaged existing file is not reset automatically.
* The Android client uses UDP 47731. A custom Python port is only useful with a counterpart configured for the same port.
* To check the software path without physical audio devices: `python3 pc/test_protocol.py` and `python3 pc/test_protocol_product.py` (both need `cryptography`; the second also NumPy for the playout fixture). Set `KOTLINC` to a Kotlin compiler for the optional Kotlin/JVM-to-Python real-loopback interoperability test.
