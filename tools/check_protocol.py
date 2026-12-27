"""The phone (Kotlin), the PC (C#), the Python reference peer and PROTOCOL.md name the same numbers.
Needs `cryptography`, which the reference peer imports. Run from anywhere.
"""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'pc'))
import phone_audio_pc as peer  # noqa: E402

KT = 'app/src/main/java/com/qi/phoneaudiobridge/'
CS = 'windows-native/LisTalkCam/'


def read(path):
    return (ROOT / path).read_text('utf-8')


kotlin = dict(re.findall(r'const val (\w+) = ("[^"]*"|0x\w+|\d+)', read(KT + 'Protocol.kt')))
csharp = dict(re.findall(r'\b(\w+) = ("[^"]*"|0x\w+|\d+)[,;]', read(CS + 'Protocol.cs')))
spec = read('PROTOCOL.md')
wrong = []


def same(what, *values):
    if len(set(values)) != 1:
        wrong.append(f'{what}: {values}')


numbers = [n for n in kotlin if re.match(r'TYPE_|RATE_|PORT$|MAGIC$|HEADER_SIZE$|PROTO_VERSION$|CODEC_PCM16$', n)]
for name in numbers:
    kt = int(kotlin[name], 0)
    cs_name = ''.join(w[0] + w[1:].lower() for w in name.split('_'))  # TYPE_KX1 is TypeKx1 there
    same(name + ' (Kotlin, C#)', kt, int(csharp.get(cs_name, '-1'), 0))
    if name == 'HEADER_SIZE':
        same(name + ' (Kotlin, Python)', kt, peer.HEADER.size)
    elif hasattr(peer, name):
        same(name + ' (Kotlin, Python)', kt, getattr(peer, name))
    if name.startswith('TYPE_') and not re.search(rf'^\| {kt} \| {name[5:]} \|', spec, re.M):
        wrong.append(f'PROTOCOL.md has no row for {kt} {name[5:]}')
for name in ('PORT', 'MAGIC'):
    if kotlin[name] not in spec:
        wrong.append(f'PROTOCOL.md does not mention {name} {kotlin[name]}')

everywhere = {
    'mDNS type': kotlin['MDNS_SERVICE_TYPE'].strip('"'),
    'camera capability': kotlin['CAP_CAMERA'].strip('"'),
    'update file': re.search(r'MANIFEST_URL = "([^"]+)"', read(KT + 'UpdateChecker.kt'))[1],
    'update file for when that is busy': re.search(r'SPARE_URL = "([^"]+)"', read(KT + 'UpdateChecker.kt'))[1],
}
windows = ''.join(read(p.relative_to(ROOT)) for p in (ROOT / CS).glob('*.cs'))
for what, value in everywhere.items():
    for where, text in (('the Windows app', windows), ('PROTOCOL.md', spec)):
        if value not in text:
            wrong.append(f'{what} {value} is missing from {where}')

# Up to 3.1 a hash of the pairing secret was broadcast, and knowing it was enough to get in.
for where, text in (('phone', read(KT + 'AudioEngine.kt')), ('Windows app', windows), ('Python peer', read('pc/phone_audio_pc.py'))):
    if 'tokenHash' in text:
        wrong.append(f'{where}: a value made from the pairing secret is back on the wire')

if wrong:
    sys.exit('\n'.join(['The ends do not agree:', *wrong]))
print(f'PASS {len(numbers)} constants and {len(everywhere)} names agree between Kotlin, C#, Python and PROTOCOL.md')
