"""Check IS25LQ064 publication facts and exact-model FRAM exclusions."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class IssiSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_is25lq064_publication_geometry_and_unresolved_identification(self):
        chip, record = self.chips["IS25LQ064"], self.reviews["IS25LQ064"]
        doc = record["documents"][0]
        self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]),
                         ("Rev.0A", "2012-11-12", 80))
        self.assertTrue(doc["preliminary"])
        self.assertTrue((ROOT / doc["path"]).is_file())
        self.assertEqual(chip["geometry"], dict(capacityBytes=8388608, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="9D1647", mask="FFFFFF")])
        self.assertEqual((record["status"], len(record["remainingFields"])), ("fields-reviewed", 14))
        self.assertNotIn("idMatch.value", record["verifiedValues"])
        self.assertNotIn("profile", chip)
        identification = record["protocolFacts"]["readId"]
        self.assertFalse(identification["exactResponseEstablished"])
        self.assertEqual((identification["productTableSecondDeviceByteHex"],
                          identification["jedecTextSecondDeviceByteHex"]), ("47", "48"))

    def test_is25lq064_read_only_status_and_function_registers(self):
        status = self.chips["IS25LQ064"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual([(r["name"], r["readCommand"]) for r in status["registers"]],
                         [("SR1", "05"), ("FR", "48")])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["", "TBS", "PSUS", "ESUS", "IRL0 (Reserved)", "IRL1", "IRL2", "IRL3"])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                            == ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        facts = self.reviews["IS25LQ064"]["protocolFacts"]["status"]
        self.assertTrue(facts["frTopBottomIsOtp"])
        self.assertFalse(facts["frWriteMappingEstablished"])
        self.assertFalse(facts["qpiFunctionRegisterSupportEstablished"])

    def test_is25lq064_preserves_document_conflicts(self):
        facts = self.reviews["IS25LQ064"]["protocolFacts"]
        self.assertEqual(facts["consistentMaximumTimeUs"],
                         dict(statusWrite=15000, pageProgram=1500, byteProgram=25))
        self.assertEqual(facts["read"]["maxClockHz"], 50000000)
        self.assertEqual(facts["fastRead"]["maxClockHz"], 133000000)
        self.assertFalse(facts["erase"]["sectorOpcodeEstablished"])
        self.assertEqual((facts["erase"]["instructionTableSectorOpcode"],
                          facts["erase"]["sfdpSectorOpcode"]), ("D7", "20"))
        self.assertFalse(facts["quadPageProgram"]["opcodeEstablished"])
        self.assertEqual((facts["quadPageProgram"]["instructionTableOpcode"],
                          facts["quadPageProgram"]["diagramOpcode"]), ("38", "52"))
        tables = facts["timingTables"]
        self.assertEqual((tables["acTable"]["sectorEraseUs"],
                          tables["performanceTable"]["sectorEraseUs"]), (150000, 200000))
        self.assertFalse(tables["eraseLimitsEstablished"])
        self.assertFalse(facts["sfdp"]["densityMatchesDocumentedCapacity"])
        self.assertEqual(facts["sfdp"]["densityFieldHex"], "07FFFFFF")
        self.assertFalse(facts["readParameters"]["wrapEnablePolarityEstablished"])
        self.assertFalse(facts["safeGuard"]["fullMappingEstablished"])
        for path in facts["visualReviewImages"]:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_fram_candidates_require_exact_model_publications(self):
        for model in ("FM24CL08", "FM24CL128", "FM24CL256", "MB85RDP16L"):
            with self.subTest(model=model):
                row = self.reviews[model]
                self.assertEqual(row["status"], "pending")
                self.assertEqual(row["documents"], [])
                self.assertFalse(row["sourceAttempts"][-1]["appliedToCatalog"])
        mb = self.chips["MB85RDP16L"]
        self.assertEqual(mb["geometry"]["capacityBytes"], 8192)
        self.assertEqual(mb["idMatch"], [dict(value="047F21", mask="FFFFFF")])
        candidate = self.reviews["MB85RDP16L"]["sourceAttempts"][-1]
        self.assertEqual((candidate["returnedModel"], candidate["pageCount"]),
                         ("MB85RDP16LX", 35))
        self.assertTrue((ROOT / candidate["savedFile"]).is_file())
        for model in ("FM24CL08", "FM24CL128", "FM24CL256"):
            self.assertEqual(self.chips[model]["bus"], "I2C_EEPROM")
            self.assertEqual(self.chips[model]["voltageMv"]["selected"], 5000)


if __name__ == "__main__":
    unittest.main()
