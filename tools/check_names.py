"""One name per language: 听说看 in Chinese, LisTalkCam in English, never side by side. Also: no old
names, no Chinese file names, and every translated page has its counterpart. Needs git.
"""
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
files = subprocess.run(['git', 'ls-files', '-z', '--cached', '--others', '--exclude-standard'],
                       cwd=ROOT, capture_output=True, check=True).stdout.decode('utf-8').split('\0')
files = [f for f in files if f and (ROOT / f).is_file()]
OLD = re.compile(r'Phone Audio Bridge|AirBridge|SoundRelay|声桥|声音接力|LisTalk(?!Cam)')
BOTH = re.compile(r'听说看[\s·（(/]*LisTalkCam|LisTalkCam[\s·（(/]*听说看')
# Old names that programs already out there rely on.
KEPT = re.compile(r'''"AirBridge|_airbridge|AirBridge-BLE-Service-v2|SoundRelay-AirBridge-SingleInstance|app=AirBridge
    |LisTalk-Windows-Preview-v3|LisTalk-Android-v|LisTalk\.CameraFrames|TestDriver|'AirBridge'|AirBridge\ Test\ Driver|AirBridge\ in\ 2\.x''', re.X)
wrong = []

for f in files:
    if not f.isascii():
        wrong.append(f'{f}: file names are in English')
    # update.json and update-v3.json are read by versions of that time; upstream sources are not ours.
    if f in ('update.json', 'update-v3.json', 'tools/check_names.py') or f.startswith('driver/src/'):
        continue
    try:
        text = (ROOT / f).read_text('utf-8')
    except UnicodeDecodeError:
        continue
    for number, line in enumerate(text.splitlines(), 1):
        if OLD.search(line) and not KEPT.search(line):
            wrong.append(f'{f}:{number}: old name: {line.strip()[:100]}')
        if BOTH.search(line):
            wrong.append(f'{f}:{number}: both names side by side: {line.strip()[:100]}')

# X.md is English and X.zh-CN.md Chinese, and the first line of each links to the other.
for f in files:
    if f.endswith('.zh-CN.md'):
        english = f.replace('.zh-CN.md', '.md')
        if english not in files:
            wrong.append(f'{f}: there is no {english}')
            continue
        for page, other in ((f, english), (english, f)):
            if f'({Path(other).name})' not in (ROOT / page).read_text('utf-8').splitlines()[0]:
                wrong.append(f'{page}: the first line does not link to {Path(other).name}')
    elif f.endswith('.md') and re.search('[一-鿿]', re.sub(r'\[简体中文\]|「[^」]*」|听说看', '', (ROOT / f).read_text('utf-8'))):
        wrong.append(f'{f}: Chinese text belongs in {f[:-3]}.zh-CN.md')

if wrong:
    sys.exit('\n'.join(wrong))
print(f'PASS {len(files)} files: one name per language, no old names, translations in pairs')
