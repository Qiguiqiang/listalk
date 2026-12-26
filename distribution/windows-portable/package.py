"""Package an already published portable build; no network, installers, driver files or profile data."""
import argparse, hashlib, json, os, struct, xml.etree.ElementTree as ET, zipfile
from pathlib import Path
ap=argparse.ArgumentParser()
for a in ('exe','deps','packages','output'): ap.add_argument('--'+a, type=Path, required=True)
args=ap.parse_args(); doc=Path(__file__).resolve().parent
exe=args.exe.read_bytes(); deps=args.deps.read_bytes()
pe=struct.unpack_from('<I',exe,60)[0]; opt=pe+24
assert exe[pe:pe+4]==b'PE\0\0' and struct.unpack_from('<H',exe,pe+4)[0]==0x8664
assert struct.unpack_from('<H',exe,opt)[0]==0x20b and struct.unpack_from('<H',exe,opt+68)[0]==2
assert b'level="asInvoker"' in exe and b'requireAdministrator' not in exe
assert 'LisTalk Portable Preview'.encode('utf-16le') in exe and '3.2.0.0'.encode('utf-16le') in exe
# The .NET bundler rewrites asset paths; read the *actual embedded* dependency document.
marker=exe.rfind(b'"runtimeTarget"'); assert marker>0
start=exe.rfind(b'{',marker-16,marker); assert start>=0
embedded,_=json.JSONDecoder().raw_decode(exe[start:start+2_000_000].decode('utf-8','replace'))
assert embedded['runtimeTarget']==json.loads(deps)['runtimeTarget'] and set(embedded['libraries'])==set(json.loads(deps)['libraries'])
target=next(reversed(embedded['targets'].values()))
assert 'AirBridge/3.2.0' in target and any(k.startswith('runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.') for k in target)
assert not any('dbus' in k.lower() or k.lower().startswith('avalonia.x11/') for k in target)
files={'LisTalk-Portable-Preview.exe':exe,'README.md':(doc/'README.md').read_bytes(),'LICENSE.txt':(doc.parents[1]/'LICENSE').read_bytes()}
notices=['Runtime components in the Windows x64 ZIP. LisTalk modifications: portable profile, opt-in build and offline update/system-integration policy.\nNo Microsoft or third-party endorsement is implied.']
manual={'avalonia':'avalonia','common.logging':'commonlogging','common.logging.core':'commonlogging','ipnetwork2':'ipnetwork','makaretu.dns':'dns','makaretu.dns.multicast':'mdns','microcom.runtime':'microcom','qrcoder':'qrcoder','simplebase':'simplebase'}
for f in (doc/'licenses').iterdir():
    if f.is_file(): files['licenses/upstream/'+f.name]=f.read_bytes()
for key,entry in target.items():
    if key=='AirBridge/3.2.0' or not any(entry.get(k) for k in ('runtime','native','runtimeTargets','resources')):continue
    name,ver=key.removeprefix('runtimepack.').split('/'); lower=name.lower(); base=args.packages/lower/ver
    p=next(base.glob('*.nuspec')); n=ET.parse(p);meta=lambda tag:n.findtext('.//{*}'+tag) or ''
    texts=[f for f in base.iterdir() if f.is_file() and (f.name.lower().startswith(('license','licence','notice','copying','third-party','thirdpart')))]
    linked=[]
    for f in texts:
        path='licenses/'+lower+'/'+f.name; files[path]=f.read_bytes();linked.append(path)
    if lower in manual: linked.append('licenses/upstream/'+manual[lower]+'.txt')
    elif lower.startswith('avalonia.') and not texts: linked.append('licenses/upstream/avalonia.txt')
    elif lower.startswith('naudio.') and not texts: linked.append('licenses/naudio/license.txt')
    elif lower=='microsoft.windows.sdk.net.ref': linked.append('licenses/upstream/windows-sdk.rtf')
    assert linked and all(s in files or s=='licenses/naudio/license.txt' for s in linked),key
    notices.append(f"{name} {ver}\n  {meta('copyright') or meta('authors')}\n  "+', '.join(linked)+ ('\n  '+meta('projectUrl') if meta('projectUrl') else ''))
files['THIRD-PARTY-NOTICES.txt']=('\n\n'.join(notices)+'\n').encode()
files['CONTENTS-SHA256.txt']=''.join(hashlib.sha256(b).hexdigest()+'  '+n+'\n' for n,b in sorted(files.items())).encode()
with zipfile.ZipFile(args.output,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=6) as z:
    for name,data in sorted(files.items()):
        item=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0)); item.create_system=0
        z.writestr(item,data,compress_type=zipfile.ZIP_DEFLATED,compresslevel=6)
with zipfile.ZipFile(args.output) as z:
    assert z.testzip() is None
    assert [n for n in z.namelist() if n.lower().endswith(('.exe','.dll','.msi','.sys','.inf','.bat','.cmd','.ps1','.pfx','.cat'))]==['LisTalk-Portable-Preview.exe']
print('Packaged',len(files),'files; ZIP SHA-256:',hashlib.sha256(args.output.read_bytes()).hexdigest())
