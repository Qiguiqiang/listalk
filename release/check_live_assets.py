"""Check actual published bytes, never run or redistribute them."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        live = json.loads((ROOT / "update.json").read_text(encoding="utf-8"))
        for side, prefix, suffix in (("android", "Android", "apk"), ("windows", "Setup", "exe")):
            version = live[side]["version"]
            import re
            if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
                raise ValueError("Invalid manifest version")
            name = f"LisTalk-{prefix}-v{version}.{suffix}"
            url = f"https://github.com/Qiguiqiang/listalk/releases/download/v{version}/{name}"
            if live[side]["url"] != url:
                raise ValueError("Unexpected release origin/path")
            subprocess.run(["curl", "--proto", "=https", "--proto-redir", "=https", "-fsSL",
                            "--max-time", "240", "--retry", "2", url, "-o", str(Path(tmp)/name)], check=True)
        subprocess.run([sys.executable, str(ROOT / "tools/check_protocol_consistency.py"),
                        "--artifact-dir", tmp, "--require-release-artifacts"], check=True)
