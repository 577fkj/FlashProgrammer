"""Check the exact AK93C55 lineup facts without transferring suffix timing."""
import json
from pathlib import Path
import unittest

import fitz

ROOT = Path(__file__).resolve().parents[2]


class AkmCmosLineupChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/akm-cmos-lineup-review.json")
                                .read_text(encoding="utf-8"))
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}

    def test_undated_original_scan_and_inspected_image(self):
        document = self.record["documents"][0]
        self.assertIsNone(document["publicationDate"])
        self.assertEqual(document["printedPages"], [60])
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 1)
        image = self.record["images"][0]
        self.assertTrue(image["inspected"])
        self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_base_model_organization_and_supply(self):
        fact = self.record["facts"][0]
        self.assertEqual(fact["physicalModel"], "AK93C55")
        self.assertEqual(fact["capacityBytes"], 256)
        self.assertEqual(fact["organizationWords"], 128)
        self.assertEqual(fact["organizationBits"], 16)
        self.assertEqual(fact["supplyMv"], {"min": 2500, "max": 5500})
        self.assertEqual(fact["selectedSupplyMv"], 5000)
        self.assertTrue(fact["selectedSupplyValid"])
        self.assertEqual(len(fact["packageAvailability"]), 4)
        self.assertEqual(self.chips["AK93C55@16"]["geometry"]["capacityBytes"], 256)

    def test_missing_programming_details_remain_partial(self):
        fact = self.record["facts"][0]
        for field in ("programmingUnitDocumented", "addressFramesDocumented",
                      "maximumClockDocumented", "maximumWriteCycleDocumented"):
            self.assertFalse(fact[field])
        self.assertEqual(self.reviews["AK93C55@16"]["status"], "fields-reviewed")
        self.assertTrue(self.reviews["AK93C55@16"]["remainingFields"])
        self.assertEqual(self.reviews["AK93C55@8"]["status"], "pending")
        self.assertNotIn("microwireProtocol", self.chips["AK93C55@16"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
