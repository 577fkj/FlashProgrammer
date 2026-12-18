import json
from pathlib import Path
import unittest

from bs4 import BeautifulSoup


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/rohm-er-dec18zzm-source-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class RohmErSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = cls.record["entries"]
        cls.rows = {x["key"]: x for x in load("datasheets/review.json")["chips"]}
        cls.chips = {x["key"]: x for x in load("chips.json")["chips"]}

    def test_every_exact_er_model_has_an_individual_search(self):
        expected = {"ER24" + series + size for series in ["C", "L", "T"] for size in ["01", "02", "04", "08", "16", "32", "64"]}
        expected.update("ER24T" + size for size in ["128", "256", "512", "1M"])
        self.assertEqual({x["model"] for x in self.entries}, expected)
        self.assertEqual(len(self.entries), 25)
        for entry in self.entries:
            with self.subTest(model=entry["model"]):
                exact = entry["sourceAttempts"][0]
                self.assertTrue(exact["url"].endswith("sWord=" + entry["model"]))
                self.assertEqual(exact["indexedResultCount"], 0)
                self.assertEqual(exact["returnedLinks"], [])
                self.assertEqual(exact["httpStatus"], 200)

    def test_sources_do_not_create_verified_fields(self):
        for entry in self.entries:
            with self.subTest(model=entry["model"]):
                row = self.rows[entry["key"]]
                self.assertEqual(row["status"], "pending")
                self.assertEqual(row["reviewedFields"], [])
                self.assertFalse(row.get("verifiedValues"))
                self.assertIsNone(entry["manufacturerPublicationVersion"])
                self.assertFalse(entry["originalManualRetrieved"])
                self.assertFalse(entry["verifiedFieldsAdded"])
                self.assertIn(RECORD, row["sourceSearchRecords"])
                self.assertTrue(entry["remainingObstacles"])

    def test_catalog_fields_are_preserved(self):
        for entry in self.entries:
            with self.subTest(model=entry["model"]):
                chip = self.chips[entry["key"]]
                self.assertEqual({k: chip[k] for k in entry["catalogFields"]}, entry["catalogFields"])
                self.assertFalse(entry["catalogFieldsChanged"])
        self.assertFalse(self.record["catalogFieldsChanged"])

    def test_manufacturer_category_is_a_source_snapshot(self):
        path = ROOT / self.record["manufacturerSelectorSnapshot"]
        self.assertTrue(path.is_file())
        soup = BeautifulSoup(path.read_text(encoding="utf-8"), "html.parser")
        self.assertIn("Serial EEPROM", soup.title.get_text(strip=True))
        self.assertIn("ROHM", soup.title.get_text(strip=True))
        self.assertNotIn("ER24", soup.get_text(" ", strip=True))
        for entry in self.entries:
            source = entry["sourceAttempts"][1]
            self.assertEqual(source["snapshot"], self.record["manufacturerSelectorSnapshot"])
            self.assertFalse(source["manufacturerPdfRetrieved"])
            self.assertFalse(source["exactERPrefixMentioned"])

    def test_parallel_requests_preserve_inherited_model_policy(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzm" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn("model override omitted", obstacle["modelPolicy"])
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
