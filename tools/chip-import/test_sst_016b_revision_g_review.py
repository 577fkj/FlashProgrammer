"""Check SST26VF016B revision G, scope and unchanged partial review status."""
import json
from pathlib import Path
import unittest

import fitz

ROOT = Path(__file__).resolve().parents[2]


class Sst016BRevisionGChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/sst-016b-revision-g-review.json")
                                .read_text(encoding="utf-8"))
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}

    def test_exact_revision_and_history(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "DS20005262G")
        self.assertEqual(document["publicationDate"], "2022-01")
        self.assertEqual(document["physicalModels"], ["SST26VF016B"])
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 84)
            self.assertIn("DS20005262G", pdf[0].get_text())
            self.assertIn("Revision G (January 2022)", pdf[59].get_text())
            self.assertIn("Removed the SST26VF016BA", pdf[59].get_text())

    def test_distinct_documented_protection_lengths(self):
        fact = self.record["facts"][0]
        self.assertEqual(fact["protectionRegisterBits"], 48)
        self.assertEqual(fact["commandTableMaxProtectionDataCycles"], 6)
        self.assertEqual(fact["writeProtectionDescriptionDataCycles"], 18)
        self.assertEqual(fact["nonvolatileLockDescriptionDataCycles"], 18)
        self.assertEqual(fact["statusWriteDataCycles"], 2)
        self.assertEqual(fact["statusWriteAcceptedCycle"], 2)
        self.assertFalse(fact["executableProtectionTransferLengthConfigured"])
        with fitz.open(ROOT / fact["document"]) as pdf:
            self.assertIn("1 to 6", pdf[13].get_text())
            self.assertIn("18 cycles", pdf[35].get_text())
            self.assertIn("18 cycles", pdf[37].get_text())

    def test_partial_scope_and_failed_downloads(self):
        for model in self.record["models"]:
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
            self.assertTrue(self.reviews[model]["remainingFields"])
            self.assertNotIn("profile", self.chips[model])
        attempts = self.record["retrievalAttempts"]
        self.assertTrue(any(a.get("httpStatus") == 403 for a in attempts))
        for attempt in attempts:
            if not attempt["manufacturerPdfObtained"]:
                self.assertFalse(attempt["appliedToCatalog"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
