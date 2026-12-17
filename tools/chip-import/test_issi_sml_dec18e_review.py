"""Check the exact ISSI first-generation SPI NAND publication and catalog fields."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class IssiSmlReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/issi-sml-dec18e-review.json")
                                .read_text(encoding="utf-8"))
        cls.chip = next(c for c in json.loads((ROOT / "chips.json")
                        .read_text(encoding="utf-8"))["chips"]
                        if c["model"] == "IS37SML01G1")
        cls.review = next(c for c in json.loads((ROOT / "datasheets/review.json")
                          .read_text(encoding="utf-8"))["chips"]
                          if c["model"] == cls.chip["model"])

    def test_exact_model_revision_and_five_byte_identification(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "Rev. A3")
        self.assertEqual(document["publicationDate"], "2026-03-30")
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 47)
            self.assertIn("03/30/2026", pdf[1].get_text())
            self.assertIn("IS37SML01G1-MLI", pdf[46].get_text())
            self.assertIn("dummy byte", pdf[29].get_text())
            self.assertIn("C8h", pdf[29].get_text())
            self.assertIn("21h", pdf[29].get_text())
        identity = self.record["facts"]["readId"]
        self.assertEqual(identity["responseHex"], "C8217F7F7F")
        self.assertEqual((identity["dummyBytes"], identity["responseBytes"]), (1, 5))
        self.assertEqual(self.chip["idMatch"], [dict(value="C8217F", mask="FFFFFF")])

    def test_feature_address_frames_and_status_command_latch(self):
        registers = self.chip["statusRegisters"]["registers"]
        self.assertEqual([r["readCommand"] for r in registers],
                         ["0FA0", "0FB0", "0FC0"])
        self.assertEqual(registers[2]["bits"],
                         ["OIP", "WEL", "E_Fail", "P_Fail", "ECC_S0", "ECC_S1", "", ""])
        self.assertEqual(self.chip["statusRegisters"]["writeCommands"],
                         [dict(command="1FA0", registers=[0]),
                          dict(command="1FB0", registers=[1])])
        features = self.record["facts"]["featureRegisters"]
        self.assertEqual(features["registers"][3]["readCommand"], "0FD0")
        self.assertEqual(features["registers"][3]["bits"],
                         ["", "", "", "", "", "DRV_S0", "DRV_S1", ""])
        self.assertEqual(self.record["referenceOnlyFeatureAddresses"], ["D0"])
        self.assertTrue(features["statusReadOnlyForSetFeature"])
        self.assertEqual(features["welSetCommand"], "06")
        self.assertEqual(features["welClearCommand"], "04")
        self.assertNotIn("protocol", self.chip["statusRegisters"])

    def test_nand_frames_geometry_markers_and_ecc_layout(self):
        facts = self.record["facts"]
        self.assertEqual(self.chip["geometry"],
                         dict(capacityBytes=134217728, pageBytes=2048))
        self.assertEqual((facts["spareBytesPerPage"], facts["pagesPerBlock"],
                          facts["blocksPerDie"]), (64, 64, 1024))
        self.assertEqual(facts["rowFrame"],
                         dict(bytes=3, ignoredHighBits=8, addressBits=16))
        self.assertEqual(facts["columnFrame"],
                         dict(bytes=2, ignoredHighBits=4, addressBits=12))
        self.assertEqual(facts["cacheRead"]["dummyBytes"], 1)
        self.assertFalse(facts["cacheRead"]["wraps"])
        self.assertEqual(facts["badBlocks"]["scanPageOffsets"], [0, 1])
        self.assertEqual(facts["badBlocks"]["markerColumn"], 2048)
        self.assertEqual(facts["ecc"]["reservedColumns"], [2048, 2064, 2080, 2096])
        self.assertEqual(facts["ecc"]["statusByCode"]["10"],
                         "two bits detected and not corrected")
        self.assertEqual(facts["program"]["partialProgramsPerPage"], 4)

    def test_timing_grade_scope_and_disabled_host_selection(self):
        facts = self.record["facts"]
        self.assertEqual(facts["operationMaxTimeUs"],
                         dict(program=900, blockErase=10000, pageReadWithEcc=100))
        self.assertEqual(facts["operationTimingScope"]["temperatureC"],
                         dict(min=-40, max=85))
        self.assertEqual(facts["resetMaxTimeUsByState"],
                         dict(idle=5, read=5, program=10, erase=500))
        self.assertEqual(facts["firstResetAfterPowerUpMaxUs"], 1000)
        self.assertEqual(self.review["status"], "fields-reviewed")
        self.assertTrue(self.review["remainingFields"])
        self.assertEqual(self.review["selectionSettings"],
                         dict(clockHz=0, supplyMv=0,
                              idMatch=[dict(value="C8217F", mask="FFFFFF")]))
        self.assertNotIn("profile", self.chip)
        self.assertNotIn("nandProgramming", self.chip)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])

    def test_viewed_small_images_and_html_access_results(self):
        for image in self.record["reviewedImages"]:
            path = ROOT / image["path"]
            self.assertTrue(image["viewed"])
            self.assertGreater(path.stat().st_size, 0)
            self.assertLess(path.stat().st_size, 1048576)
        for attempt in self.record["retrievalAttempts"]:
            self.assertEqual(attempt["httpStatus"], 200)
            self.assertFalse(attempt["manufacturerPdfObtained"])
            self.assertFalse(attempt["appliedToCatalog"])


if __name__ == "__main__":
    unittest.main()
