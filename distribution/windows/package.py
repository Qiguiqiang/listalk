"""Makes the Windows Setup of a release from the published app. No network, no personal data.

  python distribution/windows/package.py --publish out/publish --deps DEPS.json --packages NUGET_PACKAGES
                                         --inno INNO_SETUP --output out

DEPS.json is LisTalkCam.deps.json in the build folder, INNO_SETUP the folder with ISCC.exe. Writes
LisTalkCam-<version>-Windows-Setup.exe. Only what is named here goes in, with the licence of every
library the program was compiled from.
"""
import argparse
import hashlib
import json
import struct
import subprocess
import xml.etree.ElementTree as ET
from pathlib import Path
from tempfile import TemporaryDirectory

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
for name in ('publish', 'deps', 'packages', 'inno', 'output'):
    ap.add_argument('--' + name, type=Path, required=True)
args = ap.parse_args()
here = Path(__file__).resolve().parent
root = here.parents[1]
version = (root / 'VERSION').read_text().strip()
exe = (args.publish / 'LisTalkCam.exe').read_bytes()
deps = json.loads(args.deps.read_text('utf-8'))

# The right program: a 64-bit window application of this version that asks for no administrator rights.
pe = struct.unpack_from('<I', exe, 60)[0]
opt = pe + 24
assert exe[pe:pe + 4] == b'PE\0\0' and struct.unpack_from('<H', exe, pe + 4)[0] == 0x8664
assert struct.unpack_from('<H', exe, opt)[0] == 0x20b and struct.unpack_from('<H', exe, opt + 68)[0] == 2
assert b'level="asInvoker"' in exe and b'requireAdministrator' not in exe
assert 'LisTalkCam'.encode('utf-16le') in exe and f'{version}.0'.encode('utf-16le') in exe
# Machine code, not .NET with everything that belongs to it.
assert b'DotNetRuntimeDebugHeader' in exe and len(exe) < 40_000_000

# What it was compiled from.
target = next(reversed(deps['targets'].values()))
app = f'LisTalkCam/{version}'
assert app in target
assert not any('dbus' in k.lower() or k.lower().startswith('avalonia.x11/') for k in target)
# Windows Forms and WPF, for windows this program does not have.
assert not any(k.startswith('runtimepack.Microsoft.WindowsDesktop.App') for k in target)

# The libraries that draw the window lie next to it.
native = {'av_libglesv2.dll', 'libHarfBuzzSharp.dll', 'libSkiaSharp.dll'}
assert {f.name for f in args.publish.iterdir()} == native | {'LisTalkCam.exe', 'LisTalkCam.pdb'}
files = {
    'LisTalkCam.exe': exe,
    'LICENSE.txt': (root / 'LICENSE').read_bytes(),
    'licenses/upstream/innosetup.txt': (args.inno / 'license.txt').read_bytes(),
}
for name in native:
    files[name] = (args.publish / name).read_bytes()
for f in (here / 'licenses').iterdir():
    files['licenses/upstream/' + f.name] = f.read_bytes()

# Packages that come without their licence text; licenses/ here has it.
UPSTREAM = {'avalonia': 'avalonia', 'microcom.runtime': 'microcom', 'naudio.core': 'naudio', 'naudio.wasapi': 'naudio',
            'qrcoder': 'qrcoder'}
notices = ['Libraries LisTalkCam is made of. None of their authors endorses LisTalkCam.',
           'Inno Setup, for the Setup and the uninstaller\n  Jordan Russell, Martijn Laan\n'
           '  licenses/upstream/innosetup.txt\n  https://jrsoftware.org/']
for key, entry in target.items():
    if key == app or not any(entry.get(k) for k in ('runtime', 'native', 'runtimeTargets', 'resources')):
        continue
    # The list names the .NET this program runs on during development; the parts of it that are compiled in come in a package of their own.
    name, ver = key.removeprefix('runtimepack.').replace('Microsoft.NETCore.App.Runtime.', 'Microsoft.NETCore.App.Runtime.NativeAOT.').split('/')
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
    assert texts and all(t in files for t in texts), key
    about = [spec.findtext('.//{*}copyright') or spec.findtext('.//{*}authors') or '', ', '.join(texts),
             spec.findtext('.//{*}projectUrl') or '']
    notices.append('\n  '.join([f'{name} {ver}', *filter(None, about)]))
files['THIRD-PARTY-NOTICES.txt'] = ('\n\n'.join(notices) + '\n').encode()

# The largest picture of the icon, for the corner of the Setup's window.
icon = (root / 'windows-native/LisTalkCam/listalkcam.ico').read_bytes()
size, start = max(struct.unpack_from('<II', icon, 14 + 16 * i) for i in range(struct.unpack_from('<H', icon, 4)[0]))
logo = icon[start:start + size]
assert logo.startswith(b'\x89PNG')

args.output.mkdir(parents=True, exist_ok=True)
with TemporaryDirectory() as tmp:
    (Path(tmp) / 'logo.png').write_bytes(logo)
    for name, data in files.items():
        to = Path(tmp) / 'files' / name
        to.parent.mkdir(parents=True, exist_ok=True)
        to.write_bytes(data)
    subprocess.run([args.inno / 'ISCC.exe', '/Qp', f'/DVersion={version}', f'/DFiles={Path(tmp) / "files"}',
                    f'/O{args.output.resolve()}', here / 'setup.iss'], check=True)
out = args.output / f'LisTalkCam-{version}-Windows-Setup.exe'
print(f'{out}: {len(files)} files, {out.stat().st_size / 1e6:.1f} MB, SHA-256 {hashlib.sha256(out.read_bytes()).hexdigest()}')
