import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/fudan-w08-dec18zzl-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class FudanWideReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.entry = cls.entries["FM25W08"]
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_exact_manufacturer_publication_and_version(self):
        doc = self.entry["document"]
        self.assertEqual((doc["pageCount"], doc["version"], doc["publicationDate"]), (76, "Ver. 1.3", "2023-09"))
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 76)
            self.assertIn("FM25W08", pdf[0].get_text())
            self.assertIn("Sep.2023", pdf[0].get_text())
            self.assertIn("1.3", pdf[74].get_text())
            self.assertIn("FM = Fudan Microelectronics Group", pdf[69].get_text())
        self.assertEqual(self.chips["FM25W08"]["manufacturer"], "Fudan")
        self.assertEqual(self.rows["FM25W08"]["verifiedValues"]["manufacturer"], "Fudan")

    def test_identity_geometry_and_supply(self):
        chip = self.chips["FM25W08"]
        self.assertEqual(chip["idMatch"], [{"value": "A12814", "mask": "FFFFFF"}])
        self.assertEqual(chip["geometry"], {"capacityBytes": 1048576, "pageBytes": 256})
        self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (0, 468750))
        self.assertEqual(self.entry["identity"]["voltageRangeMv"], {"min": 1650, "max": 3600})
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            self.assertIn("2814h", pdf[15].get_text())
            self.assertIn("A1h", pdf[15].get_text())

    def test_two_status_registers_and_raw_ambiguous_indices(self):
        status = self.chips["FM25W08"]["statusRegisters"]
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "LB", "DRV0", "S12", "ERR", "S14", "SUS"])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["protocol"], "catalog-status-v1")
        for register in status["registers"]:
            self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("FF", "00", "00"))
        self.assertNotIn("profile", self.chips["FM25W08"])

    def test_small_visual_review_and_original_text_conflicts(self):
        image, = self.entry["manufacturerStatusDefinition"]["visualReviewImages"]
        self.assertTrue((ROOT / image).is_file())
        self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)
        differences = {x["field"]: x for x in self.entry["sourceDifferences"]}
        cmp = differences["CMP bit position"]
        self.assertEqual((cmp["figurePosition"], cmp["section10_6Position"]), (14, 12))
        self.assertTrue(all(not x["resolved"] for x in differences.values()))
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            self.assertIn("status register (S12)", pdf[10].get_text())
            self.assertIn("DRV1,DRV0,CMP and QE bits will be cleared to 0", pdf[22].get_text())
            self.assertIn("Status Register-2 will not be affected", pdf[23].get_text())

    def test_voltage_scoped_clocks_and_maximum_times(self):
        timing = self.entry["timingByVoltage"]
        self.assertEqual(timing["fastReadMaxHzLowHigh"], [50000000, 100000000])
        self.assertEqual(timing["readStatusIdMaxHzLowHigh"], [33000000, 50000000])
        self.assertEqual(timing["pageProgramMaxMsLowHigh"], [5, 3])
        self.assertEqual(timing["sector4KiBEraseMaxMsLowHigh"], [500, 300])
        self.assertEqual(timing["block32KiBEraseMaxMsLowHigh"], [2000, 1500])
        self.assertEqual(timing["block64KiBEraseMaxMsLowHigh"], [3000, 2000])
        self.assertEqual(timing["chipEraseMaxMsLowHigh"], [30000, 30000])
        self.assertEqual(self.entry["powerUp"]["vccMinToCsLowMinUs"], 600)

    def test_partial_status_and_disabled_execution_are_preserved(self):
        row = self.rows["FM25W08"]
        self.assertEqual(row["status"], "fields-reviewed")
        self.assertEqual(row["remainingFields"], self.entry["remainingFields"])
        self.assertFalse(self.entry["statusWritesConfigured"])
        self.assertFalse(self.entry["programEraseExecutorConfigured"])
        self.assertFalse(self.entry["selectedSettings"]["voltageSelectionVerified"])
        self.assertFalse(self.entry["hardwareTestPerformed"])

    def test_ramtron_homonym_is_not_applied_to_nor_catalog_entry(self):
        entry = self.entries["FM25W64"]
        self.assertEqual(entry["status"], "pending")
        self.assertFalse(entry["catalogFieldsChanged"])
        self.assertFalse(entry["exactManufacturerPublicationForCatalogSelectionRetrieved"])
        self.assertEqual(entry["manufacturerDocumentFacts"]["facts"]["capacityBytes"], 8192)
        self.assertEqual(entry["catalogFields"]["capacityBytes"], 8388608)
        self.assertEqual(self.chips["FM25W64"]["idMatch"], [{"value": "A12817", "mask": "FFFFFF"}])
        self.assertEqual(self.chips["FM25W64"]["bus"], "SPI_NOR")
        self.assertEqual(self.rows["FM25W64"]["status"], "pending")
        self.assertFalse(self.rows["FM25W64"].get("verifiedValues"))
        with fitz.open(ROOT / entry["document"]["path"]) as pdf:
            self.assertEqual(len(pdf), 13)
            self.assertIn("64Kb Wide Voltage SPI F-RAM", pdf[0].get_text())
            self.assertIn("12/8/2010", pdf[12].get_text())

    def test_blocked_original_sources_and_parallel_requests_are_recorded(self):
        searches = self.record["blockedSearches"]
        self.assertEqual({x["model"] for x in searches}, {"A25L80PT", "A25L80PU", "GT25F512"})
        for search in searches:
            self.assertEqual(search["sourceAttempts"][0]["httpStatus"], 403)
            self.assertFalse(search["catalogFieldsChanged"])
            self.assertEqual(self.rows[search["model"]]["status"], "pending")
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzl" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[self.entry["document"]["path"]]["pageCount"], 76)
        self.assertEqual(registry[self.entries["FM25W64"]["document"]["path"]]["pageCount"], 13)


if __name__ == "__main__":
    unittest.main()
