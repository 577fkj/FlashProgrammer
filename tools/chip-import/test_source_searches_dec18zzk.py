import json
from pathlib import Path
import unittest

from bs4 import BeautifulSoup


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/source-searches-dec18zzk.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ExactModelSearchChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_seven_searches_preserve_pending_status(self):
        self.assertEqual(set(self.entries), {"BY25Q128AL", "BY25D20AW", "ZB25LQ20", "ZB25LQ64", "ZB25LQ128", "ZB25D16", "IS25LQ016C"})
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                row = self.rows[model]
                self.assertEqual(row["status"], "pending")
                self.assertEqual(row["reviewedFields"], [])
                self.assertFalse(row.get("verifiedValues"))
                self.assertFalse(entry["catalogFieldsChanged"])
                self.assertFalse(entry["verifiedFieldsAdded"])
                self.assertFalse(entry["exactManufacturerPdfRetrieved"])
                self.assertTrue(entry["remainingObstacles"])
                self.assertIn(RECORD, row["sourceSearchRecords"])

    def test_catalog_identifiers_are_preserved(self):
        for model, identifier in {"BY25Q128AL": "E06018", "BY25D20AW": "681012", "ZB25LQ64": "5E5017",
                                  "ZB25LQ128": "5E5018", "ZB25D16": "5E4015"}.items():
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [{"value": identifier, "mask": "FFFFFF"}])

    def test_locator_metadata_is_not_original_pdf_review(self):
        metadata = self.entries["BY25Q128AL"]["unverifiedLocatorMetadata"]
        self.assertEqual((metadata["displayedVersion"], metadata["displayedPublishTime"], metadata["displayedPageCount"]),
                         ("Rev 1.1", "2020-02-24", 84))
        self.assertFalse(metadata["originalPdfReviewed"])
        self.assertFalse(metadata["appliedToCatalog"])
        attempts = self.entries["BY25Q128AL"]["sourceAttempts"]
        self.assertTrue(any(x.get("httpStatus") == 459 for x in attempts))
        self.assertFalse(any(x.get("pdfRetrieved") for x in attempts))

    def test_manufacturer_download_failures_are_preserved(self):
        for model in ["BY25Q128AL", "BY25D20AW"]:
            attempts = self.entries[model]["sourceAttempts"]
            paths = [x for x in attempts if "byte-semi.com" in x["url"]]
            self.assertEqual(len(paths), 2)
            self.assertTrue(all(x["httpStatus"] == 404 and not x["pdfRetrieved"] for x in paths))
        self.assertTrue(all(not x["pdfRetrieved"] for x in self.entries["IS25LQ016C"]["sourceAttempts"]))
        self.assertTrue(all("Incapsula" in x["result"] for x in self.entries["IS25LQ016C"]["sourceAttempts"]))

    def test_selector_snapshots_preserve_exact_part_numbers(self):
        for path in self.record["manufacturerSelectorSnapshotsSaved"]:
            full = ROOT / path
            self.assertTrue(full.is_file())
            soup = BeautifulSoup(full.read_text(encoding="utf-8"), "html.parser")
            self.assertIn("Zbit Semiconductor,Inc.", soup.get_text(" ", strip=True))
        parts = self.entries["ZB25LQ64"]["sourceAttempts"][0]["partNumbers"]
        self.assertIn("ZB25LQ64A", parts)
        self.assertIn("ZB25LQ128C", parts)
        self.assertFalse(any(model in parts for model in ["ZB25LQ20", "ZB25LQ64", "ZB25LQ128"]))
        self.assertNotIn("ZB25D16", self.entries["ZB25D16"]["sourceAttempts"][0]["partNumbers"])

    def test_same_model_parallel_failure_is_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzk" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn("model override omitted", obstacle["modelPolicy"])
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
