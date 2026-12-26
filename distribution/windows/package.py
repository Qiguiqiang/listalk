"""Packs the published Windows app into the ZIP of a release. No network, no personal data.

  python distribution/windows/package.py --exe out/publish/LisTalkCam.exe --deps DEPS.json
                                         --packages NUGET_PACKAGES --output out

DEPS.json is LisTalkCam.deps.json in the build folder. Writes LisTalkCam-<version>-Windows-x64.zip.
Only what is named here goes in, with the licence of every library that is really inside the exe.
"""
import argparse
import hashlib
import json
import struct
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
for name in ('exe', 'deps', 'packages', 'output'):
    ap.add_argument('--' + name, type=Path, required=True)
args = ap.parse_args()
here = Path(__file__).resolve().parent
root = here.parents[1]
version = (root / 'VERSION').read_text().strip()
exe = args.exe.read_bytes()
deps = json.loads(args.deps.read_text('utf-8'))

# The right program: a 64-bit window application of this version that asks for no administrator rights.
pe = struct.unpack_from('<I', exe, 60)[0]
opt = pe + 24
assert exe[pe:pe + 4] == b'PE\0\0' and struct.unpack_from('<H', exe, pe + 4)[0] == 0x8664
assert struct.unpack_from('<H', exe, opt)[0] == 0x20b and struct.unpack_from('<H', exe, opt + 68)[0] == 2
assert b'level="asInvoker"' in exe and b'requireAdministrator' not in exe
assert 'LisTalkCam'.encode('utf-16le') in exe and f'{version}.0'.encode('utf-16le') in exe

# What is inside: the list the .NET bundler put into the exe, not the one lying next to it.
marker = exe.rfind(b'"runtimeTarget"')
start = exe.rfind(b'{', marker - 16, marker)
assert marker > 0 and start >= 0
embedded, _ = json.JSONDecoder().raw_decode(exe[start:start + 2_000_000].decode('utf-8', 'replace'))
assert embedded['runtimeTarget'] == deps['runtimeTarget'] and set(embedded['libraries']) == set(deps['libraries'])
target = next(reversed(embedded['targets'].values()))
app = f'LisTalkCam/{version}'
assert app in target and any(k.startswith('runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.') for k in target)
assert not any('dbus' in k.lower() or k.lower().startswith('avalonia.x11/') for k in target)
# Windows Forms and WPF: over a quarter more to download, for windows this program does not have.
assert not any(k.startswith('runtimepack.Microsoft.WindowsDesktop.App') for k in target)

files = {
    'LisTalkCam.exe': exe,
    'README.txt': (here / 'README.txt').read_bytes(),
    'README.zh-CN.txt': (here / 'README.zh-CN.txt').read_bytes(),
    'LICENSE.txt': (root / 'LICENSE').read_bytes(),
}
for f in (here / 'licenses').iterdir():
    files['licenses/upstream/' + f.name] = f.read_bytes()

# Packages that come without their licence text; licenses/ here has it.
UPSTREAM = {'avalonia': 'avalonia', 'common.logging': 'commonlogging', 'common.logging.core': 'commonlogging',
            'ipnetwork2': 'ipnetwork', 'makaretu.dns': 'dns', 'makaretu.dns.multicast': 'mdns',
            'microcom.runtime': 'microcom', 'naudio.core': 'naudio', 'naudio.wasapi': 'naudio',
            'qrcoder': 'qrcoder', 'simplebase': 'simplebase'}
notices = ['Libraries inside LisTalkCam.exe. None of their authors endorses LisTalkCam.']
for key, entry in target.items():
    if key == app or not any(entry.get(k) for k in ('runtime', 'native', 'runtimeTargets', 'resources')):
        continue
    name, ver = key.removeprefix('runtimepack.').split('/')
    lower = name.lower()
    base = args.packages / lower / ver
    spec = ET.parse(next(base.glob('*.nuspec')))
    own = [f for f in base.iterdir() if f.is_file()
           and f.name.lower().startswith(('license', 'licence', 'notice', 'copying', 'third-party', 'thirdpart'))]
    texts = []
    for f in own:
        texts.append(f'licenses/{lower}/{f.name}')
        files[texts[-1]] = f.read_bytes()
    if lower in UPSTREAM:
        texts.append(f'licenses/upstream/{UPSTREAM[lower]}.txt')
    elif lower.startswith('avalonia.') and not own:
        texts.append('licenses/upstream/avalonia.txt')
    elif lower == 'microsoft.windows.sdk.net.ref':
        texts.append('licenses/upstream/windows-sdk.rtf')
    assert texts and all(t in files for t in texts), key
    about = [spec.findtext('.//{*}copyright') or spec.findtext('.//{*}authors') or '', ', '.join(texts),
             spec.findtext('.//{*}projectUrl') or '']
    notices.append('\n  '.join([f'{name} {ver}', *filter(None, about)]))
files['THIRD-PARTY-NOTICES.txt'] = ('\n\n'.join(notices) + '\n').encode()
files['CONTENTS-SHA256.txt'] = ''.join(f'{hashlib.sha256(b).hexdigest()}  {n}\n' for n, b in sorted(files.items())).encode()

args.output.mkdir(parents=True, exist_ok=True)
out = args.output / f'LisTalkCam-{version}-Windows-x64.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as z:
    for name, data in sorted(files.items()):
        item = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
        item.create_system = 0
        z.writestr(item, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)
with zipfile.ZipFile(out) as z:
    assert z.testzip() is None
    runs = ('.exe', '.dll', '.msi', '.sys', '.inf', '.bat', '.cmd', '.ps1', '.pfx', '.cat')
    assert [n for n in z.namelist() if n.lower().endswith(runs)] == ['LisTalkCam.exe']
print(f'{out}: {len(files)} files, SHA-256 {hashlib.sha256(out.read_bytes()).hexdigest()}')
