import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/spansion-a3-dec18zzf-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class SpansionEarlierPublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entry, = cls.record["entries"]
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}

    def test_original_publisher_revision_and_page_scope(self):
        document = self.entry["document"]
        self.assertEqual(document["publisher"], "Spansion LLC")
        self.assertEqual(document["version"], "Revision A Amendment 3")
        self.assertEqual(document["publicationDate"], "2005-03-03")
        self.assertEqual(document["pageCount"], 42)
        self.assertEqual(document["manufacturerPageCount"], 41)
        self.assertEqual(document["excludedDistributorPages"], [42])
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 42)
            self.assertIn("Amendment  3", pdf[0].get_text())
            self.assertIn("Spansion LLC", pdf[2].get_text())
            self.assertIn("Copyright © 2004-2005 Spansion LLC", pdf[40].get_text())
            self.assertIn("Find price and stock options", pdf[41].get_text())
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[document["path"]]["pageCount"], 42)

    def test_protection_table_uses_all_eight_literal_codes(self):
        protection = self.entry["protection"]
        self.assertEqual(protection["pages"], [14, 20, 21])
        self.assertEqual(protection["protectedBytesByBpCode"],
                         [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 2097152])
        self.assertEqual(protection["protectedFirstAddressByBpCode"],
                         [None, "1F0000", "1E0000", "1C0000", "180000", "100000", "000000", "000000"])
        self.assertEqual(protection["distinctNonzeroSizes"], 6)
        self.assertEqual(protection["distinctSizesIncludingUnprotected"], 7)
        self.assertEqual(protection["a3ProseProtectionLevels"], 7)
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            self.assertIn("1F0000h-1FFFFFh", pdf[13].get_text())
            self.assertIn("one of seven levels of protection", pdf[20].get_text())

    def test_later_revision_summary_remains_unresolved(self):
        row = self.rows["S25FL016A"]
        self.assertEqual(row["status"], "fields-reviewed")
        self.assertEqual(row["remainingFields"], ["protection-size summary"])
        self.assertEqual(self.entry["remainingFields"], row["remainingFields"])
        self.assertFalse(self.entry["resolvesAllRemainingFields"])
        self.assertEqual(self.entry["currentRevisionComparison"]["summaryNonzeroSizes"], 5)
        self.assertEqual(self.entry["currentRevisionComparison"]["tableNonzeroSizes"], 6)
        self.assertIn(RECORD, row["sourceSearchRecords"])

    def test_id_revision_history_does_not_replace_the_catalog_id(self):
        history = self.entry["identificationHistory"]
        self.assertEqual(history["revisionHistoryPages"], [41])
        self.assertEqual(history["a2CapacityByte"], "15")
        self.assertEqual(history["a3CapacityByte"], "14")
        self.assertEqual(self.chips["S25FL016A"]["idMatch"], [{"value": "010214", "mask": "FFFFFF"}])
        self.assertFalse(self.entry["catalogFieldsChanged"])
        self.assertEqual(self.chips["S25FL016A"]["statusRegisters"]["registers"][0]["editableMask"], "1C")

    def test_missing_exact_publications_preserve_two_existing_states(self):
        unresolved = {x["model"]: x for x in self.record["unresolvedSourceSearches"]}
        self.assertEqual(set(unresolved), {"FM24128", "N25Q016", "PM25LD040"})
        for model, entry in unresolved.items():
            with self.subTest(model=model):
                self.assertEqual(self.rows[model]["status"], entry["status"])
                self.assertFalse(entry["manufacturerMappingOrCorrectionConfirmed"])
                self.assertFalse(entry["catalogFieldsChanged"])
                self.assertIn(RECORD, self.rows[model]["sourceSearchRecords"])
        self.assertNotIn("statusRegisters", self.chips["N25Q016"])
        self.assertEqual(self.chips["FM24128"]["model"], "FM24128")
        self.assertTrue(any(not x["pdfRetrieved"] and x.get("httpStatus") == 200
                            for x in unresolved["PM25LD040"]["sourceAttempts"]))

    def test_failed_same_model_delegation_is_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzf" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn("Unknown model gpt-6.1-sol", obstacle["result"])
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
