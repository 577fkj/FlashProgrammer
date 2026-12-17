"""Check exact-model application notes and unresolved endurance limits."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ManufacturerSourceReviewChecks(unittest.TestCase):
    def test_macronix_notes_have_saved_manufacturer_versions_and_page_counts(self):
        record = load("datasheets/macronix-wrsr-dec18zj-review.json")
        expected = {
            "AN129V2": ("2", "2012-01-31", 7),
            "AN0865": ("4", "2022-09-07", 8),
            "AN0864": ("6", "2023-11-01", 10),
            "AN0325": ("4", "2016-10-13", 9),
            "AN0336": ("4", "2025-04-18", 10),
            "AN183": ("1", "2012-09-13", 7),
            "AN137V1": ("1", "2012-02-10", 7),
            "AN142V1": ("1", "2012-02-23", 6),
            "AN-175V2": ("2", "2012-07-25", 4),
            "AN17.01": ("01", "2006-12", 1),
        }
        self.assertEqual(len(record["documents"]), 10)
        document_index = {x["path"]: x for x in load("datasheets/document-review.json")}
        for doc in record["documents"]:
            with self.subTest(publication=doc["publicationNumber"]):
                self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]),
                                 expected[doc["publicationNumber"]])
                self.assertTrue(doc["url"].startswith("https://www.macronix.com/Lists/ApplicationNote/Attachments/"))
                with fitz.open(ROOT / doc["path"]) as pdf:
                    self.assertEqual(len(pdf), doc["pageCount"])
                    text = pdf[0].get_text().replace(" ", "").replace("\n", "")
                    self.assertIn(doc["publicationNumber"], text)
                self.assertEqual(document_index[doc["path"]]["pageCount"], doc["pageCount"])
                self.assertFalse(doc["singleDataByteBehaviorSpecified"])
                self.assertEqual(doc["appliedToCatalog"], bool(doc["targetModels"]))
                self.assertEqual(doc["catalogSourceCitationAdded"], bool(doc["targetModels"]))
                self.assertFalse(doc["catalogSpecificationValuesChanged"])
        out_of_scope = next(x for x in record["documents"] if x["publicationNumber"] == "AN17.01")
        self.assertEqual(out_of_scope["targetModels"], [])

    def test_ten_macronix_models_retain_the_two_data_byte_write_and_partial_status(self):
        record = load("datasheets/macronix-wrsr-dec18zj-review.json")
        review = {x["key"]: x for x in load("datasheets/review.json")["chips"]}
        self.assertEqual(len(record["chips"]), 10)
        self.assertFalse(record["hardwareTestPerformed"])
        for chip in record["chips"]:
            self.assertEqual(chip["status"], "fields-reviewed")
            self.assertEqual(chip["configuredWriteDataBytes"], 2)
            self.assertFalse(chip["singleDataByteAcceptanceConfirmed"])
            self.assertFalse(chip["shortWriteConfigured"])
            self.assertTrue(chip["remainingFields"])
            self.assertTrue(chip["applicationNotes"])
            self.assertEqual(chip["fieldDifferencesApplied"], [])
            self.assertFalse(chip["catalogSpecificationValuesChanged"])
            entry = review[chip["key"]]
            self.assertEqual(entry["status"], chip["status"])
            self.assertEqual(entry["remainingFields"], chip["remainingFields"])
            paths = {x["path"] for x in entry["documents"]}
            for note in chip["applicationNotes"]:
                self.assertIn(chip["model"], note["targetModels"])
                self.assertIn(note["path"], paths)
        self.assertEqual(len(load(record["applicationNoteIndex"])), 137)
        products = load(record["datasheetIndex"])
        self.assertEqual(len(products), 193)
        matching = {x["PartNo"] for x in products} & {x["model"] for x in record["chips"]}
        self.assertEqual(matching, {
            "MX25L3233F", "MX25L3235E", "MX25L3239E", "MX25L6435E", "MX25L6473E", "MX25L6473F",
        })

    def test_spansion_original_notes_do_not_define_the_exact_endurance_boundary(self):
        record = load("datasheets/spansion-k-source-dec18zj-review.json")
        self.assertEqual(len(record["chips"]), 2)
        expected = {"S25FL204K": ("2017-11-09", 35, 29), "S25FL208K": ("2017-05-30", 33, 28)}
        review = {x["key"]: x for x in load("datasheets/review.json")["chips"]}
        for chip in record["chips"]:
            doc = chip["document"]
            date, pages, timing_page = expected[chip["model"]]
            self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]), ("*H", date, pages))
            with fitz.open(ROOT / doc["path"]) as pdf:
                self.assertEqual(len(pdf), pages)
                text = pdf[timing_page - 1].get_text()
                self.assertIn("less than 10k cycles", text)
                self.assertIn("greater than 10k cycles", text)
            self.assertTrue(chip["manufacturerRetrievalUrl"].startswith("https://www.infineon.com/"))
            self.assertFalse(chip["exact10000CycleMaximumSpecified"])
            self.assertEqual(chip["remainingFields"], ["Erase-time endurance boundary"])
            self.assertEqual(review[chip["key"]]["status"], "fields-reviewed")

    def test_source_failures_and_review_counts_are_not_treated_as_completed_work(self):
        attempts = load("datasheets/manufacturer-source-searches-dec18zj.json")["entries"]
        hve = [x for x in attempts if x["model"] == "ATA9999"]
        self.assertEqual(len(hve), 5)
        self.assertTrue(all("403" in x["result"] and not x["pdfRetrieved"] for x in hve))
        notes = [x for x in attempts if "indexRecord" in x]
        self.assertEqual(len(notes), 10)
        self.assertTrue(all(x["pdfRetrieved"] and not x["catalogSpecificationValuesChanged"] for x in notes))
        self.assertEqual(sum(x["catalogSourceCitationAdded"] for x in notes), 9)
        failures = load("datasheets/research-status.json")["parallelResearchObstacles"][-2:]
        for failure in failures:
            self.assertEqual(len(failure["groups"]), 3)
            self.assertFalse(failure["researchResultsReceived"])
            self.assertIn("Unknown model gpt-6.1-sol", failure["result"])
        reviews = load("datasheets/review.json")["chips"]
        self.assertEqual(len(reviews), 3185)
        self.assertEqual(len({x["key"] for x in reviews}), 3185)
        targets = {x["model"] for x in load("datasheets/macronix-wrsr-dec18zj-review.json")["chips"]}
        targets.update({"ATmega32HVE", "ATmega64HVE", "S25FL204K", "S25FL208K"})
        for review in reviews:
            if review["model"] in targets:
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])


if __name__ == "__main__":
    unittest.main()
