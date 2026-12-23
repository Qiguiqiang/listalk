import unittest
from check_wdk import kernel_build_ok, verifier_ok, decode


class Gate(unittest.TestCase):
    def test_false_green_from_run_51367042472(self):
        log = r"WindowsDriver.common.targets(698,5): error : INF verification exception: Unable to load DLL 'x86\InfVerif.dll': The specified module could not be found. (Exception from HRESULT: 0x8007007E)"
        self.assertFalse(kernel_build_ok(0, log + "\nCatalog generation complete."))

    def test_verdict_required(self):
        for rc, text in [(0,""), (0,"Signability test complete"), (0,"INF is NOT VALID"),
                         (0,"INF is VALID\nValidation failed to execute"), (1,"INF is VALID"),
                         (0,"INF is VALID\nINF is NOT VALID")]:
            self.assertFalse(verifier_ok(rc,text), text)
        self.assertTrue(verifier_ok(0,decode("Validating x.inf\nINF is VALID".encode("utf-16"))))
        self.assertTrue(kernel_build_ok(0,"Main.vcxproj -> SimpleAudioSample.sys\nErrors:\n None"))
        self.assertFalse(kernel_build_ok(1,""))

if __name__ == "__main__": unittest.main()
