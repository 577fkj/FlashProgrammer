"""Check exact SST revision references without adopting ambiguous protection transfers."""
import json
from pathlib import Path
import unittest

import fitz

ROOT = Path(__file__).resolve().parents[2]


class SstProtectionRevisionChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/sst-protection-revisions-dec18c-review.json")
                                .read_text(encoding="utf-8"))
        cls.facts = {f["model"]: f for f in cls.record["facts"]}
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_exact_revisions_and_pdf_counts(self):
        expected = {"DS20005262F": 80, "DS20005218H": 81, "DS20005283C": 96,
                    "DS20006292B": 73, "DS20005430C": 94}
        self.assertEqual(len(self.record["documents"]), 5)
        for document in self.record["documents"]:
            self.assertEqual(document["pageCount"], expected[document["version"]])
            self.assertTrue(document["url"].startswith("https://ww1.microchip.com/"))
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn(document["version"], pdf[0].get_text())

    def test_document_specific_protection_lengths(self):
        expected = {
            "SST26VF016B": (48, 6, 18), "SST26VF016B(A)": (48, 6, 18),
            "SST26VF032B": (80, 18, 18), "SST26VF032B(A)": (80, 18, 18),
            "SST26WF040B": (24, 6, 6), "SST26WF080B": (32, 6, 6),
            "SST26WF064C": (144, 18, 6),
        }
        for model, values in expected.items():
            fact = self.facts[model]["protectionFacts"]
            self.assertEqual((fact["registerBits"], fact["commandTableMaxDataCycles"],
                              fact["writeDescriptionDataCycles"]), values)
            self.assertFalse(fact["executableTransferLengthConfigured"])
            with fitz.open(ROOT / fact["document"]) as pdf:
                prose = pdf[fact["writeDescriptionPages"][0] - 1].get_text()
                self.assertIn("42H", prose)
                self.assertIn("18 cycles" if values[2] == 18 else "six cycles", prose)

    def test_040a_density_and_address_table_are_preserved(self):
        fact = self.facts["SST26VF040A"]["protectionFacts"]
        self.assertEqual(fact["densityColumnLabel"], "8 Mbit")
        self.assertEqual(fact["addressRangeHex"], {"min": "00000", "max": "7FFFF"})
        self.assertEqual(fact["protectedRanges"]["001"], ["70000", "7FFFF"])
        with fitz.open(ROOT / fact["document"]) as pdf:
            text = pdf[9].get_text()
            self.assertIn("8 Mbit", text)
            self.assertIn("70000H-7FFFFH", text)
        self.assertEqual(self.chips["SST26VF040A"]["geometry"]["capacityBytes"], 524288)
        security = self.facts["SST26VF040A"]["securityFacts"]
        self.assertEqual(security["descriptionBytes"], 2048)
        self.assertEqual(security["commandTableMaxDataBytes"], 1024)
        self.assertFalse(security["executableTransferLengthConfigured"])

    def test_model_and_revision_scopes(self):
        document = next(d for d in self.reviews["SST26VF016B(A)"]["documents"]
                        if d["version"] == "DS20005262F")
        self.assertEqual(document["physicalModels"], ["SST26VF016B"])
        self.assertIn("B component only", document["identityScope"])
        history = self.facts["SST26VF016B"]["historyFacts"]
        self.assertTrue(history["B"]["SST26VF016BARemovedFromDocument"])
        self.assertEqual(self.facts["SST26WF064C"]["historyFacts"]["C"]["maxDtrClockHz"],
                         50000000)
        self.assertEqual(self.facts["SST26WF064C"]["protectionFacts"]
                         ["nonvolatileLockDescriptionDataCycles"], 18)

    def test_current_review_states_and_historical_executor_scope(self):
        self.assertEqual(len(self.record["models"]), 8)
        for model in self.record["models"]:
            if model in ("SST26VF032B", "SST26VF032B(A)"):
                self.assertEqual(self.reviews[model]["status"], "reviewed")
                self.assertEqual(self.reviews[model]["activeRevision"], "DS20005218L")
                self.assertEqual(self.reviews[model]["remainingFields"], [])
            else:
                self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
                self.assertTrue(self.reviews[model]["remainingFields"])
            self.assertFalse(self.facts[model]["programEraseExecutorConfigured"])
            self.assertNotIn("profile", self.chips[model])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
