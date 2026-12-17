import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class RenesasJapaneseSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.search = json.loads((ROOT / "datasheets/manufacturer-source-searches-dec18j.json")
                                .read_text(encoding="utf-8"))
        inventory = json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))
        cls.reviews = {x["model"]: x for x in inventory["chips"]}

    def test_retrieval_failures_are_recorded(self):
        self.assertEqual(len(self.search["entries"]), 6)
        for entry in self.search["entries"]:
            self.assertEqual(entry["models"], ["HN58X2502", "HN58X2504"])
            attempt = entry["attempt"]
            self.assertEqual(attempt["date"], "2026-12-18")
            self.assertIn(attempt["httpStatus"], (403, 404))
            self.assertFalse(attempt["exactPdfObtained"])
            self.assertFalse(attempt["appliedToCatalog"])

    def test_indexed_publication_is_not_marked_examined(self):
        publication = self.search["manufacturerIndexedPublication"]
        self.assertEqual(publication["documentId"], "RJJ03C0234-0001")
        self.assertEqual(publication["version"], "Rev.0.01")
        self.assertEqual(publication["numberedPageCountAsIndexed"], 20)
        self.assertFalse(publication["fullPublicationExamined"])
        self.assertFalse(self.search["hardwareTestPerformed"])

    def test_hn_fields_remain_unresolved(self):
        for model in ("HN58X2502", "HN58X2504"):
            review = self.reviews[model]
            self.assertEqual(review["status"], "fields-reviewed")
            self.assertEqual(len(review["remainingFields"]), 2)
            self.assertNotIn("statusRegisters.fixedReadValue", review["verifiedValues"])
            for entry in self.search["entries"]:
                self.assertIn(entry["attempt"], review["sourceAttempts"])
        self.assertTrue(self.search["unresolvedFieldsRetained"])


if __name__ == "__main__":
    unittest.main()
