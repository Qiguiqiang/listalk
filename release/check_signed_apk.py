"""Read-only check for a locally signed APK. Never accesses a keystore.
python release/check_signed_apk.py OLD.apk UNSIGNED.apk SIGNED.apk 2.3.3 233 BUILD_TOOLS_DIR
Unsigned bytes MUST come from the approved candidate; keep that candidate's identity separately.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
from zipfile import ZipFile
from stage_version import ROOT, version
from verify_candidate import appmeta, cert, require, run, sha

OLD_232_CERT = '37e75d5cfdda006960ddab8ed150c5920a27d725e433ffaf1cedbe2021a02a69'
SIG_FILE = re.compile(r'META-INF/(?:MANIFEST\.MF|[A-Za-z0-9_-]{1,8}\.(?:RSA|DSA|EC|SF))', re.I)

def entries(path, signed):
    with ZipFile(path) as z:
        names = z.namelist()
        require(len(names) == len(set(names)), 'ambiguous duplicate APK entries')
        data = {}
        for name in names:
            if SIG_FILE.fullmatch(name):
                require(signed, 'expected an unsigned candidate without JAR signature files')
                continue
            with z.open(name) as f:
                h = hashlib.sha256()
                for data_chunk in iter(lambda: f.read(1024 * 1024), b''):
                    h.update(data_chunk)
                data[name] = h.digest()
        require({'classes.dex', 'AndroidManifest.xml', 'resources.arsc'} <= data.keys(), 'missing APK data')
        return data

def check(old, unsigned, signed, v, code, bt):
    live = json.loads((ROOT / 'update.json').read_text('utf-8'))['android']
    require(version(v) > version(live['version']), 'version must increase')
    require(sha(old) == live['sha256'].lower(), 'old APK hash mismatch')
    baseline = cert(bt, old)
    if live['version'] == '2.3.2':
        require(baseline == OLD_232_CERT, 'changed v2.3.2 signing identity')
    require(cert(bt, signed) == baseline, 'signer differs from live APK')
    before, _ = appmeta(bt, old)
    after, debug = appmeta(bt, signed)
    require(before['versionName'] == live['version'] and after['versionName'] == v and
            int(after['versionCode']) == code and int(before['versionCode']) < code <= 2100000000 and
            not debug, 'invalid version transition or debuggable APK')
    require(entries(unsigned, False) == entries(signed, True), 'signed contents differ from approved unsigned APK')
    run([bt/('zipalign.exe' if os.name == 'nt' else 'zipalign'), '-c', '4', signed])
    return dict(version=v, code=code, certificateSha256=baseline, candidateSha256=sha(unsigned),
                signedSha256=sha(signed), bytes=signed.stat().st_size)

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ('old', 'unsigned', 'signed'):
        p.add_argument(arg, type=Path)
    p.add_argument('version'); p.add_argument('code', type=int); p.add_argument('build_tools', type=Path)
    a = p.parse_args()
    print(json.dumps(check(a.old, a.unsigned, a.signed, a.version, a.code, a.build_tools), indent=2))
