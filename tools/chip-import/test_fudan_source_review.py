"""Check exact-model Fudan manufacturer specifications."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class FudanSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_fm25f01b_exact_publication_identity_and_geometry(self):
        chip, record = self.chips["FM25F01B"], self.reviews["FM25F01B"]
        doc = record["documents"][0]
        self.assertEqual((doc["model"], doc["version"], doc["publicationDate"], doc["pageCount"]),
                         ("FM25F01B", "Ver.1.0", "2020-08", 69))
        self.assertTrue((ROOT / doc["path"]).is_file())
        self.assertEqual(chip["idMatch"], [dict(value="A13111", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=131072, pageBytes=256))
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        self.assertEqual(chip["clockHz"], 468750)
        self.assertEqual((record["status"], len(record["remainingFields"])), ("fields-reviewed", 4))
        self.assertNotIn("profile", chip)

    def test_fm25f01b_two_read_only_status_registers(self):
        status = self.chips["FM25F01B"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "LB", "DRV0", "DRV1", "ERR", "CMP", ""])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                            == ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        facts = self.reviews["FM25F01B"]["protocolFacts"]["status"]
        self.assertEqual(facts["writableMasks"], ["FC", "5F"])
        self.assertEqual(facts["intrinsicReadOnlyMasks"], ["03", "A0"])
        self.assertEqual(facts["sr2PermanentLockMask"], "04")
        self.assertEqual(facts["writeOpcodes"], ["01", "31"])
        self.assertFalse(facts["volatileEnableSetsWel"])
        self.assertFalse(facts["volatileRefreshTimeSpecified"])

    def test_fm25f01b_member_specific_maximum_times(self):
        facts = self.reviews["FM25F01B"]["protocolFacts"]
        self.assertEqual(facts["maxTimeUs"],
                         dict(statusWrite=15000, byteProgram=50, pageProgram=3000,
                              sectorErase=300000, blockErase32K=1500000,
                              blockErase64K=2000000, chipErase=4000000))
        self.assertEqual(facts["read"]["maxClockHz"], 50000000)
        self.assertEqual(facts["fastRead"]["maxClockHz"], 100000000)
        self.assertEqual(facts["reset"]["approximateResetUs"], 30)
        self.assertEqual(facts["reset"]["nextInstructionDelayMaxUs"], 1000)
        self.assertEqual(facts["powerOn"]["writeDelayMaxUs"], 10000)
        self.assertFalse(facts["protection"]["fullProtectionTableEstablished"])
        self.assertEqual(facts["protection"]["tableOmittedFields"], ["SEC", "CMP"])
        self.assertFalse(facts["ordering"]["exactBRevisionTokenShown"])

    def test_fm25f01b_security_and_qpi_parameters(self):
        facts = self.reviews["FM25F01B"]["protocolFacts"]
        security = facts["security"]
        self.assertEqual((security["bytes"], security["programPageBytes"],
                          security["eraseBytes"], security["eraseIgnoresLowAddressBits"]),
                         (1024, 256, 1024, 10))
        self.assertEqual((security["readOpcode"], security["programOpcode"],
                          security["eraseOpcode"]), ("48", "42", "44"))
        self.assertEqual(facts["uniqueId"]["responseBytes"], 8)
        self.assertEqual(facts["uniqueId"]["dummyBytes"], 4)
        self.assertEqual(facts["sfdp"]["parameterLengthDwords"], 9)
        self.assertEqual(facts["sfdp"]["densityFieldHex"], "000FFFFF")
        qpi = facts["qpi"]
        self.assertEqual((qpi["enterOpcode"], qpi["exitOpcode"]), ("38", "FF"))
        self.assertEqual(qpi["dummyCycleCounts"], [2, 4, 6, 8])
        self.assertEqual(qpi["respectiveReadMaxHz"], [50000000, 80000000, 100000000, 100000000])
        self.assertEqual(qpi["wrapLengthsBytes"], [8, 16, 32, 64])
        self.assertEqual(qpi["defaultDummyCycles"], 2)
        for path in facts["visualReviewImages"]:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)


if __name__ == "__main__":
    unittest.main()
