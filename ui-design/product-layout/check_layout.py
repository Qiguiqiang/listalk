"""Source-level geometry and affordance checks; no real device is exercised."""
from pathlib import Path
import re
import xml.etree.ElementTree as X
base=Path(__file__).resolve().parents[2]
a='{http://schemas.android.com/apk/res/android}'
ui=X.parse(base/'app/src/main/res/layout/activity_main.xml').getroot()
g=X.parse(base/'windows-native/AirBridge/MainWindow.axaml').getroot()
names=[el.get(a+'id','').split('/')[-1] for el in ui.iter() if el.get(a+'id')]
assert len(names)==len(set(names))
for ln in ('values','values-zh'):
    translated={e.get('name') for e in X.parse(base/f'app/src/main/res/{ln}/strings.xml').getroot()}
    for e in ui.iter():
        s=e.get(a+'text','')
        if s.startswith('@string/'):assert s[8:] in translated, (ln,s)
main=next(e for e in ui.iter() if e.get(a+'id')=='@+id/homeScroll')[0]
order=[e.get(a+'id','').split('/')[-1] for e in main]
assert order.index('channelSection')<order.index('btnStart')<order.index('deviceSection')<order.index('btnAddNearby')
assert len([n for n in names if n in ('btnDiscoverScan','btnDiscoverCode','btnDiscoverManual')])==3
assert not any(n in names for n in ('btnAddScan','btnAddCode','btnAddManual'))
act=(base/'app/src/main/java/com/qi/phoneaudiobridge/MainActivity.kt').read_text()
for i in ('btnAddNearby','btnDiscoverScan','btnDiscoverCode','btnDiscoverManual','btnConnectionLog','btnStart','btnCameraRelay'):
    assert 'R.id.'+i in act and i in names, i
for i in ('btnAddScan','btnAddCode','btnAddManual'):
    assert 'R.id.'+i not in act
nodes=list(g.iter()); ids=[e.get('Name') for e in nodes if e.get('Name')]
assert len(ids)==len(set(ids)); assert ids.index('chanGrid')<ids.index('connectionDetails')<ids.index('statLoss')<ids.index('spark')
exp=next(e for e in nodes if e.get('Name')=='connectionDetails')
assert exp.get('IsExpanded')=='False'
assert {'statLoss','statJitter','statBuffer','statUp','statDown','spark'}<={e.get('Name') for e in exp.iter()}
assert '["连接详情"] = "Connection details"' in (base/'windows-native/AirBridge/Loc.cs').read_text()
print('PASS: dual-platform control order, all four pairing paths, XML IDs, localized labels, diagnostic grouping.')
