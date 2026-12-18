import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class ManufacturerSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding="utf-8"))

        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.search = load("datasheets/manufacturer-source-searches-dec18g.json")
        cls.documents = load("datasheets/document-review.json")
        cls.research = load("datasheets/research-status.json")

    def test_esmt_revision_dates_and_pages(self):
        for model, version, page in (
            ("F50L2G41XA", "1.8", 51), ("F50D2G41XA", "1.6", 49)
        ):
            with self.subTest(model=model):
                review = self.reviews[model]
                document = review["documents"][0]
                self.assertEqual(document["publicationDate"], "2026-09-08")
                self.assertEqual(document["versionPages"], [1, page])
                self.assertEqual(document["pages"]["revisionHistory"], [page])
                attempt = next(item for item in review["sourceAttempts"]
                               if item.get("url") == document["url"]
                               and item.get("publicationVersion") == "Rev. " + version)
                self.assertEqual(attempt["publicationVersion"], "Rev. " + version)
                self.assertEqual(attempt["publicationDate"], "2026-09-08")
                self.assertIn(page, attempt["checkedPdfPages"])
                self.assertFalse(attempt["appliedToCatalog"])
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])

    def test_xmc_alternate_source_is_saved_and_registered(self):
        path = "datasheets/xmc/XM25QH10B-VerA-source216.pdf"
        document, = [x for x in self.reviews["XM25QH10B"]["documents"]
                     if x["path"] == path]
        self.assertTrue((ROOT / path).is_file())
        self.assertEqual((ROOT / path).read_bytes()[:5], b"%PDF-")
        self.assertEqual(document["version"], "Rev. A")
        self.assertEqual(document["publicationDate"], "2020-04-24")
        self.assertEqual(document["pageCount"], 59)
        self.assertEqual(document["pages"]["statusRegisters"], [20, 22])
        self.assertEqual(document["versionPages"], [1, 58])
        self.assertEqual([x for x in self.documents if x["path"] == path],
                         [dict(path=path, pageCount=59, role="cited")])
        self.assertIn(document["url"], [x["location"] for x in
                                       self.chips["XM25QH10B"]["source"]])

    def test_xmc_unresolved_register_fields_remain_unselected(self):
        for model in ("XM25QH10B", "XM25QH20B", "XM25QH256B"):
            with self.subTest(model=model):
                review, chip = self.reviews[model], self.chips[model]
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
                self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertNotIn("profile", chip)
                self.assertFalse(review["sourceAttempts"][-1]["appliedToCatalog"])
                self.assertEqual(review["selectionSettings"],
                                 dict(clockHz=chip["clockHz"],
                                      supplyMv=chip["voltageMv"]["selected"],
                                      idMatch=chip["idMatch"]))

    def test_exact_model_search_failures_do_not_complete_reviews(self):
        self.assertEqual(len(self.search["entries"]), 10)
        for entry in self.search["entries"]:
            for model in entry["models"]:
                with self.subTest(model=model):
                    self.assertEqual(entry["reviewStatus"], self.reviews[model]["status"])
                    self.assertEqual(entry["unresolvedFields"],
                                     self.reviews[model]["remainingFields"])
                    self.assertTrue(entry["unresolvedFields"])
            for attempt in entry["attempts"]:
                self.assertEqual(attempt["date"], "2026-12-18")
                self.assertFalse(attempt["appliedToCatalog"])
                self.assertIn(attempt["httpStatus"], (200, 404))
        for model in ("XT25F01B", "XT25F02B", "XT25F08B"):
            self.assertEqual(self.reviews[model]["status"], "pending")
        self.assertFalse(self.search["hardwareTestPerformed"])

    def test_parallel_service_failure_has_no_research_result(self):
        obstacle, = [x for x in self.research["parallelResearchObstacles"]
                     if all("dec18g" in group for group in x["groups"])]
        self.assertEqual(obstacle["date"], "2026-12-18")
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertTrue(all("dec18g" in group for group in obstacle["groups"]))
        self.assertIn("HTTP 400", obstacle["result"])
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
