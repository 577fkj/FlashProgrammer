"""Check Fairchild ordering-code research and unavailable source records."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class FairchildSourceReviewChecks(unittest.TestCase):
    def test_candidate_ordering_code_does_not_establish_the_catalog_label(self):
        record = load("datasheets/fairchild-source-dec18zh-review.json")
        candidate = record["candidate"]
        self.assertEqual(candidate["catalogModel"], "FM24128")
        self.assertEqual(candidate["publicationModel"], "FM24C128")
        self.assertFalse(candidate["catalogNameFoundInPublication"])
        self.assertFalse(candidate["manufacturerNameMappingConfirmed"])
        self.assertFalse(candidate["appliedToCatalog"])
        doc = candidate["document"]
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 13)
            self.assertIn("FM24C128 Rev. C.1", pdf[0].get_text())
            self.assertIn("November 2001", pdf[0].get_text())
            self.assertIn("Ordering Information", pdf[2].get_text())
            self.assertNotIn("FM24128", "\n".join(p.get_text() for p in pdf))
        review = next(x for x in load("datasheets/review.json")["chips"] if x["model"] == "FM24128")
        self.assertEqual(review["status"], "pending")
        self.assertTrue(review["remainingFields"])
        self.assertFalse(review.get("verifiedValues"))
        self.assertEqual(review["candidateModelFacts"]["FM24C128"], candidate)

    def test_http_success_without_a_pdf_keeps_specifications_unverified(self):
        attempts = load("datasheets/manufacturer-source-searches-dec18zh.json")["entries"]
        self.assertEqual(len(attempts), 11)
        reviews = load("datasheets/review.json")["chips"]
        for attempt in attempts:
            self.assertEqual(attempt["httpStatus"], 200)
            self.assertEqual(attempt["result"], "Response is not a PDF")
            self.assertFalse(attempt["pdfRetrieved"])
            self.assertFalse(attempt["appliedToCatalog"])
            self.assertTrue(attempt["initialRequestResult"])
            for review in reviews:
                if review["model"] == attempt["model"] or review["model"].startswith(attempt["model"] + "@"):
                    self.assertEqual(review["status"], "pending")
                    self.assertFalse(review.get("verifiedValues"))
                    self.assertIn(attempt, review["sourceAttempts"])

    def test_original_database_labels_and_parallel_service_result(self):
        record = load("datasheets/fairchild-source-dec18zh-review.json")
        origin = record["origin"]
        self.assertFalse(origin["manufacturerSpecificationsConfirmed"])
        source = load(origin["sourceRecord"])["records"]
        self.assertEqual(origin["records"], [x for x in source if x["Manufacture"] == "FAIRCHILD"])
        self.assertIn("FM24C128L", [x["ChipName"] for x in origin["records"]])
        self.assertNotIn("FM24128", [x["ChipName"] for x in origin["records"]])
        self.assertEqual(record["newManufacturerPdfsObtained"], 0)
        self.assertFalse(record["hardwareTestPerformed"])
        attempt = load("datasheets/research-status.json")["parallelResearchObstacles"][-1]
        self.assertEqual(len(attempt["groups"]), 3)
        self.assertFalse(attempt["researchResultsReceived"])
        self.assertIn("Unknown model gpt-6.1-sol", attempt["result"])


if __name__ == "__main__":
    unittest.main()
