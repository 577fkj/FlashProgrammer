import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/spansion-a-dec18zzr-source-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class SpansionAAddressReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_exact_model_coverage_and_versions(self):
        self.assertEqual(set(self.entries), {"S25FL016A", "S25FL032A", "S25FL064A"})
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                document = entry["document"]
                with fitz.open(ROOT / document["path"]) as pdf:
                    self.assertEqual(len(pdf), document["pageCount"])
                    self.assertIn(model, pdf[0].get_text())

    def test_complete_protection_ranges_match_the_manufacturer_table(self):
        expected = {"S25FL016A": [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 2097152],
                    "S25FL032A": [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 4194304],
                    "S25FL064A": [0, 131072, 262144, 524288, 1048576, 2097152, 4194304, 8388608]}
        for model, sizes in expected.items():
            with self.subTest(model=model):
                table = self.entries[model]["protectionTable"]
                self.assertEqual(table["protectedBytesByBpCode"], sizes)
                self.assertEqual(table["protectedSectorCountByBpCode"], [x // 65536 for x in sizes])
                self.assertEqual(table["protectedStartHexByBpCode"][0], None)
                for start, end, size in zip(table["protectedStartHexByBpCode"][1:], table["protectedEndHexByBpCode"][1:], sizes[1:]):
                    self.assertEqual(int(end, 16) - int(start, 16) + 1, size)
                self.assertEqual(self.rows[model]["protocolFacts"]["protection"]["fullAddressTable"], table)
                with fitz.open(ROOT / table["document"]) as pdf:
                    text = pdf[table["pdfPages"][0] - 1].get_text()
                    for value in table["protectedStartHexByBpCode"][1:]:
                        self.assertIn(value + "h", text)

    def test_summary_size_counts_remain_separate(self):
        self.assertEqual(self.entries["S25FL016A"]["protectionTable"]["distinctPartialProtectionSizeCount"], 5)
        self.assertEqual(self.entries["S25FL016A"]["protectionTable"]["distinctNonzeroProtectionSizeCount"], 6)
        for model in ["S25FL032A", "S25FL064A"]:
            self.assertEqual(self.entries[model]["protectionTable"]["distinctPartialProtectionSizeCount"], 6)
            self.assertEqual(self.entries[model]["protectionTable"]["distinctNonzeroProtectionSizeCount"], 7)
        for entry in self.entries.values():
            self.assertEqual(entry["protectionSummary"]["sizesAsPrinted"], 5)
            self.assertFalse(entry["protectionSummary"]["summaryCountResolved"])

    def test_pdf_and_printed_page_numbers_are_explicit(self):
        for model, pdf_page, printed_page in [("S25FL016A", 13, 13), ("S25FL032A", 13, 11), ("S25FL064A", 12, 13)]:
            table = self.entries[model]["protectionTable"]
            self.assertEqual((table["pdfPages"], table["printedPages"]), ([pdf_page], [printed_page]))
            self.assertTrue(self.entries[model]["document"]["pageNumbering"])

    def test_ordering_and_read_limit_differences_are_retained(self):
        order32 = self.entries["S25FL032A"]["orderingFacts"]
        self.assertEqual((order32["codingDiagramPackingCodes"], order32["validCombinationTablePackingCodes"]),
                         (["0", "1", "3"], ["1", "3"]))
        self.assertFalse(order32["availabilityResolved"])
        read64 = self.entries["S25FL064A"]["readClockFacts"]
        self.assertEqual((read64["acTableMaxHz"], read64["commandDescriptionMaxHz"]), (25000000, 33000000))
        self.assertTrue(read64["catalogClockWithinBothLimits"])
        self.assertFalse(read64["manufacturerMaximumResolved"])
        self.assertFalse(self.entries["S25FL064A"]["orderingFacts"]["packageNDefinitionResolved"])

    def test_retrieval_failures_and_incomplete_statuses_are_recorded(self):
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["catalogFieldsChanged"])
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual(self.rows[model]["status"], "fields-reviewed")
                self.assertEqual(self.rows[model]["remainingFields"], entry["remainingFields"])
                self.assertTrue(entry["remainingFields"])
                self.assertFalse(entry["newManufacturerPdfSaved"])
                self.assertTrue(all(not a["pdfRetrieved"] for a in entry["sourceAttempts"]))
                self.assertIn(RECORD, self.rows[model]["sourceSearchRecords"])
        locator = self.entries["S25FL032A"]["newPublicationLocator"]
        self.assertFalse(locator["fullPdfRetrieved"])
        self.assertFalse(locator["versionVerifiedFromFullPdf"])


if __name__ == "__main__":
    unittest.main()
