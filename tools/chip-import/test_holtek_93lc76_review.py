"""Check the exact-model Holtek HT93LC76 catalog and instruction review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Holtek93LC76Checks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/holtek-93lc76-review.json")
                                .read_text(encoding="utf-8"))

    def test_exact_publication_and_inspected_pages(self):
        document = self.record["documents"][0]
        self.assertEqual(document["publicationDate"], "1997-07-16")
        self.assertEqual(document["pageCount"], 11)
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 11)
            self.assertIn("HT93LC76/LC86", pdf[0].get_text())
            self.assertIn("16th July", pdf[0].get_text())
            self.assertIn("Instruction Set for HT93LC76", pdf[7].get_text())
            self.assertIn("XA9", pdf[7].get_text())
            self.assertIn("XA8", pdf[7].get_text())
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)
        index = json.loads((ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))
        cited = next(d for d in index if d["path"] == document["path"])
        self.assertEqual((cited["role"], cited["pageCount"]), ("cited", 11))

    def test_organization_and_programming_unit(self):
        for bits, words, unit in ((8, 1024, 1), (16, 512, 2)):
            model = f"HT93LC76@{bits}"
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = self.record["modelFacts"][model]
                self.assertEqual(chip["manufacturer"], "HOLTEK")
                self.assertEqual(chip["bus"], "MICROWIRE")
                self.assertEqual(chip["geometry"], {"capacityBytes": 1024, "pageBytes": unit})
                self.assertEqual(facts["organizationWords"], words)
                self.assertEqual(facts["organizationBits"], bits)
                self.assertEqual(facts["writeUnitBytes"], unit)
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
                self.assertEqual(review["verifiedValues"]["geometry.pageBytes"]["value"], unit)

    def test_all_word_addresses_use_the_leading_dont_care_bit(self):
        for bits, significant, wire in ((8, 10, 11), (16, 9, 10)):
            model = f"HT93LC76@{bits}"
            facts = self.record["modelFacts"][model]
            address = facts["addressing"]
            self.assertEqual(address["significantAddressBits"], significant)
            self.assertEqual(address["addressBits"], wire)
            self.assertEqual(address["addressPrefixBits"], "0")
            self.assertEqual(address["leadingAddressDontCareBits"], 1)
            self.assertEqual(self.reviews[model]["protocolFacts"]["addressBits"], wire)
            for value in range(facts["organizationWords"]):
                frame = "110" + address["addressPrefixBits"] + format(value, f"0{significant}b")
                self.assertEqual(len(frame), 3 + wire)
                self.assertEqual(frame[3], "0")
                self.assertEqual(int(frame[4:], 2), value)
            self.assertEqual(facts["commands"]["writeEnableClocks"], 3 + wire)
            self.assertEqual(facts["commands"]["writeEnableTrailingDontCareBits"], wire - 2)
            self.assertEqual(facts["commands"]["writeEnablePrefixBits"], "10011")
            self.assertEqual(facts["commands"]["writeDisablePrefixBits"], "10000")
            self.assertEqual(facts["commands"]["readDummyBits"], 1)

    def test_supply_timing_and_protection_conditions(self):
        for model in self.record["models"]:
            facts = self.record["modelFacts"][model]
            self.assertEqual(facts["supply"]["readOperatingRangeMv"], {"min": 2000, "max": 5500})
            self.assertEqual(facts["supply"]["writeOperatingRangeMv"], {"min": 2400, "max": 5500})
            limits = facts["acLimitsByDocument"][0]["limits"]
            self.assertEqual(limits[0]["maxClockHz"], 2000000)
            self.assertEqual(limits[0]["maxWordWriteMs"], 5)
            self.assertEqual(limits[0]["csDeselectMinNs"], 250)
            self.assertEqual(limits[1]["maxClockHz"], 500000)
            self.assertEqual(limits[1]["maxWordWriteMs"], 5)
            self.assertEqual(limits[2]["maxClockHz"], 250000)
            self.assertNotIn("maxWordWriteMs", limits[2])
            self.assertTrue(facts["programming"]["powerUpWritesDisabled"])
            self.assertEqual(facts["programming"]["pePin"], 7)
            self.assertEqual(facts["programming"]["programmingEnabledPe"], "VDD or floating")
            self.assertEqual(facts["programming"]["programmingInhibitedPe"], "VSS")
            self.assertEqual(facts["programming"]["writeAllGuaranteedSupplyMv"],
                             {"min": 4500, "max": 5500})
            chip = self.chips[model]
            self.assertEqual(chip["voltageMv"]["selected"], 5000)
            self.assertEqual(chip["clockHz"], 0)
            self.assertNotIn("microwireProtocol", chip)
            self.assertNotIn("profile", chip)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
