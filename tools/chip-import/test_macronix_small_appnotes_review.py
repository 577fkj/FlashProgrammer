"""Check the publication-specific Macronix small-capacity timing review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class MacronixSmallAppnoteChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/macronix-small-appnotes-review.json")
                                .read_text(encoding="utf-8"))

    def test_original_revision_documents_and_inspected_images(self):
        index = {d["path"]: d for d in json.loads(
            (ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))}
        self.assertEqual(len(self.record["documents"]), 6)
        for document in self.record["documents"]:
            self.assertEqual(document["publisher"], "Macronix International Co., Ltd.")
            self.assertEqual(index[document["path"]]["role"], "cited")
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn("REV.", "".join(pdf[i].get_text() for i in (0, 1)))
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_older_datasheets_do_not_supply_a_sector_maximum(self):
        revisions = self.record["additionalRevisionFacts"]
        self.assertEqual([r["version"] for r in revisions["MX25L1005C"]], ["1.1", "1.2"])
        self.assertEqual([r["version"] for r in revisions["MX25L4005C"]], ["1.2"])
        for model, entries in revisions.items():
            for entry in entries:
                self.assertEqual(entry["statusWriteMaxMs"], 15)
                self.assertEqual(entry["sector4KiBEraseTypicalMs"], 60)
                self.assertFalse(entry["sector4KiBEraseMaximumSpecified"])
                self.assertNotIn("sector4KiBEraseMaxMs", entry)
                self.assertEqual(entry["maximumCondition"], {"temperatureC": 85, "supplyMv": 2700})
            self.assertEqual(self.reviews[model]["protocolFacts"]["timing"]["statusWriteMaxMs"], 150)

    def test_1005c_application_notes_keep_distinct_sector_maxima(self):
        facts = self.record["applicationNoteFacts"]["MX25L1005C"]
        self.assertEqual([f["publicationNumber"] for f in facts], ["AN-038.02", "AN-101v2"])
        self.assertEqual([f["sector4KiBEraseMaxMs"] for f in facts], [260, 120])
        self.assertEqual(facts[1]["referencedDatasheet"]["version"], "1.3")
        review = self.reviews["MX25L1005C"]
        self.assertFalse(review["manufacturerTimingReview"]["sectorMaximumAgreementResolved"])
        self.assertEqual(review["status"], "fields-reviewed")
        self.assertTrue(any("AN-101v2" in f for f in review["remainingFields"]))

    def test_4005c_application_note_and_datasheet_status_write_limits(self):
        facts = self.record["applicationNoteFacts"]["MX25L4005C"]
        self.assertEqual(facts[0]["sector4KiBEraseMaxMs"], 260)
        self.assertFalse(facts[1]["sector4KiBEraseMaximumSpecified"])
        self.assertEqual(facts[1]["statusWriteMaxMs"], 15)
        self.assertEqual(facts[1]["referencedDatasheet"]["version"], "1.4")
        review = self.reviews["MX25L4005C"]
        self.assertEqual(review["protocolFacts"]["timing"]["statusWriteMaxMs"], 150)
        self.assertEqual(review["status"], "fields-reviewed")
        self.assertTrue(any("WRSR" in f for f in review["remainingFields"]))

    def test_current_catalog_execution_settings_are_retained(self):
        for model in self.record["models"]:
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertFalse(review["manufacturerTimingReview"]["applicationNoteValuesTransferredToExecutor"])
                self.assertFalse(review["protocolFacts"]["timing"]["sector4KiBEraseMaximumSpecified"])
                self.assertNotIn("sector4KiBEraseMaxMs", review["protocolFacts"]["timing"])
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
