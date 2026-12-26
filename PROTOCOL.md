# 听说看 LisTalkCam — Wire Protocol v3 (multi-PC + pairing, encrypted)

> Product renamed 声桥 AirBridge → 声音接力 SoundRelay (v2.2) → 听说 LisTalk
> (v2.3.0; GitHub repo renamed soundrelay → listalk at the same time).
> Wire-level identifiers deliberately RETAIN the legacy strings for
> compatibility with installed v2.1 endpoints: the `app` field value
> `"AirBridge"`, the BLE seed `"AirBridge-BLE-Service-v2"`, the mDNS type
> `_airbridge._udp`, and the canonical update URL host path (the repo name
> inside the update URL follows the repo rename; installed apps reach it
> through GitHub's rename redirect). Do not "fix" them to the new brand.

Single UDP channel, port **47731**, used for presence beacons, discovery,
control handshake, keepalive and audio. The identical protocol runs over
WiFi LAN, USB tethering and `adb forward udp:47731 udp:47731` — no separate
code paths. One phone keeps **one session per PC**; there is no limit in the
protocol on how many PCs are connected at once.

## Packet header (16 bytes, big-endian)

| Offset | Size | Field |
|---|---|---|
| 0 | 2 | magic `0x5041` ("PA") |
| 2 | 1 | packet type (see below) |
| 3 | 1 | flags: bits 0-1 codec, bits 2-4 sample-rate code, bits 5-7 reserved |
| 4 | 4 | sequence number (per direction **per session**) |
| 8 | 8 | timestamp, microseconds (ping/pong echo it) |

Codec codes: `0 = PCM16`, `1 = Opus (reserved for v2, not used in v1)`.
Sample-rate codes: `0 = 48000`, `1 = 24000`, `2 = 16000`.

## Packet types

| Type | Name | Payload |
|---|---|---|
| 0 | AUDIO | PCM16 LE mono, 10 ms frame: 960 B @48k, 480 B @24k, 320 B @16k |
| 1 | DISCOVER | JSON `{app, kind:"discover", name, deviceId}` broadcast (phone → all) |
| 2 | DISCOVER_RESP | JSON `{app, kind, name, os, deviceId, appVersion, protoVersion, ips?}` |
| 3 | HELLO | JSON `{name, deviceId, rate, codec, appVersion, protoVersion, proof?, qrProof?, pairCode?, speakerVolume?, caps?}` — `speakerVolume` (0.0..1.0) is this PC's per-device speaker gain as currently held on the phone; the PC initializes its 手机音量 slider from it; `caps` lists optional capabilities (see "Camera relay") |
| 4 | HELLO_ACK | JSON `{deviceId, name, os, rate, codec, appVersion, protoVersion, pair?, proof?, caps?}` |
| 5 | PING | empty; header timestamp echoed back |
| 6 | PONG | empty; header timestamp = the PING's |
| 7 | RATE_REQ | flags carry the proposed new rate code |
| 8 | RATE_ACK | flags carry the accepted rate code |
| 9 | BYE | empty, courtesy close |
| 10 | SET_VOLUME | JSON `{"speakerVolume":0.0..1.0}` (PC → phone): set the sending PC's per-device speaker gain on the phone — the same registry value the phone's device-card slider edits, applied at the same mix point |
| 11 | BEACON | JSON `{app, kind:"beacon", name, os, deviceId, appVersion, protoVersion, ips?}` — PC broadcasts every 1 s |
| 12 | VIDEO_CONFIG | JSON `{codec:"h264", width, height, fps, rotation, mirrored, lensFacing, csd}` (phone → PC): camera stream parameters; `csd` is base64 of the Annex-B SPS+PPS byte stream from the encoder. Sent 3× on every (re)start and on parameter change |
| 13 | VIDEO_DATA | Binary (phone → PC): 10-byte fragmentation subheader + H.264 access-unit chunk (see "Camera relay" below) |
| 14 | VIDEO_CTRL | JSON, both ways: PC → phone `{action:"start"/"stop", quality:"720p"/"1080p"}`; phone → PC `{action:"state", streaming:true/false, reason?}` |
| 16–19 | KX1, KX2, KX3, SEALED | See "Secure channel" |
| 15 | VIDEO_KEYFRAME_REQ | Empty (PC → phone): the decoder needs a fresh IDR; the phone rate-limits requests to ≥500 ms |

## Secure channel (protocol 3)

Only BEACON, DISCOVER, DISCOVER_RESP and the key exchange travel in the clear. Every other packet
of the table above is wrapped whole, header included, in SEALED; in the clear it is ignored.
Up to 3.1 (`protoVersion` 2) nothing was encrypted and the beacon's `tokenHash` was enough to get
in. There is no fallback to it.

In types 16–19 the header's sequence field carries `sid`, a random number the phone picks.

| Packet | Payload |
|---|---|
| KX1, phone → PC | `commit` (32), zeros up to 97 bytes |
| KX2, PC → phone | `nC` (32), `eC` (65) |
| KX3, phone → PC | `nP` (32), `eP` (65), then one complete SEALED packet (the HELLO) |
| SEALED | AES-256-GCM of the inner packet, 16-byte tag at the end |

- `eP`, `eC`: fresh P-256 keys, uncompressed; `nP`, `nC`: random.
  `commit = SHA-256("LisTalkCam commit" ‖ nP ‖ eP)`. The PC answers before it sees `eP` and drops
  a KX3 that does not fit the commitment, so nobody in between can search for keys that yield
  matching verify codes.
- `T = SHA-256("LisTalkCam channel 1" ‖ sid ‖ commit ‖ nC ‖ eC ‖ nP ‖ eP)`;
  `root = HMAC-SHA-256(T, ECDH x)`; each secret is `HMAC(root, label ‖ 0x01)` with the labels
  `phone to pc`, `pc to phone`, `pair key`, `verify code`.
- SEALED: the header's timestamp field is a counter from 1 per direction; IV = 4 zero bytes ‖
  counter; the 16-byte header is authenticated. A counter seen before, or 4096 behind, is dropped.
  A datagram grows by 32 bytes.
- `prove(key, side) = hex HMAC(key, "LisTalkCam " ‖ side ‖ " " ‖ T)` with side `phone` or `pc`.
  It holds for this one channel only.

## Identity & pairing

- Every endpoint has a persistent `deviceId`. Phone and PC share a key of their own: the channel's
  `pair key` (hex) from when they were paired. It is never sent. The PC also has a secret `token`,
  which appears only in its QR code. Pairings made up to 3.1 are dropped, since their shared token
  had been sent in the clear.
- HELLO on the PC, first match wins:
  1. `qrProof = prove(token, "phone")` is right → **pair**.
  2. `proof = prove(pair key, "phone")` is right for this `deviceId` → authenticated.
  3. `pairCode` equals the PC's 6-digit code (changes every 10 min, and after ten wrong ones), the
     user let this phone in on the PC, or no phone is paired and the PC started < 120 s ago → **pair**.
  4. Otherwise BYE with a `reason`, or silence for a wrong code.
- HELLO_ACK carries `proof = prove(pair key, "pc")`, or `prove(token, "pc")` after a scan; the phone
  drops a PC that cannot prove itself. With `pair: true` both ends show the verify code:
  `first 8 bytes of (verify code) mod 900000 + 100000`, worked out on each side.
- Unless the QR code was scanned, **both** users confirm the code. Before that neither side stores
  the key, plays or sends sound, or opens a camera; the PC hangs up after 120 s.
- QR code content (PC → phone, out of band):
  `{"app":"AirBridge","v":1,"deviceId","name","os","ip","port","token","ips"?}`.
- `ips` (beacon, DISCOVER_RESP, QR; optional): every IPv4 address the PC may be
  reached at, likeliest first, at most 6 — LAN, VPN, mesh. The phone remembers
  them and, while the PC is not heard, asks each with a unicast DISCOVER; the
  address that answers is used. While a VPN is up the phone keeps its Wi-Fi
  socket and opens a second one inside the VPN; the more precise route wins.
- Pairing by code: the phone opens a channel to every PC it knows an address of (broadcast answers,
  sweep, stored addresses) and sends the code inside; only the PC it belongs to answers.

## Presence & auto-activation

- The PC broadcasts BEACON every 1 s. The phone's foreground service listens
  continuously: a beacon from a **paired** PC whose per-device auto-connect
  switch is ON triggers HELLO + streaming with no user action (1–3 s).
- A PC is "online" when its beacon was heard within 3 s. Link death is
  declared after 5 s without packets; reconnect is automatic. Auto-connect
  failures use a fuse: 3 failed 10-second episodes pause auto-retry until
  the PC has been absent >10 s or the user taps the card.
- Unpaired PCs appear as "new devices"; pairing is §above.

## Audio behaviour

- **Fan-out:** each captured mic frame is sent to every connected session
  whose per-device mic-send switch (and the global mic switch) is on, with
  per-session sequence numbers.
- **Mixing:** for each 10 ms tick the phone pops one frame from every
  connected session whose speaker-receive switch is on, multiplies by that
  device's volume (mute = 0), sums, and hard-clamps to int16
  (clipping protection), then plays the mix.
- **Rate adaptation is global:** the shared capture pipeline runs at one
  rate; the worst connected link governs. Loss > 5 % or jitter > 15 ms on
  any session steps 48k → 24k → 16k (RATE_REQ to all sessions); ~30 s of
  clean audio on all sessions steps back up.
- **Jitter buffer per session:** target depth adapts 20–60 ms from that
  session's measured jitter (`clamp(2.5 × jitter, 20, 60)`); missing frames
  are concealed with silence and counted as loss.
- Keepalive: PING/PONG every 1 s per session; RTT is shown per device and
  the worst value drives the overview badge.

## Camera relay (wave 4 ADDITION — plan work-v2/android-interaction-and-camera-plan.md §B)

Video is an optional per-session capability of the same channel — same
port, same 16-byte header, same session/auth model. It is negotiated by
**capability, never by protocol version**: HELLO and HELLO_ACK each
carry `"caps":["video1"]`; video flows only when both ends advertised
it. `protoVersion` is not raised for it — an old endpoint simply never advertises
the capability and never sees a camera entry point, instead of being
flagged version-mismatched over an optional feature. Unknown JSON
fields are ignored by both ends' existing parsers, so the field is
safe to send to old endpoints.

- The phone captures with camera2 and encodes H.264 (MediaCodec):
  720p30 @ 3 Mbps default, 1080p30 @ 8 Mbps on request
  (`VIDEO_CTRL.quality`). No rotation/mirroring is baked in on the
  phone; `VIDEO_CONFIG.rotation` / `mirrored` / `lensFacing` describe
  the raw frames and the PC applies the transform.
- `VIDEO_DATA` payload = 10-byte subheader + access-unit chunk:

  | Offset | Size | Field |
  |---|---|---|
  | 0 | 4 | frameId (per stream, starts at 0, +1 per frame) |
  | 4 | 2 | fragIndex (0-based) |
  | 6 | 2 | fragCount |
  | 8 | 1 | flags: bit0 = keyframe, bit1 = last fragment of the frame |
  | 9 | 1 | codec (0 = H.264; the header's audio codec bits are unused for video types) |

- A whole datagram (header included) is ≤ **1200 bytes**, so a fragment
  carries at most 1200 − 16 − 10 = **1174 bytes** of access unit. This
  stays clear of path-MTU fragmentation and far inside the existing
  4096-byte receive buffer. All fragments of a frame carry the frame's
  capture timestamp (`Protocol.nowUs()` domain) in the header.
- Reassembly (PC): collect per frameId; emit access units strictly in
  frameId order; a frame incomplete after **200 ms** — or missing
  entirely while later frames complete — is dropped whole and the PC
  sends `VIDEO_KEYFRAME_REQ`. SPS/PPS are trusted only from
  `VIDEO_CONFIG.csd`, never guessed from the stream.
- Threading is a hard rule on both ends: receive loops only copy video
  bytes into a queue (no reassembly/decode on the receive thread), and
  the video send path is a separate thread + bounded queue that drops
  video frames under pressure — **audio is never blocked by video**.

## Designed next layer: BLE presence (not in v1)

BLE is specified here as the *next* sensing layer, deliberately **not**
implemented in v1: PC-side BLE advertising is not portable across
Windows/Linux stacks, and phone-side background BLE wake is heavily
restricted. The designed flow: PC advertises the product BLE service UUID with
its deviceId; the phone, on BLE sighting of a paired
deviceId, wakes the LAN presence listener and fast-tracks HELLO once the PC
is also heard on WiFi/USB. v1's sensing stack is LAN beacon + pairing
registry + history-IP reconnect + QR/code pairing, which covers the
same-room scenarios BLE would, at zero extra hardware cost.

## Online update (v2 ADDITION — spec change flagged in work-v2/android-report.md)

- Canonical manifest address (default, editable in the app's Settings and
  persisted; the user may later move it to their own server):
  `https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update.json`
- Manifest shape:
  `{"android": {"version": "2.1.0", "url": "<apk url>", "sha256": "<hex sha256 of the apk>", "notes": "更新说明"}}`
  (a matching `windows` object is used by the PC apps; the Android app
  reads only `android`.)
- Unified versioning: one release carries ONE version on both ends
  (`protoVersion: 3` since 3.2.0). HELLO carries
  `appVersion` + `protoVersion`; HELLO_ACK, BEACON and DISCOVER_RESP
  carry the same two fields back. If `protoVersion != 3` or the
  major.minor of `appVersion` differs, the phone flags the session
  `versionMismatch` and shows "版本不一致：电脑端为 vX，本机为
  v2.0.0，请先更新电脑端" with a jump to the update check — a version
  mismatch must never fail silently. The update manifest also carries a
  `windows` entry; the phone surfaces "电脑端最新版 vX" next to its own
  version so partner state is visible before pairing.
- Client behaviour (Android `UpdateChecker`): check on launch and from the
  检查更新 button; if `version` is newer than the app's `APP_VERSION`
  (semver-numeric compare), show `notes`, download the APK to cache,
  **verify SHA-256 and abort on mismatch**, then hand the file to the
  system installer via `REQUEST_INSTALL_PACKAGES` + a `content://` URI
  from the app's own minimal provider (no AndroidX FileProvider).
- The same canonical address string must appear verbatim in the Android
  source, the Windows (C#) source, and this document;
  `tools/check_protocol_consistency.py` fails on drift.

## Discovery constants (v2 ADDITION — flagged in work-v2/android-report.md)

- mDNS service type: `_airbridge._udp` (Android browses via `NsdManager`;
  PCs advertise the same type).
- BLE service UUID (proximity presence only; audio stays on WiFi):
  `9072f6d1-ec44-0c52-ad20-dc70f9bc5a38` — derived deterministically as
  the first 128 bits of SHA-256("AirBridge-BLE-Service-v2") formatted as
  a UUID. PC advertisements may carry the PC `deviceId` as UTF-8 service
  data under this UUID.
