import json
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/aplus-af25-dec18zzt-source-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class AplusAf25SourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}

    def test_all_six_exact_names_have_individual_source_queries(self):
        self.assertEqual(set(self.entries), {"AF25BC08", "AF25BC16", "AF25BC32", "AF25BC64", "AF25BC128", "AF25BC256"})
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                for attempt in entry["archiveSearches"]:
                    self.assertIn(["url", "aplusflash.com"], attempt["parameters"])
                    self.assertIn(["filter", "original:.*" + model + ".*"], attempt["parameters"])
                    self.assertIn(["fl", "timestamp,original,statuscode,mimetype"], attempt["parameters"])
                    self.assertFalse(attempt["manufacturerManualRetrieved"])

    def test_uncompleted_archive_requests_have_no_result_count(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                for attempt in entry["archiveSearches"]:
                    if attempt["queryCompleted"]:
                        self.assertEqual(attempt["httpStatus"], 200)
                        self.assertEqual(attempt["resultCount"], 0)
                    else:
                        self.assertIsNone(attempt["resultCount"])
                        self.assertTrue(attempt["transportFailure"] or attempt["httpStatus"] != 200)

    def test_manufacturer_candidate_access_is_not_a_manual(self):
        attempts = self.record["manufacturerAccessAttempts"]
        self.assertEqual(len(attempts), 3)
        self.assertTrue(all("aplusflash.com" in x["url"] for x in attempts))
        self.assertTrue(any(x["httpStatus"] == 522 for x in attempts))
        self.assertTrue(all(not x["manufacturerManualRetrieved"] for x in attempts))
        self.assertEqual(self.record["manufacturerPageSnapshots"], [])
        self.assertFalse(self.record["catalogManufacturerAssociationConfirmed"])

    def test_catalog_fields_are_retained_without_manual_values(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual({k: self.chips[model][k] for k in entry["catalogFields"]}, entry["catalogFields"])
                self.assertFalse(entry["catalogFieldsChanged"])
                self.assertFalse(entry["manufacturerFieldComparisonCompleted"])
                self.assertEqual(entry["fieldDifferences"], [])
                self.assertIsNone(entry["manufacturerPublicationVersion"])
                self.assertEqual(entry["manufacturerPages"], [])

    def test_indexed_company_overview_has_no_exact_device_specification(self):
        overview = self.record["manufacturerHomepageIndexedReview"]
        self.assertEqual(overview["url"], "https://www.aplusflash.com/")
        self.assertEqual(overview["publisher"], "Aplus Flash Technology")
        self.assertTrue(overview["indexedTextRead"])
        self.assertEqual(overview["sourceType"], "company-overview")
        self.assertFalse(overview["technicalFieldsApplied"])
        self.assertEqual(overview["exactPartNumberOccurrences"], {model: 0 for model in self.entries})

    def test_pending_statuses_have_no_verified_technical_fields(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                row = self.rows[model]
                self.assertEqual((entry["status"], row["status"]), ("pending", "pending"))
                self.assertEqual(row["reviewedFields"], [])
                self.assertEqual(row["documents"], [])
                self.assertFalse(row.get("verifiedValues"))
                self.assertEqual(row["remainingFields"], entry["remainingFields"])
                self.assertIn(RECORD, row["sourceSearchRecords"])
                self.assertTrue(entry["remainingFields"])

    def test_no_manual_or_hardware_verification_is_claimed(self):
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["catalogFieldsChanged"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        for entry in self.entries.values():
            self.assertFalse(entry["exactManufacturerPdfRetrieved"])


if __name__ == "__main__":
    unittest.main()
