"""Offline preflight, NOT a publisher. Prints a proposed manifest only after all checks.
Usage: python release/verify_candidate.py <old.apk> <new.apk> <full-setup.exe> <version> <code> <build-tools-dir>
A reviewed release/windows-approvals/<version>.json (not auto-created) pins the approved
full installer and its tested payloads. APK signer comparison is conservative: no
silent key rotation/multiple signer acceptance. No private key required.
"""
from pathlib import Path
import re,sys,json,hashlib,subprocess,shutil,tempfile,os
from stage_version import version,ROOT

def require(ok,msg):
    if not ok: raise ValueError(msg)
def sha(path):
    h=hashlib.sha256()
    with path.open('rb') as f:
        for c in iter(lambda:f.read(1024*1024),b''): h.update(c)
    return h.hexdigest()
def run(args):
    return subprocess.check_output([str(a) for a in args],stderr=subprocess.STDOUT,text=True)
def cert(bt,p):
    # apksigner verify exits nonzero on an invalid APK; print-certs needs no private key.
    exe=bt/('apksigner.bat' if os.name=='nt' else 'apksigner')
    out=run([exe,'verify','--print-certs',p])
    ids=re.findall(r'^Signer #[0-9]+ certificate SHA-256 digest:\s*([0-9a-fA-F]{64})\s*$',out,re.M)
    require(len(ids)==1,'expected one verified APK signer')
    return ids[0].lower()
def appmeta(bt,p):
    out=run([bt/('aapt.exe' if os.name=='nt' else 'aapt'),'dump','badging',p])
    line=next((s for s in out.splitlines() if s.startswith('package: ')),'')
    d=dict(re.findall(r"(\w+)='([^']*)'",line))
    require(d.get('name')=='com.qi.phoneaudiobridge','unexpected Android package name')
    return d, ('application-debuggable' in out)
def main(prev,new,setup,v,code,bt):
    live=json.loads((ROOT/'update.json').read_text(encoding='utf-8'))
    require(all(version(v)>version(live[p]['version']) for p in ('android','windows')),
            'refuse same/older versions')
    require(prev.is_file() and sha(prev)==live['android']['sha256'].lower(),'historical APK hash mismatch')
    require(new.name==f'LisTalk-Android-v{v}.apk','expected final APK basename')
    require(setup.name==f'LisTalk-Setup-v{v}.exe' and setup.is_file(),'full Windows Setup required')
    require(cert(bt,prev)==cert(bt,new),'old/new APK signing identities do not match')
    old,_=appmeta(bt,prev); newmeta,debug=appmeta(bt,new)
    require(old['versionName']==live['android']['version'] and newmeta['versionName']==v and
            int(newmeta['versionCode'])==code and code>int(old['versionCode']) and not debug,'Android package metadata mismatch/debuggable')
    run([bt/('zipalign.exe' if os.name=='nt' else 'zipalign'),'-c','4',new])
    approval=ROOT/'release'/'windows-approvals'/f'{v}.json'
    require(approval.is_file(),'no independently reviewed production Windows Setup approval; do not publish')
    a=json.loads(approval.read_text(encoding='utf-8'))
    require(a['version']==v and a['mode']=='full-production-driver' and a['setupSha256']==sha(setup),
            'Windows Setup does not match the reviewed build')
    require(all(a.get(k) is True for k in ['cleanInstallPassed','upgradeFromLivePassed','normalWindowsDriverPolicyPassed']),
            'missing Windows field acceptance')
    app_origins=a.get('payloadSha256',{})
    required={'AirBridge.exe','airbridge.ico','SimpleAudioSample.inf','simpleaudiosample.sys',
              'SimpleAudioSample.cat','devnode.exe','install-driver.ps1','uninstall-driver.ps1','elevate.ps1'}
    require(required.issubset({Path(k).name for k in app_origins}),'approved payload list missing required app, driver or helper')
    seven=shutil.which('7z') or shutil.which('7zz')
    require(seven,'7-Zip required to inspect the approved installer')
    # Already pinned to a human-reviewed full-installer digest before extraction.
    with tempfile.TemporaryDirectory() as tmp:
        run([seven,'x','-y','-o'+tmp,setup.resolve()])
        dst=Path(tmp).resolve()
        for p in dst.rglob('*'):
            require(p.suffix.lower() not in {'.pfx','.p12','.jks','.keystore'},'must not distribute private keys')
        for rel,expected in app_origins.items():
            p=(dst/rel).resolve()
            require(dst in p.parents and p.is_file() and re.fullmatch('[0-9a-f]{64}',expected) and sha(p)==expected,
                    'missing or altered audited payload '+rel)
    for side,path in [('android',new),('windows',setup)]:
        notes=a.get(side+'Notes','').strip()
        require(notes,'missing public release notes')
        live[side]={'version':v,'url':f'https://github.com/Qiguiqiang/listalk/releases/download/v{v}/{path.name}',
                    'sha256':sha(path),'notes':notes}
    print(json.dumps(live,indent=2,ensure_ascii=False))
if __name__=='__main__':
    if len(sys.argv)!=7: raise SystemExit(__doc__)
    main(Path(sys.argv[1]),Path(sys.argv[2]),Path(sys.argv[3]),sys.argv[4],int(sys.argv[5]),Path(sys.argv[6]))

