"""Check exact August 1990 ISSI models and their distinct Microwire frames."""
import json
from pathlib import Path
import unittest

import fitz

ROOT = Path(__file__).resolve().parents[2]


class Issi93C1990Checks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads(
            (ROOT / "datasheets/issi-93c-1990-review.json").read_text(encoding="utf-8"))
        cls.facts = {f["model"]: f for f in cls.record["facts"]}

    def test_original_scans_and_inspected_page_sizes(self):
        self.assertEqual(len(self.record["documents"]), 2)
        for document in self.record["documents"]:
            self.assertEqual(document["version"], "Preliminary, August 1990")
            self.assertEqual(document["publicationDate"], "1990-08")
            self.assertIn("/Scans-001/", document["url"])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 12)
        self.assertEqual(len(self.record["images"]), 24)
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_exact_models_and_register_geometry(self):
        for model, capacity, words, address_bits in (
            ("IS93C46@16", 128, 64, 6), ("IS93C66@16", 512, 256, 8),
        ):
            chip, review = self.chips[model], self.reviews[model]
            self.assertEqual(review["status"], "reviewed")
            self.assertEqual(review["remainingFields"], [])
            self.assertEqual(chip["manufacturer"], "ISSI")
            self.assertEqual(chip["geometry"], {"capacityBytes": capacity, "pageBytes": 2})
            protocol = review["protocolFacts"]
            self.assertEqual(protocol["organizationWords"], words)
            self.assertEqual(protocol["organizationBits"], 16)
            self.assertEqual(protocol["addressBits"], address_bits)
            self.assertEqual(protocol["significantAddressBits"], address_bits)
            self.assertNotIn("organizationPin", protocol)
            for address in range(words):
                frame = "110" + format(address, f"0{address_bits}b")
                self.assertEqual(len(frame), 3 + address_bits)
                self.assertEqual(int(frame[3:], 2), address)

    def test_seven_instructions_and_operation_conditions(self):
        for model, clocks, trailing in (
            ("IS93C46@16", 9, 4), ("IS93C66@16", 11, 6),
        ):
            protocol = self.facts[model]["protocolFacts"]
            self.assertEqual(protocol["writeEnableClocks"], clocks)
            self.assertEqual(protocol["writeEnableTrailingDontCareBits"], trailing)
            self.assertEqual(protocol["writeEnablePrefixBits"], "10011")
            self.assertEqual(protocol["writeDisablePrefixBits"], "10000")
            self.assertEqual(protocol["writeAllPrefixBits"], "10001")
            self.assertEqual(protocol["eraseAllPrefixBits"], "10010")
            self.assertEqual(protocol["eraseOpcodeBits"], "11")
            self.assertEqual(protocol["writeDataBits"], 16)
            self.assertTrue(protocol["autoEraseBeforeWrite"])
            self.assertTrue(protocol["powerUpWritesDisabled"])
            self.assertEqual(protocol["readDummyBits"], 1)
            self.assertEqual(protocol["readDummyValue"], 0)
        self.assertTrue(self.facts["IS93C46@16"]["protocolFacts"]["continuousReadDocumented"])
        self.assertFalse(self.facts["IS93C66@16"]["protocolFacts"]["continuousReadDocumented"])
        self.assertTrue(self.facts["IS93C66@16"]["protocolFacts"]["eraseAllBeforeWriteAll"])

    def test_distinct_clock_limits_supply_and_pin_maps(self):
        for model, clock_high in (("IS93C46@16", 400), ("IS93C66@16", 250)):
            fact = self.facts[model]
            limit = fact["acLimitsByDocument"][0]["limits"][0]
            self.assertEqual(limit["supplyMv"], {"min": 4500, "max": 5500})
            self.assertEqual(limit["maxClockHz"], 1000000)
            self.assertEqual(limit["maxWriteCycleMs"], 10)
            self.assertEqual(limit["clockHighMinNs"], clock_high)
            self.assertEqual(limit["clockLowMinNs"], 250)
            self.assertEqual(limit["csDeselectMinNs"], 250)
            self.assertEqual(limit["statusValidMaxNs"], 500)
            self.assertEqual(fact["pinConfigurations"]["SP"]["NC"], [6, 7])
            self.assertEqual(fact["pinConfigurations"]["SJ"]["NC"], [1, 8])
            self.assertFalse(fact["orderingOptions"]["mGradeAcLimitsApplied"])
            self.assertEqual(self.reviews[model]["selectionSettings"],
                             {"clockHz": 0, "supplyMv": 5000, "idMatch": []})
            self.assertNotIn("profile", self.chips[model])
            self.assertNotIn("microwireProtocol", self.chips[model])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])

    def test_unverified_x8_organization_remains_unselected(self):
        self.assertEqual(self.reviews["IS93C46@8"]["status"], "pending")
        self.assertEqual(self.reviews["IS93C66@8"]["status"], "fields-reviewed")
        for model in ("IS93C46@8", "IS93C66@8"):
            review = self.reviews[model]
            self.assertTrue(review["remainingFields"])
            self.assertNotIn("selectionSettings", review)
            self.assertFalse(review["sourceAttempts"][-1]["appliedToCatalog"])
        self.assertEqual(self.reviews["IS93C66@8"]["verifiedValues"]
                         ["referenceModelScope"]["physicalModel"], "IS93C66A")


if __name__ == "__main__":
    unittest.main()
