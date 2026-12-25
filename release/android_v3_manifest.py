"""Derive v3 from the shared manifest without changing the v2 source or its package."""
from pathlib import Path
import re
from xml.etree import ElementTree as E

ROOT = Path(__file__).resolve().parents[1]
NEW_ID = 'com.qiguiqiang.listalk'
OLD_ID = 'com.qi.phoneaudiobridge'
NS = 'http://schemas.android.com/apk/res/android'
def cfg():
    s = (ROOT/'app/src/v3/ReleaseChannel.kt').read_text()
    v = re.search(r'const val APP_VERSION = "(\d+\.\d+\.\d+)"', s)[1]
    code = int(re.search(r'const val VERSION_CODE = (\d+)',s)[1])
    if f'const val APP_ID = "{NEW_ID}"' not in s or not 300 <= code <= 2100000000: raise ValueError('unexpected v3 identity')
    return v, code

def manifest():
    E.register_namespace('android',NS); x=E.parse(ROOT/'app/src/main/AndroidManifest.xml').getroot()
    key='{%s}'%NS; old=x.attrib['package']; v,code=cfg()
    if old != OLD_ID: raise ValueError('legacy package identity changed')
    x.set('package',NEW_ID);x.set(key+'versionName',v);x.set(key+'versionCode',str(code))
    app=x.find('application');app.set(key+'label','@string/app_name');app.set(key+'allowBackup','false')
    for e in app.iter():
        if e.tag in {'activity','service','receiver','provider','application','activity-alias'}:
            for attr in ('name','targetActivity'):
                name=e.get(key+attr,'')
                if name.startswith('.'):e.set(key+attr,old+name)
        if e.tag=='provider':
            if e.get(key+'authorities') != OLD_ID+'.fileprovider':raise ValueError('review new provider')
            e.set(key+'authorities',NEW_ID+'.fileprovider')
    return E.tostring(x,encoding='unicode')
if __name__=='__main__': print(manifest())
