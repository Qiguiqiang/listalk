"""Product regressions for the Python PC peer; no microphone/speaker required.
Run: python3 pc/test_protocol_product.py
Set KOTLINC=/path/to/kotlinc for the optional real Kotlin ↔ Python UDP test.
"""
import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import phone_audio_pc as pab
from test_phone import Phone


class FakeSoundDevice:
    # Same labels the bundled Linux setup uses, deliberately in the least
    # favourable enumeration order. An entry is not interchangeable by name.
    entries = [
        ("PhoneAudioBridge-Speaker", 0, 1),
        ("Monitor of PhoneAudioBridge-Mic", 1, 0),
        ("PhoneAudioBridge-Mic", 0, 1),
        ("Monitor of PhoneAudioBridge-Speaker", 1, 0),
    ]
    default = SimpleNamespace(device=(1, 0))

    def query_devices(self):
        return [dict(name=n, max_input_channels=i, max_output_channels=o,
                     default_samplerate=48000, hostapi=0) for n, i, o in self.entries]

    def query_hostapis(self, _idx):
        return {"name": "Fixture API"}


class ProductRegression(unittest.TestCase):
    def test_directional_selection(self):
        sd = FakeSoundDevice()
        self.assertEqual(pab.pick_device(sd, "output")[0], 2)
        self.assertEqual(pab.pick_device(sd, "input")[0], 3)
        with self.assertRaises(SystemExit):
            pab.pick_device(sd, "output", 1)
        # Explicit selections still override the heuristic for a matching direction.
        self.assertEqual(pab.pick_device(sd, "input", 1)[0], 1)

    def test_initial_reorder_gap_and_pause(self):
        jb = pab.JitterBuffer()
        jb.target_ms = 20
        jb.push(21, b"b")
        jb.push(20, b"a")
        self.assertEqual([jb.pop(), jb.pop()], [b"a", b"b"])
        for _ in range(50):
            self.assertIsNone(jb.pop())
        jb.push(22, b"c")
        self.assertIsNone(jb.pop())
        jb.push(24, b"e")
        self.assertEqual([jb.pop(), jb.pop(), jb.pop()], [b"c", None, b"e"])

    def test_audio_loop_clock_writes_actual_silence(self):
        import numpy as np
        bridge = pab.Bridge()
        bridge.connected = bridge.running = True
        bridge.jb.target_ms = 20
        def push(seq):
            bridge.jb.push(seq, np.full(480, seq, dtype=np.int16).tobytes())
        push(10); push(12)
        writes = []
        class Stream:
            def start(self): pass
            def stop(self): pass
            def close(self): pass
            def write(self, arr):
                assert len(arr) == 480 and np.all(arr == arr[0])
                writes.append(int(arr[0]))
                if len(writes) == 4:
                    push(13); push(14)
                if len(writes) >= 6:
                    bridge.running = False
        sd = SimpleNamespace(OutputStream=lambda **kw: Stream())
        with patch.object(pab.time, "sleep", side_effect=AssertionError("busy poll on missing audio")):
            bridge._playout_loop(sd)
        self.assertEqual(writes, [10, 0, 12, 0, 13, 14])

    def test_config_is_private_whole_and_recoverable(self):
        cfg = {"token": "qa-private-token", "pair_code": "155551", "paired_phones": {"qa-phone": {}}}
        with tempfile.TemporaryDirectory() as d, contextlib.redirect_stdout(io.StringIO()) as out:
            path = Path(d) / "settings.json"
            self.assertEqual(pab.load_config(path), {})
            pab.save_config(path, cfg)
            self.assertEqual(pab.load_config(path), cfg)
            if os.name == "posix":
                self.assertEqual(path.stat().st_mode & 0o077, 0)
            old = path.read_bytes()
            with self.assertRaises(TypeError):
                pab.save_config(path, {"bad": object()})
            self.assertEqual(path.read_bytes(), old)
            self.assertEqual(list(Path(d).iterdir()), [path])
            for secret in ("qa-private-token", "155551", "qa-phone"):
                self.assertNotIn(secret, out.getvalue())

    def test_cli_honours_saved_port_without_printing_credentials(self):
        with tempfile.TemporaryDirectory() as d, patch.dict(sys.modules, {"sounddevice": FakeSoundDevice()}):
            cfg = Path(d) / "settings.json"
            cfg.write_text(json.dumps({"port": 49771, "token":"qa-private-token"}))
            seen = []
            with patch.object(pab.Bridge, "run", lambda self: seen.append(self.port)), contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(pab.main(["--config", str(cfg)]), 0)
                self.assertEqual(pab.main(["--config", str(cfg), "--port", "49666"]), 0)
            self.assertEqual(seen, [49771, 49666])
            self.assertNotIn("qa-private-token", out.getvalue())
            self.assertNotIn(pab.load_config(cfg)["pair_code"], out.getvalue())
            cfg.write_text('{"partial":')
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(pab.main(["--config", str(cfg)]), 2)
            self.assertEqual(cfg.read_text(), '{"partial":')

    def test_no_devices_does_not_bind_or_advertise(self):
        bridge = pab.Bridge()
        with patch.dict(sys.modules, {"sounddevice": FakeSoundDevice()}), \
             patch.object(pab, "pick_device", side_effect=SystemExit("no input")), \
             patch.object(pab.socket, "socket") as new_socket, \
             patch.object(threading.Thread, "start") as start_thread:
            with self.assertRaises(SystemExit):
                bridge.run()
            new_socket.assert_not_called()
            start_thread.assert_not_called()
            self.assertFalse(bridge.running)

    def test_engine_stops_and_can_restart_cleanly(self):
        bridge = pab.Bridge(port=0)
        seen = []
        def worker():
            if threading.current_thread().name == "beacon":
                seen.append(bridge.sock.getsockname())
                bridge.stop()
        with patch.dict(sys.modules, {"sounddevice": FakeSoundDevice()}), \
             patch.object(bridge, "_beacon_loop", side_effect=worker), \
             patch.object(bridge, "_recv_loop", side_effect=worker), \
             patch.object(bridge, "_adapt_loop", side_effect=worker), \
             patch.object(bridge, "_capture_loop", side_effect=lambda _: worker()), \
             patch.object(bridge, "_playout_loop", side_effect=lambda _: worker()):
            for _ in range(2):
                bridge.run()
                self.assertFalse(bridge.connected)
                self.assertFalse(any(t.is_alive() for t in bridge._workers))
                self.assertEqual(bridge.sock.fileno(), -1)
            self.assertEqual(len(seen), 2)

    def test_pairing_persistence_failure_then_retry(self):
        # A legitimate user pairs while their config volume is read-only.
        failing = [True]
        def persist():
            if failing[0]:
                raise PermissionError("QA test config is read only")
        bridge = pab.Bridge(device_id="qa-pc", token="qa-only", pair_code_fn=lambda: ("123456", True),
                            on_state_save=persist)
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as phone:
            server.bind(("127.0.0.1", 0)); server.settimeout(.05)
            phone.bind(("127.0.0.1", 0)); phone.settimeout(2)
            server_addr = server.getsockname()
            bridge.sock = server; bridge.running = True
            worker = threading.Thread(target=bridge._recv_loop, daemon=True)
            worker.start()
            try:
                def scan(line): return {"name":"Local QA","deviceId":"qa-phone","rate":48000,"qrProof":line.prove("qa-only","phone")}
                line = Phone(phone, server_addr); line.hello(scan(line))
                phone.sendto(pab.pack_packet(pab.TYPE_DISCOVER), server_addr)
                self.assertEqual(pab.unpack_packet(phone.recv(4096))[0]["type"], pab.TYPE_DISCOVER_RESP)
                self.assertFalse(bridge.connected)
                self.assertEqual(bridge.paired_phones, {})
                failing[0] = False
                line.hello(scan(line))
                header, ack = line.recv()
                self.assertEqual(header["type"], pab.TYPE_HELLO_ACK)
                self.assertTrue(line.proven("qa-only", "pc", json.loads(ack)["proof"]))
                self.assertTrue(bridge.connected and not bridge.awaiting_verify)
                failing[0] = True
                back = Phone(phone, server_addr)
                back.hello({"name":"Local QA","deviceId":"qa-phone","rate":48000,"proof":back.prove(line.pair_key,"phone")})
                self.assertEqual(back.recv()[0]["type"], pab.TYPE_HELLO_ACK)
                self.assertTrue(worker.is_alive())
            finally:
                bridge.running = False
                worker.join(1)

    def test_video_capture_requires_optin_and_preserves_repeated_config(self):
        import base64
        with tempfile.TemporaryDirectory() as d:
            csd = b"qa-config"
            config = json.dumps({"codec": "h264", "width":640, "height":480, "fps":30,
                                 "csd":base64.b64encode(csd).decode()}).encode()
            for record in (False, True):
                b = pab.Bridge(device_id="qa-pc", token="qa-only", pair_code_fn=lambda: ("123456", True),
                               record_video_dir=d if record else None)
                with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as srv, socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as ph:
                    srv.bind(("127.0.0.1",0)); srv.settimeout(.05); ph.settimeout(2)
                    dst = srv.getsockname()
                    def send(k, payload=b""): line.send(k, payload)
                    def barrier():
                        ph.sendto(pab.pack_packet(pab.TYPE_DISCOVER),dst)
                        self.assertEqual(pab.unpack_packet(ph.recv(4096))[0]["type"],pab.TYPE_DISCOVER_RESP)
                    def frag(fid, idx, count, data):
                        send(pab.TYPE_VIDEO_DATA,pab.VideoReassembler.SUBHEADER.pack(fid,idx,count,0,0)+data)
                    b.running = True; b.sock = srv
                    w = threading.Thread(target=b._recv_loop,daemon=True); w.start()
                    try:
                        line = Phone(ph, dst)
                        line.hello({"deviceId":"demo","qrProof":line.prove("qa-only","phone"),"caps":["video1"]})
                        header, ack = line.recv()
                        self.assertEqual(header["type"],pab.TYPE_HELLO_ACK)
                        self.assertEqual("video1" in json.loads(ack)["caps"],record)
                        send(pab.TYPE_VIDEO_CONFIG,config)
                        frag(0,1,2,b"B")
                        send(pab.TYPE_VIDEO_CONFIG,config)  # between parts of one frame
                        frag(0,0,2,b"A")
                        send(pab.TYPE_VIDEO_CONFIG,config)  # after complete frame
                        frag(1,0,1,b"C")
                        send(pab.TYPE_VIDEO_CTRL,b'{"action":"state","streaming":false}')
                        barrier()
                        self.assertEqual([x.read_bytes() for x in Path(d).glob("*.h264")],
                                         [csd+b"ABC"] if record else [])
                        if record:
                            send(pab.TYPE_VIDEO_CONFIG,config)
                            frag(0,0,1,b"D")
                            send(pab.TYPE_BYE);barrier()
                            self.assertCountEqual([x.read_bytes() for x in Path(d).glob("*.h264")],
                                                  [csd+b"ABC",csd+b"D"])
                    finally:
                        b.running=False; w.join(1)

    @unittest.skipUnless(os.environ.get("KOTLINC") or shutil.which("kotlinc"), "Kotlin compiler not configured")
    def test_kotlin_to_live_python_peer(self):
        root = Path(__file__).resolve().parents[1]
        kotlin = os.environ.get("KOTLINC") or shutil.which("kotlinc")
        jsonjar = str(root / "tools/json-20231013.jar")
        with tempfile.TemporaryDirectory() as td:
            jar = str(Path(td) / "peer.jar")
            subprocess.run([kotlin, str(root / "app/src/main/java/com/qi/phoneaudiobridge/Protocol.kt"),
                            str(root / "app/src/main/java/com/qi/phoneaudiobridge/SecureChannel.kt"),
                            str(root / "tools/TestPythonPeer.kt"), "-classpath", jsonjar, "-include-runtime", "-d", jar],
                           check=True, timeout=180)
            bridge = pab.Bridge(device_id="qa-pc", token="qa-only", pair_code_fn=lambda: ("123456", True))
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                sock.bind(("127.0.0.1", 0)); sock.settimeout(0.05)
                bridge.sock = sock; bridge.running = True
                worker = threading.Thread(target=bridge._recv_loop, daemon=True)
                worker.start()
                try:
                    phone = subprocess.Popen(["java", "-cp", jar + os.pathsep + jsonjar, "TestPythonPeerKt", str(sock.getsockname()[1])],
                                             stdout=subprocess.PIPE, text=True)
                    for line in phone.stdout:
                        print(line, end="")
                        if line.startswith("CODE "):
                            self.assertEqual(line.split()[1], bridge.last_verify_code)
                            time.sleep(.15)
                            self.assertEqual((bridge.stats.rx, bridge.paired_phones), (0, {}))
                            bridge.confirm_verify()
                    self.assertEqual(phone.wait(15), 0)
                    self.assertEqual(bridge.stats.rx, 3)
                    self.assertFalse(bridge.connected)
                finally:
                    bridge.running = False
                    worker.join(1)
                self.assertFalse(worker.is_alive())


if __name__ == "__main__":
    unittest.main(verbosity=2)
