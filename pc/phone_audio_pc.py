#!/usr/bin/env python3
"""
Phone Audio Bridge — PC side (Windows + Linux, single file).

Phone mic -> PC (played into a virtual cable so WeChat/Zoom/OBS/games can use
the phone as their microphone) and PC sound -> phone speaker, over UDP/47731.
Protocol: see ../PROTOCOL.md — 16-byte header + PCM16 10 ms frames, adaptive
sample rate (48k -> 24k -> 16k), adaptive jitter buffer (20-60 ms),
auto-discovery, auto-reconnect, live RTT/loss/jitter stats.

Usage:
    python phone_audio_pc.py                 # auto-detect devices, run
    python phone_audio_pc.py --list-devices  # show audio devices
    python phone_audio_pc.py --output-device 12 --input-device 9
    python phone_audio_pc.py --save-config   # persist chosen devices

Requires: pip install sounddevice numpy  (PortAudio; on Linux: apt install
libportaudio2). On Windows install VB-CABLE (free, vb-audio.com) so other
apps can pick the phone up as a microphone; on Linux run
./setup_linux_virtual.sh once to create PipeWire/PulseAudio virtual devices.
"""

import argparse
import base64
import binascii
import hashlib
import json
import os
import platform
import secrets
import socket
import struct
import sys
import tempfile
import threading
import time

from secure_channel import SecureChannel, TYPE_KX1, TYPE_KX3, TYPE_SEALED

# --------------------------------------------------------------------------
# Protocol (mirrors the Android app's Protocol.kt — keep in sync!)
# --------------------------------------------------------------------------

PORT = 47731
MAGIC = 0x5041
HEADER = struct.Struct("!HBBIQ")  # magic, type, flags, seq, timestamp_us
assert HEADER.size == 16

TYPE_AUDIO = 0
TYPE_DISCOVER = 1
TYPE_DISCOVER_RESP = 2
TYPE_HELLO = 3
TYPE_HELLO_ACK = 4
TYPE_PING = 5
TYPE_PONG = 6
TYPE_RATE_REQ = 7
TYPE_RATE_ACK = 8
TYPE_BYE = 9
TYPE_SET_VOLUME = 10  # PC -> phone: JSON {"speakerVolume":0.0..1.0} per-device speaker gain
TYPE_BEACON = 11  # PC presence beacon, 1/s broadcast: {name, os, deviceId}
# Camera relay (wave 4, plan §B.2): negotiated via HELLO/HELLO_ACK
# "caps":["video1"] — PROTO_VERSION stays 2.
TYPE_VIDEO_CONFIG = 12  # phone -> PC: JSON {codec,width,height,fps,rotation,mirrored,lensFacing,csd}
TYPE_VIDEO_DATA = 13    # phone -> PC: 10-byte frag subheader + H.264 AU chunk
TYPE_VIDEO_CTRL = 14    # both ways: JSON {action:"start"/"stop"/"state", ...}
TYPE_VIDEO_KEYFRAME_REQ = 15  # PC -> phone: empty, request an IDR (>=500 ms apart)
CAP_VIDEO1 = "video1"

CODEC_PCM16 = 0
CODEC_OPUS_RESERVED = 1  # v2 only

RATE_48K = 0
RATE_24K = 1
RATE_16K = 2
RATE_HZ = {RATE_48K: 48000, RATE_24K: 24000, RATE_16K: 16000}
HZ_RATE = {v: k for k, v in RATE_HZ.items()}


def make_flags(codec=CODEC_PCM16, rate_code=RATE_48K):
    return (codec & 0x03) | ((rate_code & 0x07) << 2)


def pack_packet(ptype, seq=0, timestamp_us=0, payload=b"", codec=CODEC_PCM16, rate_code=RATE_48K):
    return HEADER.pack(MAGIC, ptype, make_flags(codec, rate_code), seq, timestamp_us) + payload


def unpack_packet(data):
    """Return (header_dict, payload) or None if not one of our packets."""
    if len(data) < HEADER.size:
        return None
    magic, ptype, flags, seq, ts = HEADER.unpack_from(data, 0)
    if magic != MAGIC:
        return None
    header = {
        "type": ptype,
        "flags": flags,
        "codec": flags & 0x03,
        "rate_code": (flags >> 2) & 0x07,
        "seq": seq,
        "timestamp_us": ts,
    }
    return header, data[HEADER.size:]


def now_us():
    return time.monotonic_ns() // 1000


# --------------------------------------------------------------------------
# Identity / pairing (mirrors the Android registry concept)
# --------------------------------------------------------------------------

def decide_hello_auth(phone_id, proven, scanned, code_fits, any_paired, tofu_open):
    """
    Pure pairing/auth policy for an incoming HELLO:
      "auth"    it holds the key this PC knows it by
      "pair"    new pairing granted (QR secret / pair code / first-use window)
      "reject"
    """
    if not phone_id:
        return "reject"
    if scanned:
        return "pair"
    if proven:
        return "auth"
    return "pair" if code_fits or (tofu_open and not any_paired) else "reject"


def local_ip():
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("8.8.8.8", 80))
            return s.getsockname()[0]
    except OSError:
        try:
            return socket.gethostbyname(socket.gethostname())
        except OSError:
            return "127.0.0.1"


def pairing_payload(device_id, name, os_name, ip, port, token):
    """Exact string encoded into the pairing QR code (phone validates app/deviceId/token)."""
    return json.dumps({
        "app": "AirBridge", "v": 1, "deviceId": device_id, "name": name,
        "os": os_name, "ip": ip, "port": port, "token": token,
    })


def ensure_identity(cfg):
    """Create/persist this PC's deviceId + pairing token + phone registry."""
    changed = False
    if not cfg.get("device_id"):
        cfg["device_id"] = secrets.token_hex(6)
        changed = True
    if not cfg.get("token"):
        cfg["token"] = secrets.token_hex(16)
        changed = True
    if "paired_phones" not in cfg:
        cfg["paired_phones"] = {}
        changed = True
    if cfg.get("key_version", 0) < 2:
        # Up to 3.1 all phones shared one secret, sent in the clear while pairing.
        cfg.update(token=secrets.token_hex(16), paired_phones={}, key_version=2)
        changed = True
    return changed


def ensure_pair_code(cfg):
    """6-digit pairing code, rotated every 10 minutes (UI_SPEC_MULTIDEVICE §4.4)."""
    now = time.time()
    if not cfg.get("pair_code") or now > float(cfg.get("pair_code_expires", 0)):
        cfg["pair_code"] = f"{secrets.randbelow(900000) + 100000:06d}"
        cfg["pair_code_expires"] = now + 600
        return True
    return False


def frame_samples(rate_code):
    return RATE_HZ[rate_code] // 100  # 10 ms


def frame_bytes(rate_code):
    return frame_samples(rate_code) * 2  # PCM16 mono


def decide_rate(current_code, loss_pct, jitter_ms, good_windows):
    """
    Pure adaptation policy (mirrored on Android). Returns
    (action, new_code, good_windows) with action in {"down", "up", "none"}.
    """
    if (loss_pct > 5.0 or jitter_ms > 15.0) and current_code < RATE_16K:
        return "down", current_code + 1, 0
    if loss_pct < 1.0 and jitter_ms < 5.0 and current_code > RATE_48K:
        good_windows += 1
        if good_windows >= 15:  # ~30 s of clean link before stepping back up
            return "up", current_code - 1, 0
        return "none", current_code, good_windows
    return "none", current_code, 0


# --------------------------------------------------------------------------
# Jitter buffer (adaptive 20-60 ms target depth)
# --------------------------------------------------------------------------

