"""Read-only final download gate BEFORE updating main/update.json.
python release/verify_public_bytes.py approved-proposal.json approved-final-files/ audited-commit-sha
Read an offline preflighted proposal. Re-download published release bytes into a temporary
directory and check exact identity with the accepted final files. Does NOT mutate releases or git.
"""
import argparse
import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from stage_version import ROOT, version
from verify_candidate import require, sha

API = 'https://api.github.com/repos/Qiguiqiang/listalk'
PUBLIC = 'https://github.com/Qiguiqiang/listalk/releases/download'
RAW = 'https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update.json'

def curl(url, target=None):
    args = ['curl', '--proto', '=https', '--proto-redir', '=https', '-fsSL', '--retry', '2',
            '--connect-timeout', '15', '--max-time', '240']
    if target is not None: args.extend(['-o', str(target)])
    return subprocess.check_output(args+[url])

def validate(proposed, baseline, files, commit):
    require(re.fullmatch('[0-9a-f]{40}', commit), 'expected approved full source commit')
    require(baseline == json.loads(curl(RAW)), 'live manifest is not the audited pre-release baseline')
    require(set(proposed) == {'windows','android'}, 'expected both platforms')
    v = proposed['android']['version']
    require(v == proposed['windows']['version'] and all(version(v) > version(baseline[x]['version'])
            for x in proposed), 'not a monotonically increasing two-platform release')
    tag = 'v' + v
    released = json.loads(curl(f'{API}/releases/tags/{tag}'))
    require(released['tag_name'] == tag and released['draft'] is False and released['prerelease'] is False,
            'not a public stable release')
    require(json.loads(curl(f'{API}/commits/{tag}'))['sha'] == commit, 'tag is not the audited commit')
    require(all(isinstance(x,dict) for x in released['assets']), 'invalid assets')
    with TemporaryDirectory() as tmp:
        for side, label, ext in [('android','Android','apk'), ('windows','Setup','exe')]:
            item = proposed[side]
            name = f'LisTalk-{label}-{tag}.{ext}'; url = f'{PUBLIC}/{tag}/{name}'
            expected = item['sha256']
            require(item['url'] == url and re.fullmatch('[0-9a-f]{64}', expected) and item['notes'].strip(),
                    'invalid proposed release entry')
            local = files/name
            require(local.is_file() and sha(local) == expected, 'approved final bytes do not match proposal')
            match = [a for a in released['assets'] if a['name']==name]
            require(len(match) == 1, 'missing or ambiguous release asset')
            asset = match[0]
            require(asset['state'] == 'uploaded' and asset['size'] == local.stat().st_size and
                    asset['browser_download_url'] == url and asset.get('digest') == 'sha256:'+expected,
                    'release asset metadata mismatch')
            downloaded = Path(tmp)/name
            curl(url, downloaded)
            require(downloaded.stat().st_size == asset['size'] and sha(downloaded) == expected,
                    'public bytes differ from accepted final file')
    require(baseline == json.loads(curl(RAW)), 'online manifest changed during validation')
    print('Both public assets match; recheck branch baseline at commit time. No changes made.')

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('proposal', type=Path); p.add_argument('files', type=Path); p.add_argument('commit')
    args = p.parse_args()
    validate(json.loads(args.proposal.read_text('utf-8')),
             json.loads((ROOT/'update.json').read_text('utf-8')), args.files, args.commit)
