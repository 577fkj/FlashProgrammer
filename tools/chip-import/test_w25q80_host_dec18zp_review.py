import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class W25Q80HostPolicyChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/w25q80-host-dec18zp-review.json")
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == cls.record["model"])
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["key"] == cls.chip["key"])

    def test_complete_review_uses_existing_protocol_and_documented_supply(self):
        self.assertEqual(self.row["status"], "reviewed")
        self.assertEqual(self.row["remainingFields"], [])
        self.assertEqual(self.chip["profile"], "nor-111-3byte")
        self.assertEqual(self.chip["clockHz"], 468750)
        self.assertEqual(self.chip["voltageMv"], {"selected": 2700, "min": 2700, "max": 3600})
        self.assertEqual(len(self.record["documents"]), 3)
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_host_budgets_cover_each_physical_model_and_temperature_column(self):
        facts = load("datasheets/winbond-merged-dec18zg-review.json")["modelFacts"]
        limits = self.record["protocolFacts"]
        self.assertEqual(limits["maxTimeUs"]["program"], 4000)
        for model in ["W25Q80BV", "W25Q80DV"]:
            timing = facts[model]["algorithmMaximumTimes"]
            self.assertGreaterEqual(self.chip["timeoutsMs"]["program"], timing["pageProgramMaxMs"])
            for erase, field in zip(self.chip["geometry"]["eraseTypes"], [
                    "sector4KiBEraseMaxMs", "block32KiBEraseMaxMs", "block64KiBEraseMaxMs"]):
                self.assertGreaterEqual(erase["timeoutMs"], timing[field])
        later = facts["W25Q80DV"]["laterMaximumTimes"]
        self.assertGreaterEqual(self.chip["timeoutsMs"]["program"], max(later["pageProgramMaxMs"]))
        for actual, maximum in zip(self.chip["geometry"]["eraseTypes"], [500, 1500, 1000]):
            self.assertGreaterEqual(actual["timeoutMs"], maximum)
        self.assertEqual(self.chip["timeoutBasis"], "host-policy")

    def test_status_write_permissions_and_otp_bits_remain_separate(self):
        status = self.chip["statusRegisters"]
        self.assertEqual(status["writeCommands"], [{"command": "01", "registers": [0, 1]}])
        self.assertEqual(status["registers"][1]["bits"][2], "LB0 (BV)/Reserved (DV)")
        self.assertEqual(status["registers"][1]["readOnlyMask"], "87")
        self.assertEqual(status["registers"][1]["editableMask"], "40")


if __name__ == "__main__":
    unittest.main()
