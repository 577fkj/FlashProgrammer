"""Check the explicit AK93C45 ordering model and five user instructions."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Akm93C451994Checks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/akm-93c45-1994-review.json")
                                .read_text(encoding="utf-8"))

    def test_original_scan_version_and_inspected_pages(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "0008-E-00, October 1994")
        self.assertEqual(document["publicationDate"], "1994-10")
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 14)
            self.assertIn("ICminer", pdf[0].get_text())
        self.assertEqual(len(self.record["images"]), 14)
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_exact_dip_model_and_fixed_organization(self):
        chip, review = self.chips["AK93C45@16"], self.reviews["AK93C45@16"]
        self.assertEqual(review["status"], "reviewed")
        self.assertEqual(review["remainingFields"], [])
        self.assertEqual(chip["manufacturer"], "AKM")
        self.assertEqual(chip["geometry"], {"capacityBytes": 128, "pageBytes": 2})
        self.assertEqual(review["verifiedValues"]["model"]["value"], "AK93C45")
        self.assertEqual(review["verifiedValues"]["model"]["package"], "8-pin plastic DIP")
        self.assertEqual(review["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         {"min": 2500, "max": 5500})
        self.assertFalse(self.record["aBOrCRevisionTransferred"])

    def test_register_frames_and_restricted_factory_commands(self):
        protocol = self.record["protocolFacts"]
        self.assertEqual(protocol["addressBits"], 6)
        self.assertEqual(protocol["writeEnableClocks"], 9)
        self.assertEqual(protocol["writeEnableTrailingDontCareBits"], 4)
        for address in range(64):
            frame = "110" + format(address, "06b")
            self.assertEqual(len(frame), 9)
            self.assertEqual(int(frame[3:], 2), address)
        self.assertEqual(protocol["readOpcodeBits"], "10")
        self.assertEqual(protocol["writeOpcodeBits"], "01")
        self.assertEqual(protocol["eraseOpcodeBits"], "11")
        self.assertEqual(protocol["writeEnablePrefixBits"], "10011")
        self.assertEqual(protocol["writeDisablePrefixBits"], "10000")
        self.assertFalse(protocol["eraseAllSupportedForUser"])
        self.assertFalse(protocol["writeAllSupportedForUser"])
        self.assertEqual(protocol["factoryOnlyCommands"], ["ERAL", "WRAL"])
        self.assertTrue(protocol["autoEraseBeforeWrite"])
        self.assertTrue(protocol["powerUpWritesDisabled"])
        self.assertEqual(protocol["readDummyBits"], 1)
        self.assertEqual(protocol["readDummyValue"], 0)

    def test_supply_specific_timing_and_execution_scope(self):
        limits = self.record["acLimitsByDocument"][0]["limits"]
        self.assertEqual([l["maxClockHz"] for l in limits], [1000000, 500000])
        self.assertEqual([l["maxWordWriteMs"] for l in limits], [10, 15])
        self.assertEqual([l["dataSetupMinNs"] for l in limits], [200, 400])
        for limit in limits:
            self.assertEqual(limit["temperatureRangeC"], {"min": -30, "max": 70})
            self.assertEqual(limit["csDeselectMinNs"], 250)
            self.assertEqual(limit["statusValidMaxNs"], 500)
        chip = self.chips["AK93C45@16"]
        self.assertEqual(self.reviews["AK93C45@16"]["selectionSettings"],
                         {"clockHz": 0, "supplyMv": 5000, "idMatch": []})
        self.assertNotIn("profile", chip)
        self.assertNotIn("microwireProtocol", chip)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
