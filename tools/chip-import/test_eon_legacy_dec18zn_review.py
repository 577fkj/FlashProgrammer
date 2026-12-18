import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class EonLegacyPublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/eon-legacy-dec18zn-review.json")
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_seven_unsuffixed_targets_remain_pending(self):
        self.assertEqual(len(self.record["entries"]), 7)
        for entry in self.record["entries"]:
            row = self.rows[entry["model"]]
            self.assertEqual(row["status"], "pending")
            self.assertTrue(row["remainingFields"])
            self.assertFalse(row["manufacturerIndexResearch"]["exactModelManualObtained"])
            for field, value in entry["catalogFields"].items():
                self.assertEqual(self.chips[entry["model"]][field], value)
            self.assertTrue(all(not x["appliedToCatalog"] for x in entry["relatedPublications"]))

    def test_manufacturer_index_records_exact_titles_and_parameters(self):
        index = load(self.record["manufacturerIndex"])
        self.assertEqual(index["productCount"], 112)
        self.assertEqual(len(index["products"]), 112)
        self.assertFalse(any(index["exactTitleMatches"].values()))
        self.assertTrue(all(x["url"].startswith("https://www.esmt.com.tw/") for x in index["products"]))
        self.assertTrue(any(x["parameters"] for x in index["products"]))

    def test_suffixed_publications_have_individual_versions_and_id_pages(self):
        self.assertEqual(len(self.record["documents"]), 4)
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for doc in self.record["documents"]:
            with self.subTest(model=doc["model"], version=doc["version"]), fitz.open(ROOT / doc["path"]) as pdf:
                self.assertEqual(len(pdf), doc["pageCount"])
                first = pdf[0].get_text()
                self.assertIn(doc["model"], first)
                self.assertIn(doc["version"].replace("Rev.", "Rev. "), first)
                date = doc["publicationDate"]
                self.assertTrue(date.replace("-", "/") in first or date.replace("-", ".") in first)
                page, = doc["documentedJedecId"]["pages"]
                self.assertIn(doc["documentedJedecId"]["responseHex"][2:] + "h", pdf[page - 1].get_text())
                self.assertEqual(registry[doc["path"]]["role"], "supplementary")
                self.assertFalse(doc["appliedToCatalog"])

    def test_resource_center_queries_and_model_service_obstacles_are_recorded(self):
        queries = [x for x in self.record["sourceAttempts"] if "query" in x]
        self.assertEqual({x["model"] for x in queries}, {x["model"] for x in self.record["entries"]})
        self.assertTrue(all(not x["exactPdfObtained"] for x in self.record["sourceAttempts"]))
        research = load("datasheets/research-status.json")["parallelResearchObstacles"]
        for suffix in ["dec18zm", "dec18zn"]:
            entry = next(x for x in research if x["groups"] == [
                f"EON F-series research {suffix}", f"EON D-series research {suffix}", f"EON Q/SX-series research {suffix}"])
            self.assertIn("model override omitted", entry["modelPolicy"])
            self.assertFalse(entry["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
