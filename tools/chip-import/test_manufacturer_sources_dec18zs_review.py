import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ManufacturerSourceSearchChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/manufacturer-sources-dec18zs-review.json")
        cls.reviews = {x["key"]: x for x in load("datasheets/review.json")["chips"]}

    def test_four_entries_preserve_unresolved_manufacturer_specifications(self):
        self.assertEqual({x["model"] for x in self.record["entries"]},
                         {"CAT25C65", "A25L40PT", "A25L40PU", "S25FL016A"})
        for entry in self.record["entries"]:
            row = self.reviews[entry["key"]]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(entry["remainingFields"], row["remainingFields"])
            self.assertTrue(row["remainingFields"])
            self.assertFalse(entry["catalogFieldsChanged"])
            self.assertFalse(entry["newManufacturerManualObtained"])

    def test_search_results_do_not_establish_manual_versions(self):
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["catalogFieldsChanged"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertEqual(len(self.record["archivedPublicationSearches"]), 3)
        for search in self.record["archivedPublicationSearches"]:
            self.assertTrue(search["publishedRecords"])
            self.assertFalse(search["appliedToCatalog"])
            for publication in search["publishedRecords"]:
                self.assertFalse(publication["manualRetrieved"])
                self.assertFalse(publication["appliedToCatalog"])
        for attempt in self.record["sourceAttempts"]:
            self.assertFalse(attempt["appliedToCatalog"])
            self.assertFalse(attempt["exactManufacturerManualObtained"])

    def test_manufacturer_redirect_and_request_obstacles_are_retained(self):
        attempts = self.record["sourceAttempts"]
        onsemi = next(x for x in attempts if x["url"] == "https://www.onsemi.com/pdf/datasheet/cat25c65-d.pdf")
        self.assertIn("notFound=cat25c65-d.pdf", onsemi["finalUrl"])
        self.assertEqual(onsemi["httpStatus"], 200)
        self.assertTrue(any(x.get("httpStatus") == 403 for x in attempts))
        self.assertTrue(any(x.get("errorType") == "ConnectionError" for x in attempts))


if __name__ == "__main__":
    unittest.main()
