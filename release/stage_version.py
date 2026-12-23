"""Only use in a disposable checkout. Deliberately does not update update.json."""
from pathlib import Path
from xml.etree import ElementTree as ET
import re,sys,json
ROOT=Path(__file__).resolve().parents[1]
def version(s):
    if not re.fullmatch(r'(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})',s,re.ASCII): raise ValueError('expected numeric x.y.z')
    p=tuple(map(int,s.split('.')))
    if max(p)>65535: raise ValueError('Windows version component out of range')
    return p
def stage(v,code):
    live=json.loads((ROOT/'update.json').read_text(encoding='utf-8'))
    old=live['android']['version']
    if old!=live['windows']['version'] or version(v)<=version(old): raise ValueError('expected synchronized and increasing version')
    m='app/src/main/AndroidManifest.xml'; a=ET.parse(ROOT/m).getroot().attrib
    ns='{http://schemas.android.com/apk/res/android}'
    oldcode=int(a[ns+'versionCode'])
    if not oldcode<code<=2100000000: raise ValueError('Android versionCode must increase')
    pairs={
        m:[(f'android:versionName="{old}"',f'android:versionName="{v}"',1),(f'android:versionCode="{oldcode}"',f'android:versionCode="{code}"',1)],
        'app/src/legacy/ReleaseChannel.kt':[(f'const val VERSION_CODE = {oldcode}',f'const val VERSION_CODE = {code}',1),(f'const val APP_VERSION = "{old}"',f'const val APP_VERSION = "{v}"',1)],
        'windows-native/AirBridge/Protocol.cs':[(f'const string AppVersion = "{old}"',f'const string AppVersion = "{v}"',1)],
        'windows-native/AirBridge/Update.cs':[(f'const string CurrentVersion = "{old}"',f'const string CurrentVersion = "{v}"',1),(f'AirBridge/{old}"',f'AirBridge/{v}"',3)],
        'windows-native/AirBridge/AirBridge.csproj':[(f'<Version>{old}</Version>',f'<Version>{v}</Version>',1)],
        'installer.nsi':[(f'!define PRODUCT_VERSION "{old}"',f'!define PRODUCT_VERSION "{v}"',1)]}
    outputs={}
    for name,repl in pairs.items():
        p=ROOT/name;b=p.read_bytes()
        for src,dst,n in repl:
            if b.count(src.encode())!=n:raise ValueError('unexpected format: '+name)
            b=b.replace(src.encode(),dst.encode())
        outputs[p]=b
    for p,b in outputs.items():p.write_bytes(b)
    print(f'Staged {v} ({code}); update.json remains {old}')
if __name__=='__main__':stage(sys.argv[1],int(sys.argv[2]))