class JitterBuffer:
    def __init__(self):
        self._buf = {}
        self._next_seq = None
        self._primed = False
        self.target_ms = 30
        self.underruns = 0
        self._lock = threading.Lock()

    def reset(self):
        with self._lock:
            self._buf.clear()
            self._next_seq = None
            self._primed = False

    def push(self, seq, payload):
        with self._lock:
            if self._next_seq is not None and seq < self._next_seq - 200:
                self._next_seq = None
                self._primed = False
                self._buf.clear()
            # Before priming, accept earlier frames that arrived out of order.
            if self._next_seq is None or seq >= self._next_seq:
                self._buf[seq] = payload
                while len(self._buf) > 20:  # cap ~200 ms
                    oldest = min(self._buf)
                    del self._buf[oldest]
                    self._next_seq = min(self._buf) if self._buf else oldest + 1

    def pop(self):
        """Next frame in sequence order, or None (not primed / concealed loss)."""
        with self._lock:
            if not self._primed:
                target_frames = max(2, min(6, self.target_ms // 10))
                if len(self._buf) >= target_frames:
                    self._next_seq = min(self._buf)
                    self._primed = True
                else:
                    return None
            if not self._buf:
                # A muted/paused sender may resume at the next contiguous
                # sequence. Do not run ahead while the receive queue is empty.
                self._primed = False
                self.underruns += 1
                return None
            payload = self._buf.pop(self._next_seq, None)
            self._next_seq += 1
            if payload is None:
                self.underruns += 1
            return payload

    def __len__(self):
        with self._lock:
            return len(self._buf)


# --------------------------------------------------------------------------
# Link statistics
# --------------------------------------------------------------------------

class LinkStats:
    def __init__(self):
        self.rx = 0
        self.tx = 0
        self.lost = 0
        self.rtt_ms = -1.0
        self.jitter_ms = 0.0
        self.loss_pct = 0.0
        self.level_in = 0.0   # PC capture level (PC sound -> phone)
        self.level_out = 0.0  # phone mic level (played to output device)
        self._last_seq = -1
        self._prev_transit = None
        self._jitter_us = 0.0
        self._win_rx = 0
        self._win_lost = 0
        self._win_start = time.monotonic()

    def on_audio_rx(self, seq, sender_ts_us):
        if self._last_seq >= 0:
            gap = seq - self._last_seq
            if gap > 1:
                self.lost += gap - 1
                self._win_lost += gap - 1
        if self._last_seq < 0 or seq > self._last_seq:
            self._last_seq = seq
        transit = now_us() - sender_ts_us
        if self._prev_transit is not None:
            d = abs(transit - self._prev_transit)
            self._jitter_us += (d - self._jitter_us) / 16.0
        self._prev_transit = transit
        self.rx += 1
        self._win_rx += 1
        self.jitter_ms = self._jitter_us / 1000.0

    def on_pong(self, sent_ts_us):
        rtt = (now_us() - sent_ts_us) / 1000.0
        if 0.0 <= rtt <= 5000.0:
            self.rtt_ms = rtt if self.rtt_ms < 0 else self.rtt_ms * 0.7 + rtt * 0.3

    def roll_window(self):
        """Call ~every 2 s. Returns True if a fresh loss figure is available."""
        now = time.monotonic()
        if now - self._win_start >= 2.0:
            total = self._win_rx + self._win_lost
            self.loss_pct = (self._win_lost * 100.0 / total) if total else 0.0
            self._win_rx = 0
            self._win_lost = 0
            self._win_start = now
            return True
        return False

    def reset_sequence(self):
        self._last_seq = -1
        self._prev_transit = None


# --------------------------------------------------------------------------
# Audio device auto-detection (virtual cables preferred)
# --------------------------------------------------------------------------

def output_device_score(name):
    """Output device = where phone-mic audio is played. Best: VB-CABLE input
    (its recording side then appears as a microphone to other apps)."""
    n = name.lower()
    score = 0
    if "cable input" in n:
        score = max(score, 100)
    if "blackhole" in n:
        score = max(score, 95)
    if "vb-audio" in n or "vb-cable" in n or "cable" in n:
        score = max(score, 85)
    if "voicemeeter" in n:
        score = max(score, 80)
    if "phoneaudiobridge-speaker" in n or "phonespeaker" in n:
        return 0  # apps play here; never feed phone mic back into it
    if "phoneaudiobridge-mic" in n or "phonemic" in n or "phone-mic" in n or "phone_mic" in n:
        score = max(score, 100)  # our Linux virtual sink (setup_linux_virtual.sh)
    if "monitor" in n:
        score = min(score, 10)  # monitors are capture-side, avoid for output
    return score


def input_device_score(name):
    """Input device = PC sound captured and sent to the phone. Best: a cable
    output / monitor / stereo-mix (loopback of what the PC plays)."""
    n = name.lower()
    score = 0
    if "cable output" in n:
        score = max(score, 100)
    if "phoneaudiobridge-mic" in n or "phonemic" in n:
        return 0  # contains the phone's own mic, not the computer mix
    if "phoneaudiobridge-speaker" in n or "phonespeaker" in n or "phone-speaker" in n or "phone_speaker" in n:
        score = max(score, 100)  # our Linux virtual source
    if "monitor" in n:
        score = max(score, 95)
    if "blackhole" in n:
        score = max(score, 95)
    if "stereo mix" in n or "立体声混音" in n or "what u hear" in n:
        score = max(score, 90)
    if "loopback" in n:
        score = max(score, 85)
    if "vb-audio" in n or "vb-cable" in n or "cable" in n:
        score = max(score, 80)
    if "voicemeeter" in n:
        score = max(score, 75)
    return score


def list_devices(sd):
    devices = sd.query_devices()
    rows = []
    for i, d in enumerate(devices):
        rows.append({
            "index": i,
            "name": d["name"],
            "hostapi": sd.query_hostapis(d["hostapi"])["name"],
            "max_input": d["max_input_channels"],
            "max_output": d["max_output_channels"],
            "default_samplerate": d["default_samplerate"],
        })
    return rows


def pick_device(sd, kind, explicit_index=None):
    """kind: 'input' or 'output'. Returns (index, name, how)."""
    devices = list_devices(sd)
    chan_key = "max_input" if kind == "input" else "max_output"
    if explicit_index is not None:
        for d in devices:
            if d["index"] == explicit_index:
                if d[chan_key] <= 0:
                    raise SystemExit(f"设备 #{explicit_index} 不支持所选方向 {kind}，请用 --list-devices 核对")
                return explicit_index, d["name"], "配置指定"
        raise SystemExit(f"设备索引 {explicit_index} 不存在，先用 --list-devices 查看")
    score_fn = input_device_score if kind == "input" else output_device_score
    best = None
    for d in devices:
        if d[chan_key] <= 0:
            continue
        s = score_fn(d["name"])
        if s > 0 and (best is None or s > best[0]):
            best = (s, d)
    if best is not None:
        return best[1]["index"], best[1]["name"], f"自动识别虚拟设备(score={best[0]})"
    default_idx = sd.default.device[0] if kind == "input" else sd.default.device[1]
    for d in devices:
        if d["index"] == default_idx:
            return default_idx, d["name"], "系统默认设备"
    raise SystemExit("没有可用的音频设备")


# --------------------------------------------------------------------------
# Bridge engine
# --------------------------------------------------------------------------

class VideoReassembler:
    """In-order H.264 access-unit reassembler for VIDEO_DATA (plan §B.2).

    Mirror of the Kotlin VideoReassembler (VideoPackets.kt): fragments
    are collected per frameId, AUs are emitted strictly in frameId
    order, a frame incomplete after 200 ms (or missing entirely while
    later frames complete) is dropped whole and raises keyframe_needed.
    The clock is injected (seconds, monotonic) so tests can drive time.
    """

    DEADLINE_S = 0.200
    MAX_FRAGS = 2048
    MAX_IN_FLIGHT = 4
    MAX_AU_BYTES = 2_000_000
    SUBHEADER = struct.Struct("!IHHBB")  # frameId, fragIndex, fragCount, flags, codec
    FLAG_KEYFRAME = 0x01
    FLAG_FRAME_END = 0x02

    def __init__(self):
        self.dropped_frames = 0
        self.completed_frames = 0
        self.keyframe_needed = False
        self._partials = {}   # frameId -> [fragCount, firstSeenS, {idx: bytes}, nbytes]
        self._completed = {}  # frameId -> bytes
        self._next = None     # next frameId to emit
        self._gap_since = -1.0

    def reset(self):
        self.__init__()

    def offer_payload(self, payload, now_s):
        """Feed one VIDEO_DATA payload (subheader + chunk). Returns the
        list of access units that became emittable, in frameId order."""
        if len(payload) < self.SUBHEADER.size:
            return self.expire(now_s)
        frame_id, frag_index, frag_count, _flags, _codec = self.SUBHEADER.unpack_from(payload)
        return self.offer(frame_id, frag_index, frag_count, payload[self.SUBHEADER.size:], now_s)

    def offer(self, frame_id, frag_index, frag_count, data, now_s):
        out = self._advance(now_s)
        if frag_count <= 0 or frag_count > self.MAX_FRAGS:
            return out
        if frag_index < 0 or frag_index >= frag_count:
            return out
        if self._next is None:
            self._next = frame_id
        elif frame_id < self._next:
            return out  # late / duplicate of an emitted or dropped frame
        if frame_id not in self._completed:
            p = self._partials.get(frame_id)
            if p is None:
                p = [frag_count, now_s, {}, 0]
                self._partials[frame_id] = p
            if p[0] != frag_count:
                return out  # inconsistent fragment: ignore
            if frag_index not in p[2]:
                if p[3] + len(data) > self.MAX_AU_BYTES:
                    return out  # poisoned frame: let the deadline reap it
                p[2][frag_index] = data
                p[3] += len(data)
                if len(p[2]) == p[0]:
                    del self._partials[frame_id]
                    self._completed[frame_id] = b"".join(p[2][i] for i in range(p[0]))
            self._evict_overflow()
        out += self._advance(now_s)
        self._note_gap(now_s)
        return out

    def expire(self, now_s):
        out = self._advance(now_s)
        self._note_gap(now_s)
        return out

    def _note_drop(self):
        self.dropped_frames += 1
        self.keyframe_needed = True

    def _advance(self, now_s):
        out = []
        while self._next is not None:
            ne = self._next
            done = self._completed.pop(ne, None)
            if done is not None:
                out.append(done)
                self.completed_frames += 1
                self._next = ne + 1
                self._gap_since = -1.0
                continue
            p = self._partials.get(ne)
            if p is not None:
                if now_s - p[1] > self.DEADLINE_S:
                    del self._partials[ne]
                    self._note_drop()
                    self._next = ne + 1
                    self._gap_since = -1.0
                    continue
                break  # blocking frame still within its deadline
            has_higher = any(k > ne for k in self._partials) or any(k > ne for k in self._completed)
            if not has_higher:
                break
            if self._gap_since < 0:
                self._gap_since = now_s
                break
            if now_s - self._gap_since > self.DEADLINE_S:
                self._note_drop()
                self._next = ne + 1
                self._gap_since = -1.0
                continue
            break
        stale = [k for k, p in self._partials.items()
                 if k != self._next and now_s - p[1] > self.DEADLINE_S]
        for k in stale:
            del self._partials[k]
            self._note_drop()
        return out

    def _note_gap(self, now_s):
        ne = self._next
        if ne is None or self._gap_since >= 0:
            return
        if ne in self._partials or ne in self._completed:
            return
        if any(k > ne for k in self._partials) or any(k > ne for k in self._completed):
            self._gap_since = now_s

    def _evict_overflow(self):
        while len(self._partials) > self.MAX_IN_FLIGHT:
            oldest = min(self._partials)
            del self._partials[oldest]
            self._note_drop()
            if self._next == oldest:
                rest = list(self._partials) + list(self._completed)
                self._next = min(rest) if rest else oldest + 1
                self._gap_since = -1.0


class Bridge:
    def __init__(self, port=PORT, input_device=None, output_device=None,
                 device_id="", token="", paired_phones=None, pair_code_fn=None,
                 on_state_save=None, record_video_dir=None):
        self.port = port
        self.input_device = input_device
        self.output_device = output_device
        # pairing identity (see ensure_identity / ensure_pair_code)
        self.device_id = device_id
        self.token = token
        self.paired_phones = paired_phones if paired_phones is not None else {}
        self.pair_code_fn = pair_code_fn or (lambda: ("", False))
        self.on_state_save = on_state_save or (lambda: None)
        self.started_at = 0.0
        self.last_verify_code = ""
        self.last_pair_phone = ""
        self._last_reject_log = 0.0
        self._channels = {}         # sid -> [channel, address, last heard]
        self._peer_channel = None
        self._unverified = None     # (phone id, record): the codes were not compared here yet
        self._acks = {}             # sid -> answer, for a phone that missed it
        self._wrong_codes = set()
        self.sock = None
        self.peer = None            # (ip, port) of the phone
        self.peer_name = "?"
        self.connected = False
        self.pc_to_phone = True     # channel toggles (GUI checkboxes / defaults on)
        self.phone_to_pc = True
        self.rate_code = RATE_48K
        self.stats = LinkStats()
        self.jb = JitterBuffer()
        self.running = False
        self._tx_seq = 0
        self._ping_seq = 0
        self._last_rx = 0.0
        self._pending_rate = -1
        self._pending_since = 0.0
        self._good_windows = 0
        self._in_built_rate = -1
        self._out_built_rate = -1
        self._lock = threading.Lock()
        self._run_lock = threading.Lock()
        self._workers = []
        # The reference peer has no video viewer. Only advertise recording
        # when the operator explicitly selects a local output directory.
        self.record_video_dir = record_video_dir
        self.phone_video_capable = False
        self.video_config = None
        self.video_reasm = VideoReassembler()
        self.video_packets = 0
        self.video_aus = 0
        self._video_dump = None
        self._last_keyframe_req = 0.0

    # -- socket helpers ----------------------------------------------------
    def _send(self, ptype, payload=b"", seq=0, ts=None, rate_code=None, addr=None, channel=None):
        if self.sock is None:
            return
        pkt = pack_packet(
            ptype, seq=seq,
            timestamp_us=now_us() if ts is None else ts,
            payload=payload,
            rate_code=self.rate_code if rate_code is None else rate_code,
        )
        if ptype not in (TYPE_BEACON, TYPE_DISCOVER_RESP):
            # Only what is needed to find each other leaves this PC readable.
            way = channel or self._peer_channel
            if way is None or not way.ready:
                return
            pkt = way.seal(pkt)
        try:
            self.sock.sendto(pkt, addr or self.peer)
        except OSError:
            pass

    @property
    def awaiting_verify(self):
        """Until someone here has compared the codes, the phone gets no sound and no key."""
        return self.connected and self._unverified is not None

    def confirm_verify(self):
        pending = self._unverified
        if not self.connected or pending is None:
            return
        self.paired_phones[pending[0]] = pending[1]
        try:
            self.on_state_save()
        except OSError as e:
            self.paired_phones.pop(pending[0], None)
            print(f"[配对] 配置写入失败；本次新配对未生效。请检查配置目录权限和磁盘空间: {e}")
            return
        self._unverified = None
        print(f"[配对] 验证码已核对，{pending[1]['name']} 配对完成")

    def reject_verify(self):
        if not self.awaiting_verify:
            return
        self._send(TYPE_BYE, payload=b'{"reason":"declined"}')
        self.connected = False
        self._unverified = None
        self.last_verify_code = ""
        self.jb.reset()
        print("[配对] 验证码未通过核对，已断开")

    def _unseal(self, data, addr):
        """(packet, channel) for what may be handled, (None, None) for anything else."""
        head = unpack_packet(data)
        if head is None:
            return None, None
        h, payload = head
        kind, sid = h["type"], h["seq"]
        if kind == TYPE_DISCOVER:
            return data, None
        if kind == TYPE_KX1:
            now = time.monotonic()
            for old in [s for s, (c, _, at) in self._channels.items() if c is not self._peer_channel and now - at > 60]:
                self._channels.pop(old), self._acks.pop(old, None)
            entry = self._channels.get(sid)
            if entry is None and len(self._channels) < 64:
                try:
                    entry = self._channels[sid] = [SecureChannel(sid, payload), addr, now]
                except ValueError:
                    return None, None
            if entry is not None and entry[0].commit == payload[:32]:
                try:
                    self.sock.sendto(entry[0].second(), addr)
                except OSError:
                    pass
            return None, None
        entry = self._channels.get(sid)
        if entry is None or kind not in (TYPE_KX3, TYPE_SEALED):
            return None, None
        channel = entry[0]
        if kind == TYPE_KX3:
            data = channel.on_third(payload)
        inside = channel.open(data) if data else None
        if inside is None:
            return None, None
        entry[2] = time.monotonic()
        return inside, channel

    def stop(self):
        """Ask run() to shut down (used by the GUI's stop button)."""
        self.running = False

    # -- main loops ----------------------------------------------------------
    def run(self, cancel_start=None):
        if not self._run_lock.acquire(blocking=False):
            raise RuntimeError("服务已经启动或正在停止")
        try:
            if any(t.is_alive() for t in self._workers):
                raise RuntimeError("音频线程尚未停止，请稍后重试")
            self._run(cancel_start)
        finally:
            self._run_lock.release()

    def _run(self, cancel_start):
        import sounddevice as sd  # lazy: protocol tests don't need PortAudio

        # Resolve both devices before binding/announcing an unusable service.
        in_idx, in_name, in_how = pick_device(sd, "input", self.input_device)
        out_idx, out_name, out_how = pick_device(sd, "output", self.output_device)
        self.input_device, self.output_device = in_idx, out_idx
        if cancel_start is not None and cancel_start.is_set():
            return
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
            sock.bind(("0.0.0.0", self.port))
            sock.settimeout(0.5)
        except OSError:
            sock.close()
            raise
        self.sock = sock
        self.peer = None
        self.connected = False
        self.jb.reset()
        self.stats = LinkStats()
        self._pending_rate = -1
        self._good_windows = 0
        self.running = True
        self.started_at = time.time()
        print(f"[设备] 电脑声音采集（发给手机）: #{in_idx} {in_name}（{in_how}）")
        print(f"[设备] 手机麦克风播放（给其他应用当麦）: #{out_idx} {out_name}（{out_how}）")
        print(f"[监听] UDP {self.port}，等待手机连接…（手机 App 点“开始”后点此电脑）")
        print("[回声] 本桥的回声抑制在手机端完成（系统 AEC + 参考信号压制 + 啸叫保护）。"
              "若电脑这边用音箱外放、又选了电脑自己的麦克风做输入，那是电脑自身的声学回路，与本桥无关。")

        threads = [
            threading.Thread(target=self._beacon_loop, name="beacon", daemon=True),
            threading.Thread(target=self._recv_loop, name="recv", daemon=True),
            threading.Thread(target=self._capture_loop, args=(sd,), name="capture", daemon=True),
            threading.Thread(target=self._playout_loop, args=(sd,), name="playout", daemon=True),
            threading.Thread(target=self._adapt_loop, name="adapt", daemon=True),
        ]
        self._workers = []
        try:
            for t in threads:
                t.start()
                self._workers.append(t)
            while self.running and not (cancel_start is not None and cancel_start.is_set()):
                time.sleep(0.5)
        except KeyboardInterrupt:
            print("\n[退出] 正在关闭…")
        finally:
            self.running = False
            if self.connected and self.peer:
                self._send(TYPE_BYE)
            try:
                self.sock.close()
            except OSError:
                pass

            for t in self._workers:
                t.join(timeout=1.6)
            self.connected = False
            self.peer = None
            self._end_video()

    def _beacon_loop(self):
        """Presence: broadcast identity every 1 s so paired phones auto-connect."""
        while self.running:
            if self.sock is not None and self.device_id:
                payload = json.dumps({
                    "app": "PhoneAudioBridge", "kind": "beacon",
                    "name": socket.gethostname(), "os": platform.system(),
                    "deviceId": self.device_id,
                }).encode("utf-8")
                pkt = pack_packet(TYPE_BEACON, payload=payload, rate_code=self.rate_code)
                try:
                    self.sock.sendto(pkt, ("255.255.255.255", self.port))
                except OSError:
                    pass
            time.sleep(1.0)

    def _recv_loop(self):
        while self.running:
            try:
                data, addr = self.sock.recvfrom(4096)
            except socket.timeout:
                if not self.connected and self._video_dump is not None:
                    self._end_video()
                continue
            except OSError:
                break
            data, channel = self._unseal(data, addr)
            parsed = unpack_packet(data) if data else None
            if parsed is None:
                continue
            h, payload = parsed
            t = h["type"]
            if channel is not None and (t == TYPE_DISCOVER or t >= TYPE_KX1):
                continue
            if t == TYPE_DISCOVER:
                resp = json.dumps({
                    "app": "PhoneAudioBridge",
                    "kind": "discover_resp",
                    "name": socket.gethostname(),
                    "os": platform.system(),
                    "deviceId": self.device_id,
                }).encode("utf-8")
                self._send(TYPE_DISCOVER_RESP, payload=resp, addr=addr)
            elif t == TYPE_HELLO:
                if self.connected and channel is self._peer_channel and channel.sid in self._acks:
                    self._send(TYPE_HELLO_ACK, payload=self._acks[channel.sid], addr=addr)
                    continue
                try:
                    info = json.loads(payload.decode("utf-8", "replace"))
                except (ValueError, UnicodeDecodeError):
                    continue
                if not isinstance(info, dict):
                    continue
                phone_id = info.get("deviceId", "")
                if not isinstance(phone_id, str) or not phone_id:
                    continue
                try:
                    requested_hz = int(info.get("rate", 48000))
                except (TypeError, ValueError, OverflowError):
                    continue
                if requested_hz not in HZ_RATE:
                    continue
                pair_code, pair_code_valid = self.pair_code_fn()
                tofu_open = (time.time() - self.started_at) < 120 if self.started_at else False
                record = self.paired_phones.get(phone_id) or {}
                code = str(info.get("pairCode", ""))
                code_fits = bool(code) and pair_code_valid and len(self._wrong_codes) < 10 and code == pair_code
                if code and not code_fits:
                    self._wrong_codes.add(code)  # ten different ones: no more pairing by code in this run
                scanned = channel.proven(self.token, "phone", info.get("qrProof", ""))
                action = decide_hello_auth(
                    phone_id, channel.proven(record.get("key", ""), "phone", info.get("proof", "")),
                    scanned, code_fits, bool(self.paired_phones), tofu_open and not self.connected)
                if action == "reject":
                    if time.monotonic() - self._last_reject_log > 10:
                        self._last_reject_log = time.monotonic()
                        print(f"[配对] 拒绝未配对手机的连接请求 ({addr[0]})——请在手机上输入本机配对码或扫码配对")
                    continue
                peer_name = info.get("name", "?")
                fresh = {"name": peer_name, "lastSeen": time.time(), "key": channel.pair_key}
                if action == "pair" and scanned:
                    # Do not report successful pairing if we cannot keep it
                    # across restart. Preserve any existing active session.
                    prior = self.paired_phones.get(phone_id)
                    self.paired_phones[phone_id] = fresh
                    try:
                        self.on_state_save()
                    except OSError as e:
                        if prior is None:
                            self.paired_phones.pop(phone_id, None)
                        else:
                            self.paired_phones[phone_id] = prior
                        print(f"[配对] 配置写入失败；本次新配对未生效。请检查配置目录权限和磁盘空间: {e}")
                        continue
                elif action == "auth":
                    # Updating a timestamp must not take down an already
                    # paired phone's receive thread or block its handshake.
                    self.paired_phones[phone_id]["lastSeen"] = time.time()
                    try:
                        self.on_state_save()
                    except OSError as e:
                        print(f"[配置] 上次在线时间未写入；已配对连接继续: {e}")
                if not self.connected or self.peer != addr or self._peer_channel is not channel:
                    self._end_video()
                    self.jb.reset()
                    self.stats.reset_sequence()
                    self._pending_rate = -1
                self.connected = False
                self._unverified = (phone_id, fresh) if action == "pair" and not scanned else None
                self.peer, self._peer_channel = addr, channel
                self.connected = True
                self._last_rx = time.monotonic()
                self.peer_name = peer_name
                caps = info.get("caps")
                self.phone_video_capable = isinstance(caps, list) and CAP_VIDEO1 in caps
                want = HZ_RATE[requested_hz]
                if want is not None and want != self.rate_code:
                    self._apply_rate(want)
                ack = {
                    "app": "PhoneAudioBridge", "kind": "hello_ack",
                    "rate": RATE_HZ[self.rate_code], "codec": "pcm16",
                    "deviceId": self.device_id,
                    "name": socket.gethostname(),
                    "os": platform.system(),
                    "caps": [CAP_VIDEO1] if self.record_video_dir is not None else [],
                }
                if action == "pair":
                    ack["pair"] = True
                    if scanned:
                        ack["proof"] = channel.prove(self.token, "pc")
                    self.last_pair_phone = self.peer_name
                    self.last_verify_code = channel.verify_code
                    print(f"[配对] 新手机: {self.peer_name} ({phone_id})")
                    if sys.stdout.isatty():
                        print(f"[配对] 核对验证码: {channel.verify_code}（应与手机确认屏上一致）")
                        if not scanned:
                            print("[配对] 一致请输入 y 回车，不一致输入 n 回车；确认前不传声音")
                else:
                    ack["proof"] = channel.prove(record["key"], "pc")
                self._acks[channel.sid] = json.dumps(ack).encode("utf-8")
                self._send(TYPE_HELLO_ACK, payload=self._acks[channel.sid], addr=addr)
                print(f"[连接] 手机 {self.peer_name} ({addr[0]}) 已连接，{RATE_HZ[self.rate_code]} Hz")
            # All session traffic is restricted to the peer admitted by
            # HELLO. Discovery remains open; roaming reauthenticates via HELLO.
            elif not self.connected or channel is not self._peer_channel:
                continue
            elif t == TYPE_AUDIO:
                if self._unverified is not None:
                    self._last_rx = time.monotonic()
                    continue
                if h["codec"] != CODEC_PCM16 or h["rate_code"] != self.rate_code or len(payload) != frame_bytes(self.rate_code):
                    continue
                self._last_rx = time.monotonic()
                self.stats.on_audio_rx(h["seq"], h["timestamp_us"])
                self.jb.push(h["seq"], payload)
            elif t == TYPE_PING:
                self._send(TYPE_PONG, seq=h["seq"], ts=h["timestamp_us"], addr=addr)
                self._last_rx = time.monotonic()
            elif t == TYPE_PONG:
                self.stats.on_pong(h["timestamp_us"])
                self._last_rx = time.monotonic()
            elif t == TYPE_RATE_REQ:
                if h["rate_code"] not in RATE_HZ:
                    continue
                if h["rate_code"] != self.rate_code:
                    self._apply_rate(h["rate_code"])
                self._send(TYPE_RATE_ACK, rate_code=self.rate_code, addr=addr)
            elif t == TYPE_RATE_ACK:
                if self._pending_rate >= 0 and h["rate_code"] == self._pending_rate:
                    self._apply_rate(self._pending_rate)
                    self._pending_rate = -1
            elif t == TYPE_BYE:
                print("[断开] 手机端已停止，等待重新连接…")
                self.connected = False
                self.jb.reset()
                self._end_video()
            elif t == TYPE_VIDEO_CONFIG:
                if self.record_video_dir is None or not self.phone_video_capable:
                    continue
                try:
                    config = json.loads(payload.decode("utf-8", "replace"))
                except ValueError:
                    continue
                if not isinstance(config, dict):
                    continue
                if not self._begin_video(config):
                    continue
                cfg = self.video_config or {}
                print(f"[视频] VIDEO_CONFIG {cfg.get('width')}x{cfg.get('height')}@{cfg.get('fps')} "
                      f"codec={cfg.get('codec')} rotation={cfg.get('rotation')} mirrored={cfg.get('mirrored')}")
            elif t == TYPE_VIDEO_DATA:
                if self._video_dump is None:
                    continue
                self.video_packets += 1
                self._last_rx = time.monotonic()
                for au in self.video_reasm.offer_payload(payload, time.monotonic()):
                    self.video_aus += 1
                    if self._video_dump is not None:
                        try:
                            self._video_dump.write(au)
                        except OSError as e:
                            print(f"[视频] 写入失败，已停止保存。音频连接继续：{e}")
                            self._end_video()
                            break
                if self.video_reasm.keyframe_needed and time.monotonic() - self._last_keyframe_req >= 0.5:
                    self._last_keyframe_req = time.monotonic()
                    self.video_reasm.keyframe_needed = False
                    self._send(TYPE_VIDEO_KEYFRAME_REQ, addr=addr)
            elif t == TYPE_VIDEO_CTRL:
                try:
                    ctrl = json.loads(payload.decode("utf-8", "replace"))
                except ValueError:
                    ctrl = {}
                if isinstance(ctrl, dict) and ctrl.get("action") == "state" and ctrl.get("streaming") is False:
                    self._end_video()

    # -- camera relay control (wave 4) --------------------------------------
    def _end_video(self):
        stream, self._video_dump = self._video_dump, None
        if stream is not None:
            try:
                stream.close()
            except OSError as e:
                print(f"[视频] 保存文件时出错：{e}")
        self.video_config = None
        self.video_reasm.reset()

    def _begin_video(self, config):
        if self._video_dump is not None and config == self.video_config:
            # The Android sender repeats CONFIG three times; a late repeat
            # must not truncate bytes or discard unfinished frames.
            return False
        if config.get("codec") != "h264" or not isinstance(config.get("csd"), str):
            return False
        try:
            csd = base64.b64decode(config["csd"], validate=True)
        except (ValueError, binascii.Error):
            return False
        if not csd:
            return False
        self._end_video()
        try:
            self._video_dump = tempfile.NamedTemporaryFile(
                dir=self.record_video_dir, prefix="listalk-camera-", suffix=".h264", delete=False)
            self._video_dump.write(csd)
        except OSError as e:
            self._end_video()
            print(f"[视频] 无法打开或写入录像目录，音频连接继续：{e}")
            return False
        self.video_config = config
        self.video_packets = self.video_aus = 0
        print(f"[视频] 已按设置保存到 {self._video_dump.name}")
        return True

    def start_video(self, quality="720p"):
        """Ask the phone to start its camera relay (VIDEO_CTRL start).
        Only meaningful when the phone advertised caps ["video1"]."""
        if self.record_video_dir is None or not self.connected or not self.phone_video_capable or self.peer is None:
            return False
        payload = json.dumps({"action": "start", "quality": quality}).encode("utf-8")
        self._send(TYPE_VIDEO_CTRL, payload=payload)
        return True

    def stop_video(self):
        if self.peer is None:
            return
        payload = json.dumps({"action": "stop"}).encode("utf-8")
        self._send(TYPE_VIDEO_CTRL, payload=payload)

    def _capture_loop(self, sd):
        """PC sound (selected INPUT device) -> phone speaker."""
        import numpy as np
        stream = None
        while self.running:
            if not self.connected or self.peer is None or not self.pc_to_phone or self.awaiting_verify:
                time.sleep(0.02)
                continue
            if stream is None or self._in_built_rate != self.rate_code:
                if stream is not None:
                    try:
                        stream.stop(); stream.close()
                    except Exception:
                        pass
                try:
                    stream = sd.InputStream(
                        samplerate=RATE_HZ[self.rate_code], channels=1, dtype="int16",
                        blocksize=frame_samples(self.rate_code),
                        device=self.input_device, latency="low",
                    )
                    stream.start()
                    self._in_built_rate = self.rate_code
                except Exception as e:
                    print(f"[采集] 打开输入设备失败: {e}")
                    time.sleep(1.0)
                    continue
            try:
                data, _overflowed = stream.read(frame_samples(self.rate_code))
            except Exception:
                stream = None
                time.sleep(0.05)
                continue
            arr = np.frombuffer(data.tobytes(), dtype=np.int16)
            if arr.size:
                rms = float(np.sqrt(np.mean(arr.astype(np.float64) ** 2))) / 32768.0
                self.stats.level_in = max(min(1.0, rms * 3.0), self.stats.level_in * 0.72)
            self._tx_seq += 1
            self.stats.tx += 1
            self._send(TYPE_AUDIO, payload=data.tobytes(), seq=self._tx_seq)
        if stream is not None:
            try:
                stream.stop(); stream.close()
            except Exception:
                pass

    def _playout_loop(self, sd):
        """Phone mic -> selected OUTPUT device (virtual cable preferred)."""
        import numpy as np
        stream = None
        while self.running:
            if not self.connected or not self.phone_to_pc:
                time.sleep(0.02)
                continue
            if stream is None or self._out_built_rate != self.rate_code:
                if stream is not None:
                    try:
                        stream.stop(); stream.close()
                    except Exception:
                        pass
                try:
                    stream = sd.OutputStream(
                        samplerate=RATE_HZ[self.rate_code], channels=1, dtype="int16",
                        blocksize=frame_samples(self.rate_code),
                        device=self.output_device, latency="low",
                    )
                    stream.start()
                    self._out_built_rate = self.rate_code
                except Exception as e:
                    print(f"[播放] 打开输出设备失败: {e}")
                    time.sleep(1.0)
                    continue
            payload = self.jb.pop()
            if payload is None:
                # PortAudio write is our playout clock, including a missing
                # frame. A 3 ms polling loop consumed 10 ms sequence numbers.
                payload = bytes(frame_bytes(self._out_built_rate))
            arr = np.frombuffer(payload, dtype=np.int16)
            if arr.size:
                rms = float(np.sqrt(np.mean(arr.astype(np.float64) ** 2))) / 32768.0
                self.stats.level_out = max(min(1.0, rms * 3.0), self.stats.level_out * 0.72)
            try:
                stream.write(arr)
            except Exception:
                stream = None
                time.sleep(0.05)
        if stream is not None:
            try:
                stream.stop(); stream.close()
            except Exception:
                pass

    def _adapt_loop(self):
        last_status = 0.0
        while self.running:
            time.sleep(1.0)
            if not self.running:
                break
            s = self.stats
            s.jitter_ms = s._jitter_us / 1000.0
            self.jb.target_ms = int(max(20, min(60, s.jitter_ms * 2.5))) if s.jitter_ms > 0 else 30
            fresh = s.roll_window()
            if self.connected and self.peer:
                self._ping_seq += 1
                self._send(TYPE_PING, seq=self._ping_seq)
                if self._last_rx and time.monotonic() - self._last_rx > 5.0:
                    print("[重连] 5 秒无手机数据，标记断开，等待手机自动重连…")
                    self.connected = False
                    self.jb.reset()
                if fresh and self._pending_rate < 0:
                    action, new_code, self._good_windows = decide_rate(
                        self.rate_code, s.loss_pct, s.jitter_ms, self._good_windows)
                    if action != "none":
                        self._pending_rate = new_code
                        self._pending_since = time.monotonic()
                        self._send(TYPE_RATE_REQ, rate_code=new_code)
                        print(f"[自适应] 链路 loss={s.loss_pct:.1f}% jitter={s.jitter_ms:.1f}ms "
                              f"→ 申请采样率 {RATE_HZ[new_code]} Hz")
                if self._pending_rate >= 0 and time.monotonic() - self._pending_since > 1.5:
                    self._apply_rate(self._pending_rate)
                    self._pending_rate = -1
            now = time.monotonic()
            if now - last_status >= 2.0:
                last_status = now
                self._print_status()

    def _apply_rate(self, rate_code):
        if rate_code == self.rate_code:
            return
        self.rate_code = rate_code
        self.stats.reset_sequence()
        self.jb.reset()
        print(f"[自适应] 采样率切换为 {RATE_HZ[rate_code]} Hz")

    def _print_status(self):
        s = self.stats
        if not self.connected:
            print("[状态] 未连接（等待手机发现/握手）")
            return
        def bar(level):
            n = int(level * 20)
            return "█" * n + "·" * (20 - n)
        rtt = f"{s.rtt_ms:.0f} ms" if s.rtt_ms >= 0 else "--"
        print(
            f"[状态] {self.peer_name} | {RATE_HZ[self.rate_code]} Hz | RTT {rtt} | "
            f"丢包 {s.loss_pct:.1f}% | 抖动 {s.jitter_ms:.1f} ms | 缓冲 {self.jb.target_ms} ms | "
            f"发 {s.tx} / 收 {s.rx} 包\n"
            f"       手机麦克风电平 [{bar(s.level_out)}]  电脑声音电平 [{bar(s.level_in)}]"
        )


# --------------------------------------------------------------------------
# Config + CLI
# --------------------------------------------------------------------------

DEFAULT_CONFIG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "phone_audio_pc.json")


def load_config(path):
    try:
        with open(path, "r", encoding="utf-8") as f:
            cfg = json.load(f)
    except FileNotFoundError:
        return {}
    if not isinstance(cfg, dict):
        raise ValueError("配置文件的顶层必须是对象")
    return cfg


def save_config(path, cfg):
    # Pairing state lives in this file: do not print it, expose it to
    # other local users or destroy an existing file on a partial write.
    tmp = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8",
                                         dir=os.path.dirname(os.path.abspath(path)),
                                         prefix=".listalk-", delete=False) as f:
            tmp = f.name
            json.dump(cfg, f, ensure_ascii=False, indent=2)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
        tmp = None
    finally:
        if tmp is not None:
            os.unlink(tmp)
    print(f"[配置] 已保存到 {path}")


