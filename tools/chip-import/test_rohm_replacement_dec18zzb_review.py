import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class RohmReplacementReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/rohm-replacement-dec18zzb-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_exact_replacement_scopes_and_generations_are_preserved(self):
        self.assertEqual(set(self.entries), {"BR24C64", "BR24L64", "BR24L16", "BR24L08", "BR24L32"})
        for model, entry in self.entries.items():
            facts = entry["replacementGuideFacts"]
            self.assertEqual(facts["oldWriteCycleMaxMs"], 10)
            self.assertEqual(facts["newWriteCycleMaxMs"], 5)
            self.assertEqual((facts["oldMinSupplyMv"], facts["oldMaxSupplyMv"]), (2700, 5500))
            self.assertEqual((facts["newMinSupplyMv"], facts["newMaxSupplyMv"]), (1800, 5500))
            self.assertFalse(facts["appliedToCatalog"])
            self.assertTrue(all(part.endswith("F-W") for part in facts["newParts"]))
            self.assertEqual(self.rows[model]["status"], entry["status"])

    def test_old_c64_page_write_difference_remains_unresolved(self):
        chip, row, entry = self.chips["BR24C64"], self.rows["BR24C64"], self.entries["BR24C64"]
        self.assertEqual(chip["geometry"], {"capacityBytes": 8192, "pageBytes": 0})
        self.assertEqual(row["status"], "fields-reviewed")
        self.assertNotIn("i2cRead", chip)
        self.assertFalse(entry["pageWriteDifferenceResolved"])
        self.assertEqual(entry["pageWriteStatements"], {"featurePageBytes": 64, "pageWriteFigureBytes": 32, "counterBits": 5})
        self.assertTrue(row["remainingFields"])

    def test_guide_timing_does_not_select_host_settings(self):
        for model, entry in self.entries.items():
            chip = self.chips[model]
            self.assertEqual(chip["clockHz"], 0)
            self.assertNotIn("i2cRead", chip)
            self.assertEqual(entry["selectionSettings"]["geometry"], chip["geometry"])
            self.assertEqual(entry["selectionSettings"]["supplyMv"], chip["voltageMv"]["selected"])
            self.assertFalse(entry["hardwareTestPerformed"])

    def test_original_language_editions_are_saved_and_registered(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(len(self.record["newDocuments"]), 3)
        for document in self.record["newDocuments"]:
            self.assertEqual(registry[document["path"]]["pageCount"], 3)
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 3)
                self.assertIn(document["versionMarker"], pdf[0].get_text())
                self.assertIn(document["documentNumber"], pdf[0].get_text())
                self.assertIn("ROHM", pdf[0].get_text())
                self.assertNotIn("Page Write", pdf[0].get_text())

    def test_clock_limits_remain_supply_conditioned(self):
        for entry in self.entries.values():
            facts = entry["replacementGuideFacts"]
            self.assertEqual(facts["oldClockLimits"], [{"minSupplyMv": 2700, "maxSupplyMv": 3300, "maxHz": 100000},
                                                       {"minSupplyMv": 4500, "maxSupplyMv": 5500, "maxHz": 400000}])
            self.assertEqual(facts["newClockLimits"], [{"minSupplyMv": 1800, "maxSupplyMv": 2500, "maxHz": 100000},
                                                       {"minSupplyMv": 2500, "maxSupplyMv": 5500, "maxHz": 400000}])


if __name__ == "__main__":
    unittest.main()
