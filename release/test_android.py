"""Checks what build-android.sh made, and that sign_android.py refuses everything it should.
Needs ANDROID_HOME with build tools 34.0.0; no key, no phone.
"""
import os
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZipFile

from sign_android import APP_ID, ROOT, VERSION, preflight, run, sha, sign, verify

unsigned = ROOT / f'build-manual/LisTalkCam-{VERSION}-Android-unsigned.apk'
debug = ROOT / f'build-manual/LisTalkCam-{VERSION}-Android-debug.apk'
preflight(unsigned, sha(unsigned))

tree = run('aapt', 'dump', 'xmltree', unsigned, 'AndroidManifest.xml')
with ZipFile(unsigned) as z:
    dex = z.read('classes.dex')
assert f'"{APP_ID}.fileprovider"' in tree
assert 'android:allowBackup(0x01010280)=(type 0x12)0x0' in tree
assert 'sharedUserId' not in tree
for name in ('MainActivity', 'BridgeService', 'TinyFileProvider'):
    assert f'"com.qi.phoneaudiobridge.{name}"' in tree and f'Lcom/qi/phoneaudiobridge/{name};'.encode() in dex, name
assert b'https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update-v3.json' in dex
print(f'PASS LisTalkCam {VERSION}: app ID, version, classes and update address belong together, no backup of the keys')


def refuses(what, attempt):
    try:
        attempt()
    except (ValueError, subprocess.CalledProcessError):
        return
    raise AssertionError('accepted ' + what)


for n in ('KEYSTORE_PATH', 'KEYSTORE_PASSWORD', 'KEY_ALIAS'):
    os.environ.pop('LISTALK_ANDROID_' + n, None)
refuses('a package nobody reviewed', lambda: preflight(unsigned, '0' * 64))
refuses('a package that is signed already', lambda: preflight(debug, sha(debug)))
refuses('an unsigned package as the final one', lambda: verify(unsigned, unsigned, sha(unsigned)))
refuses('the right contents from another signer', lambda: verify(unsigned, debug, sha(unsigned)))
with TemporaryDirectory() as tmp:
    out = Path(tmp) / f'LisTalkCam-{VERSION}-Android.apk'
    refuses('signing without a key', lambda: sign(unsigned, out, sha(unsigned)))
    assert not out.exists()
print('PASS signing refuses unreviewed, signed, unsigned and foreign packages, and does nothing without the key')
