import hashlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile
import check_signed_apk as a
import verify_public_bytes as b

class Handoff(unittest.TestCase):
    def test_apk_payload(self):
        with tempfile.TemporaryDirectory() as tmp:
            fake = Path(tmp)/'mock.apk'
            payload = {'classes.dex': b'1', 'resources.arsc': b'2', 'AndroidManifest.xml': b'3'}
            def put(files):
                with ZipFile(fake, 'w') as f:
                    for name, data in files.items(): f.writestr(name, data)
            put(payload); original = a.entries(fake,False)
            put(dict(payload, **{'META-INF/TEST.SF': b'signature omitted from data comparison only'}))
            with self.assertRaises(ValueError): a.entries(fake,False)
            self.assertEqual(a.entries(fake,True),original)
            put(dict(payload, **{'classes.dex': b'changed'})); self.assertNotEqual(a.entries(fake,True),original)
            put(dict(payload, **{'META-INF/services/config': b'code'})); self.assertNotEqual(a.entries(fake,True),original)

    def release_fixture(self, tmp):
        base = {'android': {'version':'2.3.2'}, 'windows': {'version':'2.3.2'}}
        proposal,assets,downloads = {},[],{}; commit='a'*40
        for side,prefix,sfx in [('android','Android','apk'),('windows','Setup','exe')]:
            n=f'LisTalk-{prefix}-v2.3.3.{sfx}'; u=f'{b.PUBLIC}/v2.3.3/{n}'
            data=side.encode(); digest=hashlib.sha256(data).hexdigest()
            (tmp/n).write_bytes(data)
            proposal[side]=dict(version='2.3.3',url=u,sha256=digest,notes='acceptance sample')
            assets.append(dict(name=n, state='uploaded', size=len(data), digest='sha256:'+digest, browser_download_url=u))
            downloads[u]=data
        meta=dict(tag_name='v2.3.3',draft=False,prerelease=False,assets=assets)
        def get(url, target=None):
            if url==b.RAW: return json.dumps(base)
            if url.endswith('/releases/tags/v2.3.3'): return json.dumps(meta)
            if url.endswith('/commits/v2.3.3'): return json.dumps(dict(sha=commit))
            if target: target.write_bytes(downloads[url]); return b''
            raise ValueError('unknown url')
        return base,proposal,meta,downloads,commit,get

    def test_public_gate(self):
        with tempfile.TemporaryDirectory() as d:
            tmp=Path(d)
            base,p,m,downloads,c,get=self.release_fixture(tmp)
            with patch.object(b,'curl',get), patch('sys.stdout',new_callable=io.StringIO):
                b.validate(p,base,tmp,c)
                with self.assertRaises(ValueError): b.validate(p,base,tmp,'b'*40)
                m['draft']=True
                with self.assertRaises(ValueError): b.validate(p,base,tmp,c)
                m['draft']=False
                old=m['assets'].pop()
                with self.assertRaises(ValueError): b.validate(p,base,tmp,c)
                m['assets'].append(old)
                downloads[p['android']['url']]=b'ANdroid'
                with self.assertRaises(ValueError): b.validate(p,base,tmp,c)
                with self.assertRaises(ValueError): b.validate(p,{},tmp,c)
                p['android']['url']='https://example.invalid/asset'
                with self.assertRaises(ValueError): b.validate(p,base,tmp,c)
if __name__=='__main__': unittest.main()
