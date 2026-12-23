"""Stage only the same bytes examined by check_wdk, never an installable package."""
import hashlib
import json
from pathlib import Path
import re
import struct

NAMES = ("SimpleAudioSample.inf", "simpleaudiosample.sys", "SimpleAudioSample.cat")
REPOSITORY = "Qiguiqiang/listalk"
REF = "refs/heads/qa/experimental-devices"
MODES = ("/w", "/h")
KIT = "10.0.26100.0"


def validate_dispatch(env, head):
    if not (env.get("GITHUB_EVENT_NAME") == "workflow_dispatch" and
            env.get("GITHUB_REPOSITORY", "").lower() == REPOSITORY.lower() and
            env.get("GITHUB_REF") == REF and env.get("LISTALK_LAB_HANDOFF") == "true" and
            env.get("GITHUB_RUN_ATTEMPT") == "1"):
        raise ValueError("Handoff requires an explicit first-attempt manual dispatch of the QA branch")
    sha, run = env.get("GITHUB_SHA", ""), env.get("GITHUB_RUN_ID", "")
    if not re.fullmatch(r"[0-9a-f]{40}", sha) or sha != head or not re.fullmatch(r"[1-9][0-9]*", run):
        raise ValueError("Missing or mismatched source checkout/run identity")
    return sha, run


def check_amd64_sys(blob):
    # OS image documented by Microsoft PE/COFF. Only AMD64 PE32+; subsystem
    # NATIVE. An embedded Authenticode certificate table must be absent.
    if len(blob) < 64 or blob[:2] != b"MZ":
        raise ValueError("Invalid driver image")
    pe = struct.unpack_from("<I", blob, 0x3c)[0]
    opt = pe + 24
    if pe < 64 or opt + 152 > len(blob) or blob[pe:pe+4] != b"PE\0\0":
        raise ValueError("Invalid PE header")
    if (struct.unpack_from("<H", blob, pe+4)[0] != 0x8664 or
        struct.unpack_from("<H", blob, pe+20)[0] < 152 or
        struct.unpack_from("<H", blob, opt)[0] != 0x20b or
        struct.unpack_from("<H", blob, opt+68)[0] != 1 or
        struct.unpack_from("<I", blob, opt+108)[0] < 5 or
        blob[opt+144:opt+152] != bytes(8)):
        raise ValueError("Expected unsigned native AMD64 PE32+ from SignMode=Off")


def stage(pkg, hashes, dest, env, head, passed_modes):
    sha, run = validate_dispatch(env, head)
    if tuple(passed_modes) != MODES or set(hashes) != set(NAMES):
        raise ValueError("Both packaged-INF gates and exact three-member inventory required")
    blobs = {}
    for name in NAMES:
        path = pkg / name
        if path.is_symlink() or not path.is_file():
            raise ValueError(f"Missing regular WDK output: {name}")
        data = path.read_bytes()
        if not data or hashlib.sha256(data).hexdigest() != hashes[name]:
            raise ValueError(f"WDK output changed during verification: {name}")
        blobs[name] = data

    data = blobs[NAMES[0]]
    inf = data.decode("utf-16" if data.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig")
    # Check actual StampInf attributes, not the sample's source DriverVer.
    inf = "\n".join(line.split(";", 1)[0].strip() for line in inf.splitlines())
    version = re.findall(r"(?im)^DriverVer\s*=\s*(\d{1,2}/\d{1,2}/\d{4})\s*,\s*(\d+(?:\.\d+){3})$", inf)
    if (len(version) != 1 or not re.search(r"(?im)^%[^%\n]+%\s*=\s*[^,\n]+,\s*ROOT\\LisTalkAudio$", inf)
        or not re.search(r"(?im)^\[[^\]\n]+\.NTamd64\.10\.0\.\.\.22000\]$", inf)
        or not re.search(r"(?im)^CatalogFile\s*=\s*SimpleAudioSample\.cat$", inf)):
        raise ValueError("Unexpected INF version, catalog, hardware ID, architecture or minimum build")
    check_amd64_sys(blobs[NAMES[1]])

    dest.mkdir(exist_ok=False)  # never mix in stale artifacts from previous runs
    records = []
    for name, data in blobs.items():
        target = name + ".unsigned"
        (dest / target).write_bytes(data)
        records.append({"originalName": name, "stagedName": target, "bytes": len(data), "sha256": hashes[name]})
    manifest = {
        "schema": 1, "status": "Unsigned lab inputs only; not installable or certified",
        "sourceRepository": REPOSITORY, "sourceRef": REF, "sourceCommit": sha,
        "sourceURL": f"https://github.com/{REPOSITORY}/commit/{sha}",
        "runURL": f"https://github.com/{REPOSITORY}/actions/runs/{run}/attempts/1",
        "runID": run, "runAttempt": 1, "wdkBuild": KIT, "msbuildSignMode": "Off",
        "architecture": "AMD64", "hardwareID": r"ROOT\LisTalkAudio", "minimumINFBuild": 22000,
        "stampedDriverDate": version[0][0], "stampedDriverVersion": version[0][1],
        "infVerif": {m: {"invalidControlRejected": True, "packagedInfPassed": True} for m in MODES},
        "submittedToPartnerCenter": False, "hlkCertified": False, "files": records,
    }
    (dest / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    (dest / "READ-FIRST.txt").write_text(
        "UNSIGNED LAB INPUTS ONLY. Do not install, publish, serve by auto-update or change Windows security.\n"
        "Not an HLK submission (.hlkx), attestation CAB, Microsoft-signed package, or retail release.\n"
        "For authorized lab staff only: compare every byte length and SHA-256 with the job and manifest.\n"
        "Use the original filenames in controlled lab staging. Date and DriverVer are from this exact build.\n"
        "No testing on Windows hardware, Partner Center submission, or Microsoft approval is implied.\n",
        encoding="utf-8")
