import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/zbit-lq40-dec18zzh-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ZbitLq40ReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.entry, = load(RECORD)["entries"]
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "ZB25LQ40")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["model"] == "ZB25LQ40")

    def test_exact_base_model_publication_is_saved(self):
        doc = self.entry["document"]
        self.assertEqual((doc["pageCount"], doc["version"], doc["lastRevisionDate"]),
                         (68, "Revision list through D", "2017-11-20"))
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 68)
            self.assertIn("ZB25LQ40", pdf[0].get_text())
            self.assertIn("Zbit Semiconductor, Inc.", pdf[0].get_text())
            self.assertIn("2017/11/20", pdf[67].get_text())
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[doc["path"]]["pageCount"], 68)

    def test_identity_geometry_and_supply_use_the_original_table(self):
        self.assertEqual(self.chip["idMatch"], [{"value": "5E6013", "mask": "FFFFFF"}])
        self.assertEqual(self.chip["geometry"], {"capacityBytes": 524288, "pageBytes": 256})
        self.assertEqual((self.chip["voltageMv"]["selected"], self.chip["clockHz"]), (1800, 468750))
        self.assertEqual(self.entry["identity"]["voltageRangeMv"], {"min": 1650, "max": 1950})
        difference = next(x for x in self.entry["catalogDifferences"] if x["field"] == "idMatch.value")
        self.assertEqual((difference["catalog"], difference["verified"], difference["pages"]), ("5E5013", "5E6013", [33, 52]))
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            self.assertIn("Memory Type =60h", pdf[32].get_text())
            self.assertIn("Capacity = 13h", pdf[32].get_text())

    def test_all_three_status_registers_are_read_only(self):
        status = self.chip["statusRegisters"]
        self.assertEqual(status["protocol"], "catalog-status-v1")
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "LB0", "LB1", "LB2", "LB3", "CMP", "SUS"])
        self.assertEqual(status["registers"][2]["bits"], ["", "", "", "", "LPM", "DRV0", "DRV1", "HRSW"])
        for register in status["registers"]:
            self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("FF", "00", "00"))
        self.assertEqual(status["writeCommands"], [])
        self.assertNotIn("profile", self.chip)
        self.assertFalse(self.entry["statusWritesConfigured"])

    def test_source_differences_preserve_partial_review(self):
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(self.row["remainingFields"], self.entry["remainingFields"])
        self.assertTrue(self.row["remainingFields"])
        differences = {x["field"]: x for x in self.entry["sourceDifferences"]}
        self.assertEqual(differences["03h maximum clock"]["valuesHz"], [65000000, 60000000])
        self.assertFalse(differences["03h maximum clock"]["resolved"])
        self.assertFalse(differences["one-byte WRSR high-byte effects"]["resolved"])
        self.assertEqual(self.entry["timing"]["writeStatusMaxMs"], 15)
        self.assertEqual(self.entry["timing"]["chipEraseMaxMs"], 10000)
        self.assertFalse(self.entry["hardwareTestPerformed"])

    def test_failed_parallel_requests_and_sources_are_registered(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzh" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn(RECORD, self.row["sourceSearchRecords"])
        self.assertIn(self.entry["document"]["url"], [x["location"] for x in self.chip["source"] if x["kind"] == "datasheet"])


if __name__ == "__main__":
    unittest.main()
