"""Offline handoff tests; no genuine driver, WDK, signers, or device used here."""
import hashlib
import json
from pathlib import Path
import struct
import tempfile
import unittest

from lab_handoff import stage, MODES, NAMES, REF, REPOSITORY, validate_dispatch


class Handoff(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name)
        self.src = self.base / "package"
        self.src.mkdir()
        self.dest = self.base / "handoff"
        self.sha = "d" * 40
        self.env = dict(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF=REF,
                        GITHUB_REPOSITORY=REPOSITORY, LISTALK_LAB_HANDOFF="true",
                        GITHUB_SHA=self.sha, GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1")
        # Mirror StampInf substitutions in the real project INX (do not handwrite a different INF).
        inx = Path(__file__).resolve().parents[1] / "src/SimpleAudioSample/Source/Main/SimpleAudioSample.inx"
        self.inf = inx.read_text(encoding="utf-16").replace("$ARCH$", "amd64").replace("3.0.0.0", "15.39.1.157")
        (self.src / NAMES[0]).write_text(self.inf, encoding="utf-16")
        pe = bytearray(512)
        pe[:2] = b"MZ"
        struct.pack_into("<I", pe, 0x3c, 64)
        pe[64:68] = b"PE\0\0"
        for off, value in [(68, 0x8664), (84, 240), (88, 0x20b), (156, 1)]:
            struct.pack_into("<H", pe, off, value)
        struct.pack_into("<I", pe, 196, 16)
        (self.src / NAMES[1]).write_bytes(pe)
        (self.src / NAMES[2]).write_bytes(b"synthetic catalog placeholder")
        self.hashes = self.digest()

    def digest(self):
        return {n: hashlib.sha256((self.src / n).read_bytes()).hexdigest() for n in NAMES}

    def do(self, modes=MODES):
        stage(self.src, self.hashes, self.dest, self.env, self.sha, modes)

    def test_exact_allowlist_provenance_and_unmodified_bytes(self):
        (self.src / "DO-NOT-EXPORT.pfx").write_bytes(b"synthetic decoy")
        (self.src / "debug.pdb").write_bytes(b"synthetic decoy")
        self.do()
        manifest = json.loads((self.dest / "manifest.json").read_text())
        self.assertEqual(manifest["sourceCommit"], self.sha)
        self.assertEqual(manifest["stampedDriverVersion"], "15.39.1.157")
        self.assertEqual(manifest["infVerif"], {m: {"invalidControlRejected": True, "packagedInfPassed": True} for m in MODES})
        self.assertFalse(manifest["hlkCertified"])
        self.assertEqual(set(p.name for p in self.dest.iterdir()),
                         {"manifest.json", "READ-FIRST.txt"} | {n+".unsigned" for n in NAMES})
        for f in manifest["files"]:
            blob = (self.dest / f["stagedName"]).read_bytes()
            self.assertEqual(blob, (self.src / f["originalName"]).read_bytes())
            self.assertEqual(f["sha256"], hashlib.sha256(blob).hexdigest())
            self.assertEqual(f["bytes"], len(blob))

    def test_no_push_default_tag_main_fork_rerun_or_fake_checkout(self):
        failures = {"GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/heads/main",
                    "GITHUB_REPOSITORY": "other/listalk", "LISTALK_LAB_HANDOFF": "false",
                    "GITHUB_SHA": "e"*40, "GITHUB_RUN_ATTEMPT": "2", "GITHUB_RUN_ID": "abc"}
        for key, value in failures.items():
            with self.subTest(key=key), self.assertRaises(ValueError):
                validate_dispatch(dict(self.env, **{key:value}), self.sha)
        with self.assertRaises(ValueError):
            validate_dispatch(dict(self.env, GITHUB_REF="refs/tags/v3"), self.sha)

    def test_gate_and_stale_hash(self):
        with self.assertRaises(ValueError): self.do(modes=("/w",))
        self.hashes["extra"] = "0" * 64
        with self.assertRaises(ValueError): self.do()
        del self.hashes["extra"]
        for name in NAMES:
            p = self.src / name
            raw = p.read_bytes()
            p.write_bytes(raw + b"changed")
            with self.subTest(name=name), self.assertRaises(ValueError): self.do()
            p.write_bytes(raw)
        self.assertFalse(self.dest.exists())

    def test_refuse_missing_or_wrong_identity_or_architecture(self):
        p = self.src / NAMES[0]
        for before, after in [(r"ROOT\LisTalkAudio", r"ROOT\Other"), ("NTamd64.", "NTarm64."),
                              ("SimpleAudioSample.cat", "Other.cat"), ("DriverVer", "NoVersion")]:
            p.write_text(self.inf.replace(before, after), encoding="utf-16")
            self.hashes = self.digest()
            with self.subTest(before=before), self.assertRaises(ValueError): self.do()
        p.unlink()
        with self.assertRaises(ValueError): self.do()
        self.assertFalse(self.dest.exists())

    def test_invalid_pe_embedded_cert_or_stale_destination(self):
        p = self.src / NAMES[1]
        original = p.read_bytes()
        for offset in (0, 64, 68, 84, 88, 156, 196, 232):
            b = bytearray(original)
            b[offset] = 0 if b[offset] else 1
            p.write_bytes(b)
            self.hashes = self.digest()
            with self.subTest(offset=offset), self.assertRaises(ValueError): self.do()
        p.write_bytes(original)
        self.hashes = self.digest()
        self.dest.mkdir()
        with self.assertRaises(FileExistsError): self.do()


if __name__ == "__main__": unittest.main()
