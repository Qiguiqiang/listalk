# LisTalkCam wire protocol 3

One UDP port, **47731**, carries presence, discovery, the handshake, sound and picture. It is the same over Wi-Fi, USB tethering, a VPN or `adb forward`. A phone keeps one session per PC and may have any number of them. A PC keeps one per phone, up to four at a time; the next one is told to go on `asking` until there is a place.

`tools/check_protocol.py` compares the numbers below with the phone (`Protocol.kt`), the PC (`Protocol.cs`) and the Python reference peer.

**Names that stay.** The values below date from earlier names of the project. Changing them would only stop versions from finding each other: `app` is `"PhoneAudioBridge"` in packets and `"AirBridge"` in the QR code and in mDNS, and the mDNS type is `_airbridge._udp`.

## Header

16 bytes, big-endian.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 2 | magic `0x5041` |
| 2 | 1 | packet type |
| 3 | 1 | flags: bits 0–1 codec, bits 2–4 sample rate |
| 4 | 4 | sequence number, per direction and session |
| 8 | 8 | timestamp in microseconds |

Codec: `0` PCM16, `1` reserved for Opus and not used. Sample rate: `0` 48000, `1` 24000, `2` 16000.

## Packets

| Type | Name | Payload |
| --- | --- | --- |
| 0 | AUDIO | PCM16 little-endian, mono, 10 ms: 960, 480 or 320 bytes |
| 1 | DISCOVER | JSON `{app, kind: "discover", name, deviceId}`, phone to all or to one address |
| 2 | DISCOVER_RESP | JSON `{app, kind, name, os, deviceId, appVersion, protoVersion, ips?}` |
| 3 | HELLO | JSON `{name, deviceId, rate, codec, appVersion, protoVersion, proof?, qrProof?, pairCode?, compare?, speakerVolume?, caps?}` |
| 4 | HELLO_ACK | JSON `{deviceId, name, os, rate, codec, appVersion, protoVersion, pair?, proof?, caps?}` |
| 5 | PING | once a second: empty, or JSON `{mic?, speaker?}`, see [Sound](#sound) |
| 6 | PONG | empty, timestamp of the PING |
| 7 | RATE_REQ | the proposed sample rate, in the flags |
| 8 | RATE_ACK | the accepted sample rate, in the flags |
| 9 | BYE | JSON `{reason, compare?}`, or empty |
| 10 | SET_VOLUME | JSON `{speakerVolume}`, 0.0 to 1.0, PC to phone: how loud this PC is on the phone. HELLO reports the current value |
| 11 | BEACON | JSON `{app, kind: "beacon", name, os, deviceId, appVersion, protoVersion, ips?}`, PC to all, once a second |
| 12 | VIDEO_CONFIG | JSON, phone to PC, see [Camera](#camera) |
| 13 | VIDEO_DATA | binary, phone to PC, see [Camera](#camera) |
| 14 | VIDEO_CTRL | JSON, both ways, see [Camera](#camera) |
| 15 | VIDEO_KEYFRAME_REQ | not used |
| 16 | KX1 | see [Secure channel](#secure-channel) |
| 17 | KX2 | see [Secure channel](#secure-channel) |
| 18 | KX3 | see [Secure channel](#secure-channel) |
| 19 | SEALED | see [Secure channel](#secure-channel) |

Unknown JSON fields are ignored.

## Secure channel

Only BEACON, DISCOVER, DISCOVER_RESP and the key exchange travel in the clear. Every other packet is wrapped whole, header included, in SEALED; in the clear it is ignored. Protocol 2 (up to 3.1) had no encryption, and there is no fallback to it.

In types 16–19 the header's sequence field carries `sid`, a random number the phone picks.

| Packet | Payload |
| --- | --- |
| KX1, phone → PC | `commit` (32), zeros up to 97 bytes |
| KX2, PC → phone | `nC` (32), `eC` (65) |
| KX3, phone → PC | `nP` (32), `eP` (65), then one complete SEALED packet (the HELLO) |
| SEALED | AES-256-GCM of the inner packet, 16-byte tag at the end |

- `eP`, `eC`: fresh P-256 keys, uncompressed; `nP`, `nC`: random. `commit = SHA-256("LisTalkCam commit" ‖ nP ‖ eP)`. The PC answers before it sees `eP` and drops a KX3 that does not fit the commitment, so nobody in between can search for keys that yield matching verify codes.
- `T = SHA-256("LisTalkCam channel 1" ‖ sid ‖ commit ‖ nC ‖ eC ‖ nP ‖ eP)`; `root = HMAC-SHA-256(T, ECDH x)`. Each secret is `HMAC(root, label ‖ 0x01)` with the labels `phone to pc`, `pc to phone`, `pair key`, `verify code`.
- SEALED: the header's timestamp field is a counter from 1 per direction. IV = 4 zero bytes ‖ counter; the 16-byte header is authenticated. A counter seen before, or 4096 behind, is dropped. A datagram grows by 32 bytes.
- `prove(key, side) = hex HMAC(key, "LisTalkCam " ‖ side ‖ " " ‖ T)` with side `phone` or `pc`. It holds for this one channel only.

## Identity and pairing

Every end has a lasting `deviceId`. A phone and a PC share a key of their own: the channel's `pair key` (hex) from when they were paired. It is never sent. The PC also has a secret `token`, which appears only in its QR code. Pairings from before 3.2 are dropped, because their shared token had been sent in the clear.

What a HELLO leads to on the PC; the first match wins:

1. `qrProof = prove(token, "phone")` is right: **pair**.
2. `proof = prove(pair key, "phone")` is right for this `deviceId`: authenticated.
3. `pairCode` is there and does not equal the PC's 6-digit code (which changes every 10 minutes, and after ten wrong ones): silence.
4. `compare` is there: **pair** once both users have compared the codes.
5. `pairCode` was right, or the user let this phone in on the PC, or no phone is paired and the PC started less than 120 s ago: **pair**.
6. Otherwise BYE with a `reason`.

HELLO_ACK carries `proof = prove(pair key, "pc")`, or `prove(token, "pc")` after a scan; the phone drops a PC that cannot prove itself. `pair: true` tells it to keep the key.

**Comparing the codes.** Unless the QR code was scanned, **both** users confirm that both screens show the same verify code, `first 8 bytes of (verify code) mod 900000 + 100000`, worked out on each side. `compare` in a HELLO says whether the phone's user has confirmed the code of this very channel. Until the PC's user has done so as well, the PC answers BYE `{reason: "asking", compare: true}`, and both ends show the code. The phone repeats its HELLO every 2 s meanwhile. A new channel has a new code, and nothing is confirmed there. Until both have agreed the phone is not connected: no key is stored, no sound or picture is sent.

Up to 3.2.0 the codes were compared after the connection was made. For such a phone, whose HELLO has no `compare`, and for such a PC, which sends `pair: true` before the code was confirmed, that still works: they are connected, but until the user here has confirmed the code this end stores no key, plays and sends no sound and opens no camera. The PC hangs up after 120 s.

The QR code contains `{"app":"AirBridge","v":1,"deviceId","name","os","ip","port","token","ips"?}`.

Pairing by code: the phone opens a channel to every PC it knows an address of and sends the code inside. Only the PC it belongs to answers.

## Discovery

- **Beacon.** Counts as online for 3 s. A beacon from a paired PC with auto-connect on starts a session without a tap. Three failed attempts of 10 s pause that until the PC has been away for more than 10 s, or the user taps the card.
- **mDNS.** PCs advertise `_airbridge._udp`. Phones look for it and advertise nothing.
- **Addresses.** `ips` in BEACON, DISCOVER_RESP and the QR code lists up to six IPv4 addresses of the PC, likeliest first: LAN, VPN, mesh. The phone remembers them and, while it does not hear the PC, asks each with a DISCOVER. It uses the address that answers.
- **VPN.** While one is up the phone keeps its Wi-Fi socket and opens a second one inside the VPN. The more precise route wins, and where both fit equally, both are tried until one answers. The phone asks every address of the networks the VPN has routes to, and of the one its DNS server is in. If the routes are too wide for that, it pings the usual addresses of home routers and asks in the networks where one answers. The PC answers from the address it was asked at.
- **Other subnets.** The phone and the PC also ask every address of subnets the user entered, and of those where the other end was seen before.
- **Only heard when asked.** Behind a VPN or another router no beacon arrives. The phone asks a PC that has answered again after 2 s, so that it stays on the list.

## Sound

- The phone sends each microphone frame to every session that wants it, with a sequence number per session. It plays the sum of all PCs, each at its own volume, clamped to 16 bits.
- The sample rate is the same for all sessions and follows the worst link: above 5 % loss or 15 ms jitter it steps down, after about 30 s without trouble it steps up again.
- Each session has a jitter buffer of 20 to 60 ms (2.5 × jitter). Missing frames are silent and count as lost.
- PING says why an end takes no part in a channel, so that the other end can show it instead of moving a level meter for sound nobody hears. `mic`: `off`, `call`, `taken` by another app (phone), `off`, `paused`, `no_device` (PC). `speaker`: `off`, `muted`, `paused` by another app (phone), `off`, `paused`, `loop`, `no_device` (PC). A channel that works is left out.
- After 5 s without a packet the session is over. Reconnecting is automatic.

## Camera

Optional, and agreed on by capability rather than by version: both ends list `camera-consent-jpeg1` in `caps`. A PC that also lists `camera-offer1` lets sharing start on the phone, and one that lists `camera-got1` says which pictures have arrived.

The camera opens only after a tap on the phone. VIDEO_CTRL carries `{action, request, …}`, where `request` is 32 hex digits the PC picks for this one time. Every phone can share its camera at the same time as the others.

| Action | From | Meaning |
| --- | --- | --- |
| `request` | PC | May I have the camera? Repeated every 2 s; without a repeat for 8 s the phone closes the camera. The phone asks its user, and the PC gives up after 60 s. `camera` is the name other apps on that PC know it by; it is left out for the first one, `LisTalkCam` |
| `offer` | phone | The user chose this PC. No `request` field. Repeated every 0.5 s for up to 6 s; the PC answers with `request`, which then needs no second tap |
| `state` | phone | `streaming`: true, or false with a `reason`: `awaiting_phone_approval`, `declined`, `no_permission`, `left_app`, `moved`, `camera_in_use`, `no_camera`, `camera_error` |
| `stop` | PC | The PC no longer needs the camera |
| `got` | PC | After each picture: `picture`, the last one it is done with; `lost`, how many it had to give up during this request; `tookMs`, the time between the first and the last part of the newest complete one |

VIDEO_CONFIG is sent three times before the first picture, and again when the phone is turned or the size changes: `{request, streamId, codec: "mjpeg", width, height, fps, rotation, mirrored, lensFacing}`. Up to 1280 × 960. Pictures are sent as the sensor sees them; the PC turns them by `rotation`.

VIDEO_DATA carries a part of one JPEG of at most 250 000 bytes: `request` as 32 ASCII bytes, a 10-byte header, then data. The packet, header included, is at most 1200 bytes before it is sealed.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | picture number, from 0 |
| 4 | 2 | part number, from 0 |
| 6 | 2 | number of parts |
| 8 | 1 | flags: bit 0 set, bit 1 on the last part |
| 9 | 1 | codec, `1` JPEG |

The PC shows a picture as soon as it is complete. That gives up older ones that are not, and so do 200 ms.

Sound goes first: pictures have their own queue and thread on both ends, and the phone sends no more of them than the network carries. `tookMs` tells how fast the way is. Pictures are made so large that they fill little more than half of it, with half the width and height when little fits, and the next one waits while an answer is overdue (`VideoPace.kt`).

## Versions and updates

One release carries one version for both ends. They work together when the first two numbers of `appVersion` and the `protoVersion` agree; otherwise both say which end is older.

Both ends read `https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update-v3.json`, or, when that is busy or cannot be reached, the same file at `https://api.github.com/repos/Qiguiqiang/listalk/contents/update-v3.json`:

```json
{ "version": "x.y.z", "androidSha256": "…", "windowsSha256": "…", "notes": { "zh": "…", "en": "…" } }
```

Addresses are not taken from the file: the phone downloads `releases/download/vX.Y.Z/LisTalkCam-X.Y.Z-Android.apk`, compares the SHA-256, the app ID and the signer, and hands it to Android's installer. The PC downloads `LisTalkCam-X.Y.Z-Windows-Setup.exe` from the same place, compares the SHA-256 and starts it. Without `windowsSha256` it opens the release page.

The other fields in it are for 3.0 and 3.1. Those expect an address of an earlier form, so they cannot download newer versions, but they do show the notes under `androidV3`, which say what to do. Versions 2.x read `update.json`.