def main(argv=None):
    ap = argparse.ArgumentParser(description="Phone Audio Bridge — PC 端（Windows/Linux）")
    ap.add_argument("--list-devices", action="store_true", help="列出全部音频设备后退出")
    ap.add_argument("--input-device", type=int, default=None, help="采集设备索引（电脑声音→手机）")
    ap.add_argument("--output-device", type=int, default=None, help="播放设备索引（手机麦→电脑应用）")
    ap.add_argument("--port", type=int, default=None, help="UDP 端口（默认 47731）")
    ap.add_argument("--config", default=DEFAULT_CONFIG, help="配置文件路径")
    ap.add_argument("--save-config", action="store_true", help="把本次设备选择写入配置文件")
    ap.add_argument("--record-video-dir", metavar="DIR", help="启用实验性摄像接力，H.264 写入指定的现有目录；默认关闭")
    ap.add_argument("--gui", action="store_true", help="打开 tkinter 状态窗（声音接力 SoundRelay 桌面界面）")
    args = ap.parse_args(argv)

    try:
        import sounddevice as sd
    except ImportError:
        print("缺少依赖：请先运行 start_windows.bat / start_linux.sh，或执行 pip install sounddevice numpy")
        print("（Linux 还需要系统包 libportaudio2：sudo apt install libportaudio2）")
        return 2

    if args.list_devices:
        try:
            def_in, def_out = sd.default.device
        except Exception:
            def_in = def_out = -1
        print(f"{'idx':>4}  {'方向':<4} {'虚拟设备评分':<6} 名称 [hostapi]")
        for d in list_devices(sd):
            kinds = []
            if d["max_input"] > 0:
                kinds.append(f"输入(score={input_device_score(d['name'])})")
            if d["max_output"] > 0:
                kinds.append(f"输出(score={output_device_score(d['name'])})")
            marks = []
            if d["index"] == def_in:
                marks.append("默认输入")
            if d["index"] == def_out:
                marks.append("默认输出")
            print(f"{d['index']:>4}  {'/'.join(kinds):<18} {d['name']} [{d['hostapi']}] {' '.join(marks)}")
        return 0

    try:
        cfg = load_config(args.config)
    except (OSError, ValueError) as e:
        print(f"[配置] 无法读取 {args.config}：{e}。原文件未改动；请检查配置或选用其他 --config。", file=sys.stderr)
        return 2
    input_device = args.input_device if args.input_device is not None else cfg.get("input_device")
    output_device = args.output_device if args.output_device is not None else cfg.get("output_device")
    port = args.port if args.port is not None else cfg.get("port", PORT)
    if type(port) is not int or not 1 <= port <= 65535:
        ap.error("UDP 端口须为 1 至 65535 的整数")
    if port != PORT:
        print(f"[端口] 使用自定义 UDP {port}；发布版 Android 默认使用 {PORT}，两端端口须一致。")

    if args.record_video_dir is not None and not os.path.isdir(args.record_video_dir):
        ap.error("--record-video-dir 必须指定已有的录像目录")

    # identity + pairing code (persisted in the same config file)
    dirty = ensure_identity(cfg)
    dirty = ensure_pair_code(cfg) or dirty
    if dirty:
        save_config(args.config, cfg)

    def pair_code_fn():
        if ensure_pair_code(cfg):
            save_config(args.config, cfg)
        return cfg.get("pair_code", ""), time.time() < float(cfg.get("pair_code_expires", 0))

    def on_state_save():
        cfg["paired_phones"] = bridge.paired_phones
        save_config(args.config, cfg)

    bridge = Bridge(
        port=port, input_device=input_device, output_device=output_device,
        device_id=cfg["device_id"], token=cfg["token"],
        paired_phones=cfg["paired_phones"], pair_code_fn=pair_code_fn,
        on_state_save=on_state_save, record_video_dir=args.record_video_dir,
    )
    if args.save_config:
        in_idx, in_name, _ = pick_device(sd, "input", input_device)
        out_idx, out_name, _ = pick_device(sd, "output", output_device)
        cfg.update({"input_device": in_idx, "output_device": out_idx, "port": port})
        save_config(args.config, cfg)
        bridge.input_device, bridge.output_device = in_idx, out_idx

    if args.gui:
        try:
            import tkinter  # noqa: F401
        except ImportError:
            print("[GUI] 当前 Python 没有 tkinter，改用控制台模式。（Windows 官方 Python 自带；Linux: sudo apt install python3-tk）")
        else:
            return run_gui(bridge, cfg, args.config, pair_code_fn)

    print_pairing_info(bridge, cfg)
    if sys.stdin is not None and sys.stdin.isatty():
        def answers():
            for line in sys.stdin:
                word = line.strip().lower()
                if word == "y":
                    bridge.confirm_verify()
                elif word == "n":
                    bridge.reject_verify()
        threading.Thread(target=answers, daemon=True).start()
    try:
        bridge.run()
    except OSError as e:
        print(f"[启动失败] 请检查 UDP {port} 与音频设备：{e}", file=sys.stderr)
        return 2
    return 0


