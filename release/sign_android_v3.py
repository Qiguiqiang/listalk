"""Offline Android v3 signer / public verifier. Never uploads or generates a key.
Sign:   python release/sign_android_v3.py approved-unsigned.apk OUT_DIR/LisTalk-Android-v3.0.0.apk REVIEWED_UNSIGNED_SHA256
Verify: python release/sign_android_v3.py --verify approved-unsigned.apk SIGNED.apk REVIEWED_UNSIGNED_SHA256
"""
import argparse
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path
from android_v3_manifest import NEW_ID, cfg
from check_signed_apk import entries
from verify_candidate import require, run, sha, cert

PIN = 'e0bb6e7649d5737ff7af91af8f7c39d5ecc0fe9f2e62f91570f5ab323637759c'

def identity(bt,p):
    text=run([bt/'aapt','dump','badging',p])
    d=dict(re.findall(r"(\w+)='([^']*)'", next((s for s in text.splitlines() if s.startswith('package: ')),'')))
    v,code=cfg()
    require(d.get('name')==NEW_ID and d.get('versionName')==v and d.get('versionCode')==str(code) and
            'application-debuggable' not in text, 'APK package/version/debug flag mismatch')
    run([bt/'zipalign','-c','4',p])
    return v,code

def preflight(bt,p,expected):
    require(re.fullmatch(r'[0-9a-f]{64}',expected) and sha(p)==expected, 'unsigned SHA differs from reviewed SHA')
    identity(bt,p)
    entries(p,False)
    require(subprocess.run([bt/'apksigner','verify',p],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL).returncode != 0,
            'expected an unsigned input, not a signed APK')

def verify(bt,src,dst,expected):
    preflight(bt,src,expected)
    v,c=identity(bt,dst)
    require(cert(bt,dst)==PIN,'wrong or missing v3 release signer')
    require(entries(src,False)==entries(dst,True),'signed APK payloads differ from the approved unsigned build')
    return dict(packageName=NEW_ID,version=v,versionCode=c,signerSha256=PIN,unsignedSha256=expected,sha256=sha(dst))

def sign(bt,src,dst,expected):
    preflight(bt,src,expected)
    v,_=cfg()
    require(dst.name==f'LisTalk-Android-v{v}.apk' and not dst.exists(), 'use the exact final name in a fresh directory')
    required=['LISTALK_ANDROID_KEYSTORE_PATH','LISTALK_ANDROID_KEYSTORE_PASSWORD','LISTALK_ANDROID_KEY_ALIAS']
    require(all(os.environ.get(s) for s in required), 'missing injected keystore path/password/alias; no debug fallback')
    path=Path(os.environ[required[0]]);require(path.is_file(),'missing keystore file')
    # No secrets in command-line arguments. Verify first; only then produce the final file.
    with tempfile.TemporaryDirectory(dir=dst.parent) as tmp:
        candidate=Path(tmp)/dst.name
        subprocess.run([bt/'apksigner','sign','--ks',path,'--ks-key-alias',os.environ[required[2]],
            '--ks-pass','env:LISTALK_ANDROID_KEYSTORE_PASSWORD','--key-pass','env:LISTALK_ANDROID_KEYSTORE_PASSWORD',
            '--v2-signing-enabled','true','--v3-signing-enabled','true','--v4-signing-enabled','false',
            '--out',candidate,src],check=True)
        report=verify(bt,src,candidate,expected)
        # Never overwrite an existing signed delivery (even if it appeared while signing).
        os.link(candidate,dst)
    return report

if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__);p.add_argument('--verify',action='store_true')
    p.add_argument('unsigned',type=Path);p.add_argument('signed',type=Path);p.add_argument('reviewed_sha256')
    a=p.parse_args()
    bt=Path(os.environ['ANDROID_HOME'])/'build-tools/34.0.0'
    print(json.dumps((verify if a.verify else sign)(bt,a.unsigned,a.signed,a.reviewed_sha256),indent=2))
