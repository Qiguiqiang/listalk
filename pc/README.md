# Reference peer in Python

The PC end of the [protocol](../PROTOCOL.md) in one Python file. The tests run it against the phone's code, and on Linux it can be used as a plain microphone and speaker bridge. It has no virtual camera and is not part of a release; on Windows use the app.

```bash
bash pc/setup_linux_virtual.sh   # optional: a virtual microphone and speaker for other apps
bash pc/start_linux.sh --gui     # without --gui it stays in the terminal
```

Needs Python 3, PortAudio, and PulseAudio or PipeWire with `pipewire-pulse`. `--list-devices` shows the audio devices. The interface is in Chinese.

The configuration file holds the keys of paired phones: do not share it, or a picture of the QR code.

Tests, without any audio device:

```bash
python3 pc/test_protocol.py            # needs cryptography
python3 pc/test_protocol_product.py    # needs NumPy as well; with KOTLINC set it talks to the phone's code
```
