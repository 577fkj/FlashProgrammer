"""Check ROHM -2.7 ordering-specific fields and retained partial review scope."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class RohmBr25OrderingChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/rohm-br25-27-review.json")
                                .read_text(encoding="utf-8"))
        cls.chips = {c["model"]: c for c in json.loads((ROOT / "chips.json")
                     .read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads((ROOT / "datasheets/review.json")
                       .read_text(encoding="utf-8"))["chips"]}

    def test_exact_short_publication_and_viewed_scan_pages(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "Rev. A")
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 6)
            self.assertEqual(pdf[0].get_text(), "")
            self.assertIn("ROHM", pdf[5].get_text())
        self.assertEqual(len(self.record["reviewedImages"]), 4)
        for image in self.record["reviewedImages"]:
            self.assertTrue(image["viewed"])
            self.assertGreater((ROOT / image["path"]).stat().st_size, 0)
            self.assertLess((ROOT / image["path"]).stat().st_size, 1048576)

    def test_ordering_codes_do_not_transfer_low_voltage_specifications(self):
        for index, fact in enumerate(self.record["facts"]):
            self.assertEqual(fact["capacityBytes"], 128 << index)
            self.assertEqual(fact["operatingSupplyMv"], dict(min=2700, max=5500))
            self.assertEqual(fact["timingBySupply"],
                             [dict(minSupplyMv=2700, maxSupplyMv=5500,
                                   maxClockHz=2100000, maxWriteCycleMs=10),
                              dict(minSupplyMv=4500, maxSupplyMv=5500,
                                   maxClockHz=3000000, maxWriteCycleMs=5)])
            options = fact["orderingCodes"]
            self.assertTrue(all(o.endswith("-2.7") for o in options))
            self.assertEqual(len(options), 1 if fact["physicalModel"] == "BR25320" else 2)
            values = self.reviews[fact["physicalModel"]]["verifiedValues"]
            for option in options:
                self.assertEqual(values["voltageByOrderingOption"][option],
                                 dict(min=2700, max=5500))
            self.assertTrue(any(o.endswith("-1.8")
                                for o in values["voltageByOrderingOption"]))

    def test_power_cycle_conditions_and_disabled_host_selection(self):
        for fact in self.record["facts"]:
            self.assertTrue(fact["powerUpWritesDisabled"])
            self.assertTrue(fact["csHighDuringPowerOnAndOff"])
            self.assertEqual(fact["powerCycleConditions"],
                             [dict(riseTimeLessThanMs=10, offTimeGreaterThanMs=10,
                                   offVoltageLessThanMv=300),
                              dict(riseTimeLessThanMs=100, offTimeGreaterThanMs=10,
                                   offVoltageLessThanMv=200)])
            chip = self.chips[fact["physicalModel"]]
            self.assertEqual(chip["voltageMv"]["selected"], 0)
            self.assertEqual(chip["clockHz"], 0)
            self.assertNotIn("profile", chip)
            self.assertEqual(self.reviews[fact["physicalModel"]]["status"], "fields-reviewed")
            self.assertTrue(self.reviews[fact["physicalModel"]]["remainingFields"])
            self.assertFalse(fact["pageWriteLengthSpecified"])
            self.assertFalse(fact["instructionFramesSpecified"])
            self.assertFalse(fact["statusProtectionLayoutSpecified"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
