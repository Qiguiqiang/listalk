#!/usr/bin/env python3
"""Regress version-dependent filename, absent artifacts and SHA-256 gate."""
import hashlib
import tempfile
from pathlib import Path
import check_protocol_consistency as checks


def main():
    version = "9.8.7"  # deliberately differs from the current published version
    payload = b"local dummy artifact, never installed"
    for side, suffix in (("android", "Android-v9.8.7.apk"), ("windows", "Setup-v9.8.7.exe")):
        filename = f"LisTalk-{suffix}"
        entry = {"version": version, "url": f"https://example.invalid/{filename}",
                 "sha256": hashlib.sha256(payload).hexdigest()}
        with tempfile.TemporaryDirectory() as directory:
            checks.FAILURES.clear(); checks.WARNINGS.clear()
            checks.check_release_artifact(side, entry, version, directory)
            assert not checks.FAILURES and len(checks.WARNINGS) == 1
            checks.check_release_artifact(side, entry, version, directory, required=True)
            assert len(checks.FAILURES) == 1
            checks.FAILURES.clear(); checks.WARNINGS.clear()
            path = Path(directory) / filename
            path.write_bytes(payload)
            checks.check_release_artifact(side, entry, version, directory, required=True)
            assert not checks.FAILURES and not checks.WARNINGS
            path.write_bytes(payload + b"changed")
            checks.check_release_artifact(side, entry, version, directory, required=True)
            assert len(checks.FAILURES) == 1
            checks.FAILURES.clear()
            checks.check_release_artifact(side, {**entry, "url": "https://example.invalid/old.exe"}, version, directory)
            assert len(checks.FAILURES) == 1
            checks.FAILURES.clear()
            checks.check_release_artifact(side, {**entry, "sha256": ""}, version, directory)
            assert len(checks.FAILURES) == 1
    print("RELEASE ARTIFACT TESTS ALL PASSED")


if __name__ == "__main__":
    main()
