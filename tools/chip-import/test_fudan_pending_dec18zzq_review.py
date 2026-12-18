import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/fudan-pending-dec18zzq-source-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class FudanPendingSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}

    def test_exact_model_coverage_and_no_catalog_changes(self):
        self.assertEqual(set(self.entries), {"FM25F04", "FM25F04(A)", "FM25F0005", "FM25W64"})
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["catalogFieldsChanged"])
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual((entry["status"], self.rows[model]["status"]), ("pending", "pending"))
                self.assertFalse(entry["catalogFieldsChanged"])
                self.assertFalse(entry["exactManufacturerPdfRetrieved"])
                self.assertEqual(self.rows[model]["reviewedFields"], [])
                self.assertIn(RECORD, self.rows[model]["sourceSearchRecords"])

    def test_manufacturer_endpoint_failures(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual(len(entry["sourceAttempts"]), 2)
                self.assertTrue(all(a["httpStatus"] == 403 and not a["pdfRetrieved"] for a in entry["sourceAttempts"]))

    def test_archive_results_are_exact_model_queries(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual(entry["archiveSearch"]["httpStatus"], 200)
                self.assertEqual(entry["archiveSearch"]["exactModelResultCount"], 0)
                self.assertEqual(entry["archiveSearch"]["returnedPartNames"], [])

    def test_nearby_names_and_homonym_are_not_applied(self):
        selector = self.entries["FM25F0005"]["manufacturerSelector"]
        self.assertFalse(selector["exactModelListed"])
        self.assertEqual(selector["relatedModelListed"], "FM25F005")
        self.assertIn("FM25F005", (ROOT / selector["path"]).read_text(encoding="utf-8"))
        self.assertEqual(self.chips["FM25F0005"]["idMatch"], [dict(value="A13110", mask="FFFFFF")])
        self.assertEqual(self.chips["FM25W64"]["geometry"]["capacityBytes"], 8388608)
        self.assertFalse(self.rows["FM25W64"]["candidateModelFacts"]["Ramtron FM25W64"]["appliedToCatalog"])
        for model in ["FM25F04", "FM25F04(A)"]:
            self.assertFalse(self.rows[model]["candidateModelFacts"]["FM25F04A"]["appliedToCatalog"])

    def test_parallel_research_obstacle_is_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzq" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
