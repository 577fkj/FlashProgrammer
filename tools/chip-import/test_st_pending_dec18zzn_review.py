import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/st-pending-dec18zzn-source-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class StPendingSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.rows = {x["key"]: x for x in load("datasheets/review.json")["chips"]}
        cls.chips = {x["key"]: x for x in load("chips.json")["chips"]}

    def test_ten_exact_queries_and_manufacturer_endpoints(self):
        self.assertEqual(set(self.entries), {"M25C16", "M25W16", "M45PE05", "M45PE32", "M45PE64", "M25PE32", "M25PE64", "M25PE128", "M35080V6", "M35080VP"})
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                archive = next(x for x in entry["sourceAttempts"] if x.get("sourceType") == "archive")
                source = next(x for x in entry["sourceAttempts"] if x.get("sourceType") == "manufacturer")
                self.assertTrue(archive["url"].endswith("sWord=" + model))
                self.assertTrue(source["url"].endswith("/" + model.lower() + ".pdf"))
                self.assertEqual(source["httpStatus"], 567)
                self.assertFalse(source["pdfRetrieved"])
                self.assertFalse(entry["exactModelReturnedByArchive"])
                self.assertFalse(entry["exactManufacturerPdfRetrieved"])

    def test_nearby_archive_names_are_not_exact_models(self):
        for model in ["M25C16", "M35080VP"]:
            source = self.entries[model]["sourceAttempts"][0]
            self.assertGreater(source["indexedResultCount"], 0)
            self.assertTrue(source["returnedLinks"])
            self.assertFalse(any(x["text"].upper() == model.upper() for x in source["returnedLinks"]))
        self.assertEqual(self.entries["M25C16"]["sourceAttempts"][0]["indexedResultCount"], 5)
        self.assertEqual(self.entries["M35080VP"]["sourceAttempts"][0]["indexedResultCount"], 4)

    def test_pending_status_and_catalog_fields_are_preserved(self):
        for entry in self.entries.values():
            with self.subTest(model=entry["model"]):
                row = self.rows[entry["key"]]
                chip = self.chips[entry["key"]]
                self.assertEqual(row["status"], "pending")
                self.assertEqual(row["reviewedFields"], [])
                self.assertFalse(row.get("verifiedValues"))
                self.assertEqual({k: chip[k] for k in entry["catalogFields"]}, entry["catalogFields"])
                self.assertFalse(entry["catalogFieldsChanged"])
                self.assertFalse(entry["verifiedFieldsAdded"])
                self.assertIn(RECORD, row["sourceSearchRecords"])

    def test_existing_m35080_ordering_is_reference_only(self):
        for model in ["M35080V6", "M35080VP"]:
            entry = self.entries[model]
            ordering = entry["referenceOrdering"]
            self.assertEqual(ordering["packageCodes"], ["BN", "MN"])
            self.assertEqual(ordering["temperatureGradeCodes"], ["6", "3"])
            self.assertFalse(ordering["appliedToCatalog"])
            with fitz.open(ROOT / entry["referenceDocument"]["path"]) as pdf:
                self.assertEqual(len(pdf), 18)
                self.assertIn("June 1999", pdf[0].get_text())
                self.assertIn("Table 13. Ordering Information Scheme", pdf[14].get_text())
                self.assertIn("MN", pdf[14].get_text())
                self.assertNotIn(model, pdf[14].get_text())

    def test_conversion_guide_and_parallel_obstacles_are_recorded(self):
        for model in ["M45PE05", "M45PE32", "M45PE64"]:
            source = self.entries[model]["sourceAttempts"][-1]
            self.assertEqual(source["httpStatus"], 403)
            self.assertFalse(source["pdfRetrieved"])
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzn" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
