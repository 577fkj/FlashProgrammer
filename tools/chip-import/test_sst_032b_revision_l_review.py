"""Check the exact SST26VF032B/BA revision L protection frames and model scope."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Sst032BRevisionLChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/sst-032b-revision-l-review.json")
                                .read_text(encoding="utf-8"))
        cls.chips = {c["model"]: c for c in json.loads((ROOT / "chips.json")
                     .read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads((ROOT / "datasheets/review.json")
                       .read_text(encoding="utf-8"))["chips"]}

    def test_exact_revision_and_manufacturer_history(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "DS20005218L")
        self.assertEqual(document["publicationDate"], "2025-05")
        self.assertEqual(document["physicalModels"], ["SST26VF032B", "SST26VF032BA"])
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 81)
            self.assertIn("DS20005218L", pdf[0].get_text())
            self.assertIn("Revision L (May 2025)", pdf[57].get_text())
            self.assertIn("registers to 10", pdf[57].get_text())
            self.assertIn("1 to 10", pdf[13].get_text())
            self.assertIn("10\ncycles of data", pdf[35].get_text())
            self.assertIn("10 cycles of data", pdf[37].get_text())

    def test_protection_map_covers_the_array_and_eighty_bits(self):
        facts = self.record["facts"]
        mapping = sorted(facts["protectionMap"], key=lambda r: int(r["firstAddressHex"], 16))
        self.assertEqual(len(mapping), 72)
        next_address = 0
        bits = []
        for row in mapping:
            first, last = int(row["firstAddressHex"], 16), int(row["lastAddressHex"], 16)
            self.assertEqual(first, next_address)
            self.assertEqual(last - first + 1, row["sizeBytes"])
            next_address = last + 1
            bits.append(row["writeBit"])
            if "readBit" in row:
                bits.append(row["readBit"])
        self.assertEqual(next_address, 4194304)
        self.assertEqual(sorted(bits), list(range(80)))
        self.assertEqual(facts["defaultProtectionHex"], "5555FFFFFFFFFFFFFFFF")
        self.assertEqual(len(bytes.fromhex(facts["defaultProtectionHex"])), 10)

    def test_distinct_meaningful_bits_and_complete_data_frames(self):
        facts = self.record["facts"]
        self.assertEqual(facts["protectionRegisterBits"], 80)
        self.assertEqual(facts["nonvolatileLockMeaningfulBits"], 72)
        self.assertEqual(facts["readProtectionDataBytes"], 10)
        self.assertEqual(facts["writeProtectionDataBytes"], 10)
        self.assertEqual(facts["nonvolatileLockDataBytes"], 10)
        self.assertEqual(facts["statusWriteDataBytes"], 2)
        self.assertEqual(facts["statusWriteAcceptedDataByte"], 2)
        self.assertFalse(facts["readProtectionWraps"])
        self.assertEqual(facts["readProtectionAfterEndHex"], "00")
        self.assertFalse(facts["executableProtectionTransferConfigured"])

    def test_complete_review_preserves_physical_model_specific_ioc(self):
        for model in self.record["models"]:
            chip, review = self.chips[model], self.reviews[model]
            self.assertEqual(review["status"], "reviewed")
            self.assertEqual(review["remainingFields"], [])
            self.assertEqual(review["activeRevision"], "DS20005218L")
            self.assertEqual(chip["idMatch"], [dict(value="BF2642", mask="FFFFFF")])
            self.assertEqual(review["protocolFacts"]["blockProtection"]["writeDataBytes"], 10)
            self.assertEqual(review["selectionSettings"],
                             dict(clockHz=chip["clockHz"],
                                  supplyMv=chip["voltageMv"]["selected"],
                                  idMatch=chip["idMatch"]))
            self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["SST26VF032B"]["protocolFacts"]["powerUpIOC"], 0)
        self.assertEqual(self.reviews["SST26VF032B(A)"]["protocolFacts"]["powerUpIOCByModel"],
                         {"SST26VF032B": 0, "SST26VF032BA": 1})
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