def print_pairing_info(bridge, cfg):
    if not sys.stdout.isatty():
        print("[配对] 非交互输出已隐藏配对信息。请在交互终端运行，或使用 --gui 查看。")
        return
    code, _valid = bridge.pair_code_fn()
    payload = pairing_payload(bridge.device_id, socket.gethostname(), platform.system(),
                               local_ip(), bridge.port, bridge.token)
    print("=" * 60)
    print(" 声音接力 SoundRelay — 配对信息")
    print(f" 配对码（10 分钟内有效）: {code}")
    try:
        import qrcode
        qr = qrcode.QRCode(border=1)
        qr.add_data(payload)
        qr.make()
        qr.print_ascii(invert=True)
    except ImportError:
        print(" （装了 qrcode 库后这里会直接打印二维码：pip install qrcode）")
    print(" 已配对的手机打开声音接力会自动连接，无需再配对。")
    print("=" * 60)


def run_gui(bridge, cfg, config_path, pair_code_fn):
    """tkinter status window (UI_SPEC §4 + UI_SPEC_MULTIDEVICE pairing card).
    Same design tokens as the phone. Closing the window stops the service."""
    import threading as _threading
    import tkinter as tk
    from tkinter import ttk

    try:
        import sounddevice as sd
    except ImportError:
        print("[GUI] 缺少 sounddevice，无法打开状态窗")
        return 2

    BG = "#0B0E13"; SURFACE = "#151B24"; SURFACE_HI = "#1C2531"; SURFACE_IN = "#0F141C"
    STROKE = "#26303F"; ACCENT = "#2CE8A5"; ACCENT_DIM = "#12362A"; SKY = "#45C7F2"
    WARN = "#FFB224"; ERROR = "#FF5C5C"; ERROR_DIM = "#3A1D22"
    TEXT1 = "#F2F5F9"; TEXT2 = "#9AA7B8"; TEXT3 = "#5F6D80"; ON_ACCENT = "#052417"
    if platform.system() == "Windows":
        FONT = ("Microsoft YaHei UI", 10)
        FONT_B = ("Microsoft YaHei UI", 10, "bold")
        FONT_H = ("Microsoft YaHei UI", 13, "bold")
        FONT_MONO = ("Consolas", 10)
    else:
        FONT = ("Noto Sans CJK SC", 10)
        FONT_B = ("Noto Sans CJK SC", 10, "bold")
        FONT_H = ("Noto Sans CJK SC", 13, "bold")
        FONT_MONO = ("Monospace", 10)

    root = tk.Tk()
    root.title("声音接力 SoundRelay")
    root.geometry("520x760")
    root.resizable(False, False)
    root.configure(bg=BG)

    def card(parent, **kw):
        return tk.Frame(parent, bg=SURFACE, highlightbackground=STROKE,
                        highlightthickness=1, **kw)

    # header
    hdr = tk.Frame(root, bg=BG); hdr.pack(fill="x", padx=16, pady=(14, 4))
    status_var = tk.StringVar(value="● 未启动")
    tk.Label(hdr, textvariable=status_var, bg=BG, fg=TEXT2, font=FONT_B).pack(side="left")
    tk.Label(hdr, text=f"端口 {bridge.port}", bg=SURFACE_IN, fg=TEXT2, font=FONT).pack(side="right")
    tk.Label(root, text="声音接力 SoundRelay · 把电脑变成手机的外接声卡",
             bg=BG, fg=TEXT2, font=FONT).pack(anchor="w", padx=16)

    # hero
    hero = card(root); hero.pack(fill="x", padx=16, pady=10)
    hero_title = tk.Label(hero, text="等待手机连接", bg=SURFACE, fg=TEXT1, font=FONT_H)
    hero_title.pack(anchor="w", padx=14, pady=(12, 0))
    hero_sub = tk.Label(hero, text="在手机上打开声音接力，点「开始搜索」即可自动找到这台电脑",
                        bg=SURFACE, fg=TEXT2, font=FONT, wraplength=470, justify="left")
    hero_sub.pack(anchor="w", padx=14)
    badge_var = tk.StringVar(value="-- ms")
    badge = tk.Label(hero, textvariable=badge_var, bg=SURFACE_IN, fg=TEXT2, font=FONT_MONO)
    badge.pack(anchor="w", padx=14, pady=(6, 0))
    spark = tk.Canvas(hero, width=480, height=56, bg=SURFACE_IN, highlightthickness=0)
    spark.pack(padx=14, pady=(8, 0))
    stats_var = tk.StringVar(value="丢包 --% · 抖动 -- ms · 缓冲 -- ms")
    tk.Label(hero, textvariable=stats_var, bg=SURFACE, fg=TEXT2, font=FONT_MONO).pack(anchor="w", padx=14, pady=(6, 12))

    # devices
    dev_card = card(root); dev_card.pack(fill="x", padx=16, pady=(0, 10))
    tk.Label(dev_card, text="音频设备", bg=SURFACE, fg=TEXT1, font=FONT_B).pack(anchor="w", padx=14, pady=(12, 4))
    devices = list_devices(sd)
    out_names = [f"#{d['index']} {d['name']}" for d in devices if d["max_output"] > 0]
    in_names = [f"#{d['index']} {d['name']}" for d in devices if d["max_input"] > 0]
    name_to_idx = {}
    for d in devices:
        name_to_idx[f"#{d['index']} {d['name']}"] = d["index"]
        name_to_idx[d["name"]] = d["index"]
    try:
        _oi, out_pick_name, _ = pick_device(sd, "output", bridge.output_device)
        _ii, in_pick_name, _ = pick_device(sd, "input", bridge.input_device)
    except SystemExit:
        out_pick_name = in_pick_name = ""
    tk.Label(dev_card, text="手机麦克风输出 →（给其他应用当麦克风）", bg=SURFACE, fg=TEXT2, font=FONT).pack(anchor="w", padx=14)
    out_combo = ttk.Combobox(dev_card, values=out_names, state="readonly", width=58)
    out_combo.pack(padx=14, fill="x")
    if out_pick_name and f"#{_oi} {out_pick_name}" in out_names:
        out_combo.set(f"#{_oi} {out_pick_name}")
    out_badge = tk.Label(dev_card, text="", bg=SURFACE, fg=ACCENT, font=FONT)
    out_badge.pack(anchor="w", padx=14)
    tk.Label(dev_card, text="送到手机的声音 ←（采集电脑声音）", bg=SURFACE, fg=TEXT2, font=FONT).pack(anchor="w", padx=14)
    in_combo = ttk.Combobox(dev_card, values=in_names, state="readonly", width=58)
    in_combo.pack(padx=14, fill="x")
    if in_pick_name and f"#{_ii} {in_pick_name}" in in_names:
        in_combo.set(f"#{_ii} {in_pick_name}")
    in_badge = tk.Label(dev_card, text="", bg=SURFACE, fg=ACCENT, font=FONT)
    in_badge.pack(anchor="w", padx=14, pady=(0, 10))

    def device_badge(name, kind):
        score = input_device_score(name) if kind == "input" else output_device_score(name)
        if score <= 0:
            return "还没检测到虚拟声卡，其他软件将选不到手机麦克风" if kind == "output" and platform.system() == "Windows" else ""
        if "phoneaudiobridge" in name.lower():
            return "✓ 已识别 PipeWire/PulseAudio 虚拟设备"
        return "✓ 已自动识别虚拟声卡"

    def refresh_device_badges():
        out_badge.config(text=device_badge(out_combo.get(), "output"),
                         fg=ACCENT if output_device_score(out_combo.get()) > 0 else WARN)
        in_badge.config(text=device_badge(in_combo.get(), "input"),
                        fg=ACCENT if input_device_score(in_combo.get()) > 0 else WARN)
    out_combo.bind("<<ComboboxSelected>>", lambda _e: refresh_device_badges())
    in_combo.bind("<<ComboboxSelected>>", lambda _e: refresh_device_badges())
    refresh_device_badges()

    # channels
    chan = card(root); chan.pack(fill="x", padx=16, pady=(0, 10))
    tk.Label(chan, text="通道", bg=SURFACE, fg=TEXT1, font=FONT_B).pack(anchor="w", padx=14, pady=(12, 2))
    var_mic = tk.BooleanVar(value=True)
    var_spk = tk.BooleanVar(value=True)
    def apply_channels():
        bridge.phone_to_pc = var_mic.get()
        bridge.pc_to_phone = var_spk.get()
    tk.Checkbutton(chan, text="麦克风 → 电脑（手机当麦克风）", variable=var_mic, command=apply_channels,
                   bg=SURFACE, fg=TEXT1, font=FONT, selectcolor=SURFACE_IN,
                   activebackground=SURFACE, activeforeground=TEXT1).pack(anchor="w", padx=10)
    tk.Checkbutton(chan, text="电脑 → 手机（电脑声音从手机播放）", variable=var_spk, command=apply_channels,
                   bg=SURFACE, fg=TEXT1, font=FONT, selectcolor=SURFACE_IN,
                   activebackground=SURFACE, activeforeground=TEXT1).pack(anchor="w", padx=10, pady=(0, 10))

    # pairing card
    pair = card(root); pair.pack(fill="x", padx=16, pady=(0, 10))
    tk.Label(pair, text="配对新手机", bg=SURFACE, fg=TEXT1, font=FONT_B).pack(anchor="w", padx=14, pady=(12, 2))
    code_var = tk.StringVar(value="")
    tk.Label(pair, textvariable=code_var, bg=SURFACE, fg=ACCENT,
             font=("Consolas", 20, "bold")).pack(anchor="w", padx=14)
    verify_var = tk.StringVar(value="")
    tk.Label(pair, textvariable=verify_var, bg=SURFACE, fg=WARN, font=FONT).pack(anchor="w", padx=14)
    verify_row = tk.Frame(pair, bg=SURFACE)
    tk.Button(verify_row, text="一样，完成配对", command=lambda: bridge.confirm_verify(),
              bg=ACCENT, fg=ON_ACCENT, font=FONT, relief="flat").pack(side="left")
    tk.Button(verify_row, text="不一样", command=lambda: bridge.reject_verify(),
              bg=SURFACE_HI, fg=TEXT1, font=FONT, relief="flat").pack(side="left", padx=8)
    qr_label = tk.Label(pair, bg=SURFACE)
    qr_holder = {"img": None, "shown": False}

    def toggle_qr():
        if qr_holder["shown"]:
            qr_label.pack_forget()
            qr_holder["shown"] = False
            qr_btn.config(text="显示配对二维码")
            return
        payload = pairing_payload(bridge.device_id, socket.gethostname(), platform.system(),
                                  local_ip(), bridge.port, bridge.token)
        try:
            import qrcode
            from PIL import ImageTk
            img = qrcode.make(payload)
            img = img.resize((190, 190))
            qr_holder["img"] = ImageTk.PhotoImage(img)
            qr_label.config(image=qr_holder["img"], text="")
        except Exception:
            qr_label.config(image="", text=payload, fg=TEXT2, font=FONT_MONO, wraplength=470, justify="left")
        qr_label.pack(anchor="w", padx=14, pady=(2, 6))
        qr_holder["shown"] = True
        qr_btn.config(text="隐藏配对二维码")

    qr_btn = tk.Button(pair, text="显示配对二维码", command=toggle_qr,
                       bg=SURFACE_HI, fg=TEXT1, font=FONT, relief="flat")
    qr_btn.pack(anchor="w", padx=14, pady=(2, 12))

    # start/stop
    state = {"thread": None, "cancel": None, "error": ""}
    btn_var = tk.StringVar(value="启动服务")
    def toggle_service():
        if state["thread"] is None:
            bridge.output_device = name_to_idx.get(out_combo.get(), bridge.output_device)
            bridge.input_device = name_to_idx.get(in_combo.get(), bridge.input_device)
            cfg["paired_phones"] = bridge.paired_phones
            cancel = _threading.Event()
            state["cancel"], state["error"] = cancel, ""
            def service():
                try:
                    bridge.run(cancel)
                except (Exception, SystemExit) as e:
                    state["error"] = str(e) or type(e).__name__
            state["thread"] = _threading.Thread(target=service, daemon=True)
            state["thread"].start()
            btn_var.set("停止服务")
            out_combo.config(state="disabled"); in_combo.config(state="disabled")
        else:
            state["cancel"].set()
            bridge.stop()
            btn_var.set("正在停止…")
            service_button.config(state="disabled")
    service_button = tk.Button(root, textvariable=btn_var, command=toggle_service,
                               bg=ACCENT, fg=ON_ACCENT, font=FONT_B, relief="flat", height=2)
    service_button.pack(fill="x", padx=16)
    tk.Label(root, text="服务运行中 · 本机 IP 供手机手动连接时填写",
             bg=BG, fg=TEXT3, font=FONT).pack(pady=(6, 0))

    rtt_history = []
    def poll():
        if state["thread"] is not None and not state["thread"].is_alive():
            state["thread"] = None
            btn_var.set("启动服务")
            service_button.config(state="normal")
            out_combo.config(state="readonly"); in_combo.config(state="readonly")
        code, valid = pair_code_fn()
        remain = int(float(cfg.get("pair_code_expires", 0)) - time.time())
        code_var.set(f"配对码 {code}" + (f"（剩 {max(0, remain) // 60} 分钟）" if valid else ""))
        if bridge.awaiting_verify and not verify_row.winfo_ismapped():
            verify_row.pack(anchor="w", padx=14, pady=(2, 6), before=qr_btn)
        elif not bridge.awaiting_verify:
            verify_row.pack_forget()
        if bridge.last_verify_code:
            verify_var.set(f"核对验证码 {bridge.last_verify_code}（与手机上一致再确认 · {bridge.last_pair_phone}）")
        s = bridge.stats
        if bridge.connected:
            status_var.set("● 已连接手机")
            hero_title.config(text=f"已连接手机 · {bridge.peer_name}")
            hero_sub.config(text=f"{bridge.peer[0] if bridge.peer else ''} · {RATE_HZ[bridge.rate_code]} Hz")
            if s.rtt_ms >= 0:
                word = "流畅" if s.rtt_ms < 30 else ("一般" if s.rtt_ms <= 80 else "偏高")
                color = ACCENT if s.rtt_ms < 30 else (WARN if s.rtt_ms <= 80 else ERROR)
                badge_var.set(f"{s.rtt_ms:.0f} ms · {word}")
                badge.config(fg=color)
                rtt_history.append(s.rtt_ms)
                rtt_history[:] = rtt_history[-60:]
            stats_var.set(f"丢包 {s.loss_pct:.1f}% · 抖动 {s.jitter_ms:.1f} ms · 缓冲 {bridge.jb.target_ms} ms · 发 {s.tx} / 收 {s.rx}")
        elif state["thread"] is not None:
            status_var.set("● 等待手机连接")
            hero_title.config(text="等待手机…")
            ips = []
            try:
                ips = [i[4][0] for i in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET)]
                ips = sorted(set(x for x in ips if not x.startswith("127.")))
            except OSError:
                pass
            hero_sub.config(text="在手机上打开声音接力，点「开始搜索」即可自动找到这台电脑" +
                                 (f"\n本机 IP：{'、'.join(ips)}" if ips else ""))
            badge_var.set("-- ms"); badge.config(fg=TEXT2)
        else:
            error = state["error"]
            status_var.set("● 启动失败" if error else "● 未启动")
            hero_title.config(text="服务启动失败" if error else "服务未启动")
            hero_sub.config(text=error or "选择设备后点击「启动服务」。")
            badge_var.set("-- ms")
            stats_var.set("丢包 --% · 抖动 -- ms · 缓冲 -- ms")
            rtt_history.clear()
        # sparkline (last 60 s of RTT)
        spark.delete("all")
        if len(rtt_history) >= 2:
            maxv = max(50.0, max(rtt_history) * 1.2)
            pts = []
            for i, v in enumerate(rtt_history):
                x = 6 + i * (468 / 59)
                y = 50 - (v / maxv) * 44
                pts.extend([x, y])
            spark.create_line(*pts, fill=ACCENT, width=2)
        root.after(500, poll)
    poll()

    def on_close():
        if state["cancel"] is not None:
            state["cancel"].set()
        bridge.stop()
        root.destroy()
    root.protocol("WM_DELETE_WINDOW", on_close)
    root.mainloop()
    return 0


if __name__ == "__main__":
    sys.exit(main())
