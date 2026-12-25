"""Verify release-channel isolation against actual built APKs (no keystore, no device)."""
import os
import sys
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZipFile

from android_v3_manifest import OLD_ID, NEW_ID, ROOT, cfg
from sign_android_v3 import preflight, sign, verify
from verify_candidate import run, sha

def main(unsigned,old):
    bt=Path(os.environ['ANDROID_HOME'])/'build-tools/34.0.0'
    v,_=cfg()
    preflight(bt,unsigned,sha(unsigned))
    a=run([bt/'aapt','dump','xmltree',unsigned,'AndroidManifest.xml'])
    old_tree=run([bt/'aapt','dump','xmltree',old,'AndroidManifest.xml'])
    assert f'"{OLD_ID}.fileprovider"' in old_tree and f'"{NEW_ID}.fileprovider"' in a
    assert f'"{OLD_ID}.fileprovider"' not in a and 'sharedUserId' not in a
    assert 'android:allowBackup(0x01010280)=(type 0x12)0x0' in a
    with ZipFile(unsigned) as z, ZipFile(old) as prev:
        new_dex=z.read('classes.dex');old_dex=prev.read('classes.dex')
    for cls in ('MainActivity','BridgeService','TinyFileProvider'):
        assert f'"{OLD_ID}.{cls}"' in a and ('Lcom/qi/phoneaudiobridge/'+cls+';').encode() in new_dex
    assert b'Lcom/qi/phoneaudiobridge/R;' in new_dex
    base=b'https://raw.githubusercontent.com/Qiguiqiang/listalk/main/'
    assert base+b'update.json' in old_dex and base+b'update-v3.json' not in old_dex
    assert base+b'update-v3.json' in new_dex and base+b'update.json' not in new_dex
    for action in ('PAUSE','DISCONNECT','RETURN_CONNECT'):
        assert (NEW_ID+'.action.'+action).encode() in new_dex
    def must_reject(fn):
        try: fn()
        except (ValueError,subprocess.CalledProcessError): return
        raise AssertionError('release gate wrongly accepted input')
    must_reject(lambda:preflight(bt,unsigned,'0'*64))
    must_reject(lambda:preflight(bt,old,sha(old)))
    must_reject(lambda:verify(bt,unsigned,unsigned,sha(unsigned))) # unsigned != verified new signer
    must_reject(lambda:verify(bt,unsigned,old,sha(unsigned)))
    with TemporaryDirectory() as tmp:
        # Never inspect or use a real key: clear signer inputs in this test process.
        for n in ('LISTALK_ANDROID_KEYSTORE_PATH','LISTALK_ANDROID_KEYSTORE_PASSWORD','LISTALK_ANDROID_KEY_ALIAS'):
            os.environ.pop(n,None)
        out=Path(tmp)/f'LisTalk-Android-v{v}.apk'
        must_reject(lambda:sign(bt,unsigned,out,sha(unsigned)))
        assert not out.exists()
    print('PASS compiled APKs: disjoint package/provider/action/feed, launch/service/provider classes and R, v3 backup disabled, no shared UID.')
    print('PASS release gate: wrong unsigned hash, old identity, unsigned as signed, old APK as signed, and missing injected key all rejected.')
if __name__=='__main__':main(*map(Path,sys.argv[1:]))
