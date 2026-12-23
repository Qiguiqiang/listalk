"""Contract checks only; this is not a driver load, signature or live audio test."""
import pathlib, re, unittest
repo=pathlib.Path(__file__).resolve().parents[2]
d=repo/'driver'
inf=(d/'src/SimpleAudioSample/Source/Main/SimpleAudioSample.inx').read_text('utf-16')
prod=(d/'production/LisTalkAudioSetup.nsi').read_text()
app=(repo/'installer.nsi').read_text()
gate=(d/'production/Test-Payload.ps1').read_text()
routes=(repo/'windows-native/AirBridge/DriverRouteRoles.cs').read_text()
class Contract(unittest.TestCase):
    def test_new_identity(self):
        self.assertIn(r'ROOT\LisTalkAudio',inf)
        self.assertNotIn(r'ROOT\SimpleAudioSample',inf)
        self.assertIn('AddService=LisTalkAudio,',inf)
        self.assertIn('KmdfService = LisTalkAudio,',inf)
    def test_roles_match(self):
        key=re.search(r'PKEY_LisTalk_Role="\{([\w-]+)\},2"',inf).group(1)
        self.assertIn(key,routes)
        for suffix,num in [('MicArray1',1),('Speaker',2),('MicFeed',3)]:
            section=inf.split('[SIMPLEAUDIOSAMPLE.I.Topology'+suffix+'.AddReg]')[1].split('\n[')[0]
            self.assertIn('HKR,EP\\0,%PKEY_LisTalk_Role%,0x00010001,'+str(num),section)
            self.assertEqual('NeverSetAsDefaultEndpoint%' in section,num==3)
    def test_no_deprecated_install_path(self):
        for s in [prod,app]+[x.read_text() for x in d.glob('*.ps1')]+[x.read_text() for x in d.glob('*install.bat')]:
            for text in ('bcdedit ', 'certutil ', 'ExecutionPolicy Bypass','driver-test-cert.pfx','Set-ExecutionPolicy'):
                self.assertNotIn(text.casefold(),s.casefold())
        self.assertIn('IfSilent driver_done',app)
        self.assertIn('ProgramFiles64'.lower(),prod.lower())
    def test_gates_are_required(self):
        self.assertIn('-Mode driver',prod)
        self.assertIn('-Mode bundle',app)
        self.assertIn('verify /v /kp /c',gate)
        self.assertIn('Microsoft Windows Hardware Compatibility Publisher',gate)
        self.assertIn('$digest -ne $PublisherCertificateSha256',gate)
    def test_child_exit_contract(self):
        wait=(d/'production/WaitForDriverSetup.nsh').read_text()
        self.assertIn('Call WaitForDriverSetup',app)
        self.assertIn('GetExitCodeProcess',wait)
        self.assertIn('ShellExecuteExW',wait)
        self.assertIn('WaitForSingleObject',wait)
        self.assertIn('CloseHandle',wait)
        self.assertIn('StrCpy $8 "unknown"',wait)
        for code in ('0','3010','launch:1223','1','1602','1633','1618'):
            self.assertIn('$0 == "'+code+'"',app)
        self.assertIn('StrCpy $InstallResult 3010',prod)
        self.assertIn('SetErrorLevel $InstallResult',prod)
        for code in (1603,1633,1618):
            self.assertIn('SetErrorLevel '+str(code),prod)
        self.assertNotIn('ExecShellWait',app)
    def test_simultaneous_paths_are_not_aliased(self):
        stream=(d/'src/SimpleAudioSample/Source/Main/minwavertstream.cpp').read_text()
        self.assertNotIn('m_ToneGenerator.GenerateSine',stream)
        self.assertNotIn('m_SaveData.WriteData',stream)
        self.assertRegex(stream,r'if \(m_pMiniport->IsMicFeed\(\)\)\s*\{[^}]*ReadBytes\(ByteDisplacement\)')
        self.assertIn('CableRead(m_pDmaBuffer',stream)
        self.assertIn('CableWrite(m_pDmaBuffer',stream)
if __name__=='__main__':unittest.main(verbosity=2)
