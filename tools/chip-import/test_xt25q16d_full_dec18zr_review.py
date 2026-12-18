import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class XtxQ16FullManualChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/xt25q16d-full-dec18zr-review.json")
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "XT25Q16D")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["key"] == cls.chip["key"])

    def test_exact_full_manual_and_revision(self):
        doc = self.row["documents"][-1]
        self.assertEqual((doc["model"], doc["version"], doc["publicationDate"], doc["pageCount"]),
                         ("XT25Q16D", "Rev.1.0", "2020-11-30", 81))
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 81)
            self.assertIn("XTX Technology Limited", pdf[0].get_text())
            self.assertIn("Nov 30, 2020", pdf[80].get_text())
            self.assertIn("last 256 data bytes", pdf[35].get_text())
        self.assertIn(doc["url"], [s["location"] for s in self.chip["source"]])

    def test_supply_and_ac_limits_preserve_publication_scope(self):
        facts = self.row["protocolFacts"]
        self.assertEqual([(x["minMv"], x["maxMv"]) for x in facts["operatingRangeByPublication"]],
                         [(1650, 2100), (1650, 2000)])
        self.assertEqual(self.row["verifiedValues"]["voltageMv.operatingRange"], {"min": 1650, "max": 2000})
        self.assertEqual(self.chip["voltageMv"], {"selected": 1800})
        tables = facts["acLimitsByTemperature"]
        self.assertEqual([t["maxTimeMs"]["block32KiB"] for t in tables], [1600, 2000])
        self.assertEqual([t["maxTimeMs"]["block64KiB"] for t in tables], [3500, 4300])
        self.assertEqual([t["maxClockHz"]["otherSTR"] for t in tables], [108000000, 104000000])
        host = facts["host"]
        for table in tables:
            self.assertLessEqual(host["clockHz"], table["maxClockHz"]["03"])
            self.assertGreaterEqual(host["proposedProgramTimeoutMs"], table["maxTimeMs"]["pageProgram"])
            for opcode, field in [("20", "sector4KiB"), ("52", "block32KiB"), ("D8", "block64KiB")]:
                self.assertGreaterEqual(host["proposedEraseTimeoutMs"][opcode], table["maxTimeMs"][field])

    def test_standard_frames_and_status_masks(self):
        facts = self.row["protocolFacts"]
        self.assertEqual(self.chip["idMatch"], [{"value": "0B6015", "mask": "FFFFFF"}])
        self.assertEqual(facts["standardSpi"]["addressBytes"], 3)
        self.assertEqual(facts["standardSpi"]["programMaximumBytes"], 256)
        self.assertEqual(facts["standardSpi"]["readDummyBytes"], 0)
        self.assertEqual(facts["status"]["suspendMaskSr2"], "84")
        self.assertEqual(facts["status"]["intrinsicReadOnlyMasks"], ["03", "A4", "19"])
        self.assertFalse(facts["status"]["statusWriteAllowedDuringSuspend"])
        self.assertEqual(self.chip["statusRegisters"]["writeCommands"], [
            {"command": "01", "registers": [0]}, {"command": "31", "registers": [1]},
            {"command": "11", "registers": [2]}])
        self.assertEqual([r["editableMask"] for r in self.chip["statusRegisters"]["registers"]], ["1C", "00", "00"])

    def test_remaining_ordering_and_timing_conditions_keep_partial_status(self):
        facts = self.row["protocolFacts"]
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(len(self.row["remainingFields"]), 3)
        self.assertTrue(facts["permanentLock"]["sfdpAdvertised"])
        self.assertEqual(facts["permanentLock"]["sfdpBit"], 13)
        self.assertTrue(facts["permanentLock"]["srpOneTimeModeRequiresSpecialOrder"])
        self.assertFalse(facts["permanentLock"]["exactOrderingScopeSpecified"])
        self.assertEqual((facts["resumeToSuspend"]["sfdpIntervalUs"],
                          facts["resumeToSuspend"]["acMinimumUs"]), (64, 120))
        self.assertNotIn("profile", self.chip)
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
