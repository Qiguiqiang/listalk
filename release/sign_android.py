"""Signs the Android package that was built and reviewed, and checks the result. It never uploads
anything and never makes a key.

  python release/sign_android.py UNSIGNED.apk OUT/LisTalkCam-3.2.0-Android.apk SHA256_OF_UNSIGNED
  python release/sign_android.py --verify UNSIGNED.apk SIGNED.apk SHA256_OF_UNSIGNED

Signing takes the key from LISTALK_ANDROID_KEYSTORE_PATH, LISTALK_ANDROID_KEYSTORE_PASSWORD and
LISTALK_ANDROID_KEY_ALIAS. Both need ANDROID_HOME with build tools 34.0.0.
"""
import argparse
import hashlib
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
APP_ID = 'com.qiguiqiang.listalk'
# Every 3.x package carries this signer. Android refuses an update signed by any other.
SIGNER = 'e0bb6e7649d5737ff7af91af8f7c39d5ecc0fe9f2e62f91570f5ab323637759c'
VERSION = (ROOT / 'VERSION').read_text().strip()
JAR_SIGNATURE = re.compile(r'META-INF/(?:MANIFEST\.MF|[A-Za-z0-9_-]{1,8}\.(?:RSA|DSA|EC|SF))', re.I)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def tool(name):
    suffix = ('.bat' if name == 'apksigner' else '.exe') if os.name == 'nt' else ''
    return str(Path(os.environ['ANDROID_HOME']) / 'build-tools/34.0.0' / (name + suffix))


def run(name, *args):
    return subprocess.check_output([tool(name), *map(str, args)], stderr=subprocess.STDOUT, encoding='utf-8')


def version_code():
    major, minor, fix = map(int, VERSION.split('.'))
    return major * 10000 + minor * 100 + fix  # the same sum as in build-android.sh


def entries(path, signed):
    """What is inside, by hash, apart from the signature."""
    with ZipFile(path) as z:
        names = z.namelist()
        require(len(names) == len(set(names)), 'the same name twice inside the package')
        require(signed or not any(map(JAR_SIGNATURE.fullmatch, names)), 'expected an unsigned package')
        found = {n: hashlib.sha256(z.read(n)).digest() for n in names if not JAR_SIGNATURE.fullmatch(n)}
    require({'classes.dex', 'AndroidManifest.xml', 'resources.arsc'} <= found.keys(), 'not a complete package')
    return found


def identity(path):
    badging = run('aapt', 'dump', 'badging', path)
    line = next((s for s in badging.splitlines() if s.startswith('package: ')), '')
    got = dict(re.findall(r"(\w+)='([^']*)'", line))
    require((got.get('name'), got.get('versionName'), got.get('versionCode')) == (APP_ID, VERSION, str(version_code())),
            f'wrong app ID or version: {line}')
    require('application-debuggable' not in badging, 'a debuggable package')
    run('zipalign', '-c', '4', path)


def preflight(unsigned, reviewed):
    require(sha(unsigned) == reviewed, 'this is not the package that was reviewed')
    identity(unsigned)
    entries(unsigned, signed=False)
    probe = subprocess.run([tool('apksigner'), 'verify', str(unsigned)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    require(probe.returncode != 0, 'expected an unsigned package')


def verify(unsigned, signed, reviewed):
    preflight(unsigned, reviewed)
    identity(signed)
    certs = run('apksigner', 'verify', '--print-certs', signed)
    signers = re.findall(r'^Signer #\d+ certificate SHA-256 digest:\s*([0-9a-f]{64})\s*$', certs, re.M)
    require(signers == [SIGNER], 'wrong or missing signer')
    require(entries(unsigned, signed=False) == entries(signed, signed=True), 'the contents changed while signing')
    return dict(app=APP_ID, version=VERSION, versionCode=version_code(), signerSha256=SIGNER,
                unsignedSha256=reviewed, sha256=sha(signed))


def sign(unsigned, signed, reviewed):
    preflight(unsigned, reviewed)
    require(signed.name == f'LisTalkCam-{VERSION}-Android.apk' and not signed.exists(), 'needs the final name and an empty place')
    names = [f'LISTALK_ANDROID_{n}' for n in ('KEYSTORE_PATH', 'KEYSTORE_PASSWORD', 'KEY_ALIAS')]
    require(all(os.environ.get(n) for n in names), 'the signing key is missing')
    # The password goes through the environment, never the command line. The final name appears
    # only once the result has passed.
    with tempfile.TemporaryDirectory(dir=signed.parent) as tmp:
        candidate = Path(tmp) / signed.name
        subprocess.run([tool('apksigner'), 'sign', '--ks', os.environ[names[0]], '--ks-key-alias', os.environ[names[2]],
                        '--ks-pass', f'env:{names[1]}', '--key-pass', f'env:{names[1]}', '--v2-signing-enabled', 'true',
                        '--v3-signing-enabled', 'true', '--v4-signing-enabled', 'false',
                        '--out', str(candidate), str(unsigned)], check=True)
        report = verify(unsigned, candidate, reviewed)
        os.link(candidate, signed)
    return report


if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--verify', action='store_true')
    p.add_argument('unsigned', type=Path)
    p.add_argument('signed', type=Path)
    p.add_argument('reviewed_sha256')
    a = p.parse_args()
    print(json.dumps((verify if a.verify else sign)(a.unsigned, a.signed, a.reviewed_sha256), indent=2))
