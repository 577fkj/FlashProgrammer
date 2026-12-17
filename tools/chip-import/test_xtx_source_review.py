"""Check XTX exact-model publication facts and catalog status access."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class XtxSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_xt25w32b_exact_publication_and_identity(self):
        chip, record = self.chips["XT25W32B"], self.reviews["XT25W32B"]
        doc = record["documents"][0]
        self.assertEqual((doc["model"], doc["version"], doc["publicationDate"], doc["pageCount"]),
                         ("XT25W32B", "Rev.1.7", "2021-04-02", 71))
        self.assertTrue((ROOT / doc["path"]).is_file())
        self.assertEqual(chip["idMatch"], [dict(value="0B6016", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=4194304, pageBytes=256))
        self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (0, 468750))
        self.assertEqual((record["status"], len(record["remainingFields"])), ("fields-reviewed", 12))
        self.assertNotIn("profile", chip)
        limits = record["protocolFacts"]["operatingRangeMv"]
        self.assertEqual((limits["min"], limits["max"]), (1650, 3600))

    def test_xt25w32b_separate_read_only_status_bytes(self):
        status = self.chips["XT25W32B"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "LB", "", "", "", "CMP", ""])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                            == ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        facts = self.reviews["XT25W32B"]["protocolFacts"]["status"]
        self.assertEqual(facts["writableMasks"], ["FC", "47"])
        self.assertEqual(facts["intrinsicReadOnlyMasks"], ["03", "B8"])
        self.assertEqual(facts["singleByteWriteClearsBits"], ["CMP", "QE"])
        self.assertEqual(facts["writeDataBytesAccepted"], [1, 2])
        self.assertFalse(facts["volatileEnableSetsWel"])

    def test_xt25w32b_member_specific_maximum_times_and_clocks(self):
        facts = self.reviews["XT25W32B"]["protocolFacts"]
        self.assertEqual(facts["maxTimeUs"], dict(
            statusWrite=2000000, pageProgram=5000, sectorErase=2000000,
            blockErase32K=1500000, blockErase64K=2500000, chipErase=70000000))
        limits = facts["readClockLimits"]
        self.assertEqual([x["maxHz"] for x in limits["fallingEdgeLimits"]],
                         [56000000, 80000000])
        self.assertEqual([x["maxHz"] for x in limits["risingEdgeLimits"]],
                         [40000000, 60000000])
        self.assertEqual(facts["qpi"]["dummyCycleCounts"], [4, 4, 6, 8])
        self.assertEqual((facts["qpi"]["printedParameterTableMaxHz"],
                          facts["qpi"]["printedAcTableMaxHz"]), (54000000, 45000000))
        self.assertFalse(facts["qpi"]["maxClockEstablished"])
        self.assertEqual(facts["reset"]["nextInstructionDelayFromEraseMaxUs"], 12000)

    def test_xt25w32b_security_sfdp_and_unresolved_document_conditions(self):
        facts = self.reviews["XT25W32B"]["protocolFacts"]
        security = facts["security"]
        self.assertEqual((security["bytes"], security["pageCount"],
                          security["programPageBytes"]), (1024, 4, 256))
        self.assertFalse(security["addressMappingEstablished"])
        self.assertFalse(security["eraseCommandLengthEstablished"])
        self.assertEqual((security["eraseDiagramAddressBytes"],
                          security["eraseTextAddressBytes"]), (3, 0))
        self.assertEqual((facts["uniqueId"]["opcode"], facts["uniqueId"]["addressHex"],
                          facts["uniqueId"]["responseBytes"]), ("5A", "000194", 16))
        self.assertEqual(facts["sfdp"]["densityFieldHex"], "01FFFFFF")
        self.assertEqual(facts["sfdp"]["jedecParameterLengthDwords"], 9)
        self.assertEqual(facts["sfdp"]["manufacturerParameterLengthDwords"], 3)
        self.assertFalse(facts["protection"]["fullProtectionTableEstablished"])
        self.assertTrue(facts["protection"]["powerSupplyAndPermanentSrpModesRequireSpecialOrder"])
        self.assertFalse(facts["deepPowerDown"]["softwareResetAvailabilityEstablished"])
        self.assertFalse(facts["reliability"]["enduranceClassificationEstablished"])
        self.assertFalse(facts["ordering"]["completePackageMappingEstablished"])
        self.assertEqual(len(facts["visualReviewImages"]), 14)
        for path in facts["visualReviewImages"]:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)


if __name__ == "__main__":
    unittest.main()
