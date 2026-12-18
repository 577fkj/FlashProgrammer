import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ManufacturerSourceScopeChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/manufacturer-sources-dec18zo-review.json")
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_seven_unresolved_targets_retain_catalog_fields(self):
        self.assertEqual(len(self.record["entries"]), 7)
        for entry in self.record["entries"]:
            self.assertEqual(self.rows[entry["model"]]["status"], "pending")
            self.assertTrue(self.rows[entry["model"]]["remainingFields"])
            for key, value in entry["catalogFields"].items():
                self.assertEqual(self.chips[entry["model"]][key], value)
            self.assertTrue(all(not x["appliedToCatalog"] for x in entry["sourceAttempts"]))

    def test_xicor_publication_and_ordering_ranges_remain_candidate_facts(self):
        doc = self.record["xicorPublication"]
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 15)
            self.assertIn("3090-1.7 6/11/96", pdf[0].get_text())
            self.assertIn("WPEN", pdf[2].get_text())
            self.assertIn("last 10", pdf[3].get_text())
        candidate = self.rows["X25080"]["candidateModelFacts"]["Xicor X25080"]
        self.assertFalse(candidate["appliedToCatalog"])
        self.assertEqual(candidate["facts"]["operatingSupplyMvByOrderingOption"]["value"]["X25080"],
                         {"min": 4500, "max": 5500})
        self.assertEqual(self.chips["X25080"]["manufacturer"], "ICMIC")
        self.assertEqual(candidate["facts"]["timing"]["value"]["writeCycleMaximumMs"], 10)

    def test_official_secure_product_records_do_not_establish_programming_fields(self):
        index = load(self.record["macronixProductIndex"])
        self.assertEqual(len(index["entries"]), 3)
        for entry in index["entries"]:
            self.assertEqual(entry["record"]["PartNo"], entry["model"])
            self.assertEqual(entry["record"]["Attachments"], "0")
            self.assertIsNone(entry["record"]["Datasheet"])
            self.assertFalse(entry["appliedToCatalog"])
            self.assertFalse(self.rows[entry["model"]]["manufacturerProductResearch"]["exactManufacturerManualObtained"])
            self.assertNotIn("profile", self.chips[entry["model"]])

    def test_compressed_flyer_pages_and_parallel_obstacle_are_recorded(self):
        self.assertFalse(self.record["relatedManufacturerPublication"]["exactTargetModelsListed"])
        for image in self.record["images"]:
            self.assertEqual((ROOT / image["path"]).stat().st_size, image["bytes"])
            self.assertLess(image["bytes"], 1048576)
        research = load("datasheets/research-status.json")["parallelResearchObstacles"]
        obstacle = next(x for x in research if x["groups"] == ["Xicor SPI acquisition research dec18zo",
            "Xicor/Catalyst I2C research dec18zo", "Macronix secure-flash research dec18zo"])
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
