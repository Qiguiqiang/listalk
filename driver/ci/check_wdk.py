"""WDK 26100 x64 compile + independent INF validation. Never sign/install/publish."""
from pathlib import Path
from lab_handoff import KIT, MODES, NAMES, stage
import hashlib
import os
import re
import shutil
import subprocess
import sys
import tempfile

REPO = Path(__file__).resolve().parents[2]
SAMPLE = REPO / "driver" / "src" / "SimpleAudioSample"
INTERNAL = re.compile(r"INF verification exception|validation failed to execute|unable to load DLL|unhandled exception", re.I)
BUILD_ERROR = re.compile(r":\s*(?:fatal\s+)?error(?:\s+[a-z0-9]+)?\s*:", re.I)
VERDICT = re.compile(r"\bINF is VALID\b", re.I)
INVALID = re.compile(r"\bINF is NOT VALID\b", re.I)


def decode(raw):
    if raw.startswith((b"\xff\xfe", b"\xfe\xff")): return raw.decode("utf-16")
    if b"\0" in raw[:128]: return raw.decode("utf-16-le", errors="replace")
    return raw.decode("utf-8-sig", errors="replace")


def kernel_build_ok(code, log):
    return code == 0 and bool(log.strip()) and not (INTERNAL.search(log) or BUILD_ERROR.search(log))


def verifier_ok(code, log):
    return code == 0 and bool(VERDICT.search(log)) and not (INVALID.search(log) or INTERNAL.search(log) or BUILD_ERROR.search(log))


def run(args, cwd, env):
    print("RUN:", subprocess.list2cmdline(list(map(str, args))), flush=True)
    p = subprocess.run(list(map(str, args)), cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    output = decode(p.stdout)
    print(output, flush=True)
    print("exit:", p.returncode, flush=True)
    return p.returncode, output


def require_file(p):
    if not p.is_file() or p.stat().st_size == 0: raise RuntimeError(f"Required file missing/empty: {p}")
    return p


def main():
    if os.name != "nt": raise RuntimeError("requires a Windows WDK runner")
    sys.stdout.reconfigure(errors="replace")
    root = Path(os.environ["ProgramFiles(x86)"]) / "Windows Kits" / "10"
    buildbin = root / "build" / KIT / "bin"
    tool = require_file(root / "Tools" / KIT / "x64" / "InfVerif.exe")
    require_file(buildbin / "x64" / "InfVerif.dll")
    require_file(buildbin / "x64" / "InfVerifHlk.dll")
    ms = shutil.which("msbuild.exe")
    if not ms or Path(ms).parent.name.lower() != "amd64":
        raise RuntimeError(f"x64 MSBuild required, got {ms!r}")
    print(f"WDK {KIT}; verifier={tool}; native DLLs={buildbin / 'x64'}")
    env = os.environ.copy()
    # The WDK managed task loads x64\\InfVerif.dll using a relative import.
    # Search only trusted kit locations before the normal Windows system path.
    env["PATH"] = os.pathsep.join(map(str, [buildbin / "x64", buildbin, tool.parent, env["PATH"]]))
    rc, log = run([ms, SAMPLE / "SimpleAudioSample.sln", "/t:Rebuild", "/p:Configuration=Release",
                   "/p:Platform=x64", "/p:SignMode=Off", "/m", "/nr:false", "/nologo", "/v:minimal"], buildbin, env)
    # Inf2Cat can succeed after MSBuild printed an actual InfVerif DLL exception.
    problems = [] if kernel_build_ok(rc, log) else ["MSBuild reported failure/exception (even if exit 0)"]
    if rc: raise RuntimeError("; ".join(problems))
    pkg = SAMPLE / "x64" / "Release" / "package"
    inf = require_file(pkg / "SimpleAudioSample.inf")
    hashes = {}
    for name in NAMES:
        member = require_file(pkg / name)
        hashes[name] = hashlib.sha256(member.read_bytes()).hexdigest()
        print(f"{name} {member.stat().st_size} bytes SHA256={hashes[name]}")
    passed_modes = []
    with tempfile.TemporaryDirectory() as tmp:
        # A short INF with a missing mandatory [Version] is never installed.
        # Verify the native checker actually rejects input, not just its presence.
        bad = Path(tmp) / "InvalidControl.inf"
        bad.write_text("; negative control: intentionally no Version section\r\n", encoding="ascii")
        for mode in MODES:
            # /w mirrors DriverTargetPlatform=Windows Driver; /h checks WHQL rules
            # for this exact WDK, NOT a dashboard signature or hardware acceptance.
            nrc, nlog = run([tool, "/v", mode, bad], tool.parent, env)
            if nrc == 0 or not INVALID.search(nlog) or INTERNAL.search(nlog) or VERDICT.search(nlog):
                problems.append(f"{mode}: negative control did not give a real invalid verdict (exit {nrc})")
            arc, alog = run([tool, "/v", mode, inf], tool.parent, env)
            if not verifier_ok(arc, alog):
                problems.append(f"{mode}: packaged INF lacked a clean valid verdict (exit {arc})")
            if not problems: passed_modes.append(mode)
    if problems: raise RuntimeError("; ".join(problems))
    if os.environ.get("LISTALK_LAB_HANDOFF") == "true":
        head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip()
        stage(pkg, hashes, Path(os.environ["RUNNER_TEMP"]) / "listalk-lab-only",
              os.environ, head, passed_modes)
        print("Staged unsigned lab input bytes, hashes and source provenance (not a release).")
    print("PASS: x64 WDK compilation + packaged INF validated (/w, /h); not signed or installed.")


if __name__ == "__main__": main()
