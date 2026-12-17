"""Check the exact-model Holtek HT93C46/C56/C66 x16 review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Holtek93C1997Checks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/holtek-93c-1997-review.json")
                                .read_text(encoding="utf-8"))

    def test_original_publications_and_inspected_pages(self):
        index = {d["path"]: d for d in json.loads(
            (ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))}
        self.assertEqual([d["pageCount"] for d in self.record["documents"]], [9, 10])
        for document in self.record["documents"]:
            self.assertEqual(document["publisher"], "Holtek")
            self.assertEqual(document["publicationDate"], "1997-07-16")
            self.assertEqual(index[document["path"]]["role"], "cited")
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn("16th July", pdf[0].get_text())
                self.assertIn("HT93C", pdf[0].get_text())
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_three_catalog_geometries_and_complete_review_states(self):
        for physical, words in (("HT93C46", 64), ("HT93C56", 128), ("HT93C66", 256)):
            model = physical + "@16"
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                self.assertEqual(chip["manufacturer"], "HOLTEK")
                self.assertEqual(chip["bus"], "MICROWIRE")
                self.assertEqual(chip["geometry"], {"capacityBytes": words * 2, "pageBytes": 2})
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
                facts = self.record["modelFacts"][model]
                self.assertEqual(facts["organizationBits"], 16)
                self.assertEqual(facts["organizationWords"], words)
                self.assertEqual(facts["writeUnitBytes"], 2)
                self.assertEqual(review["selectionSettings"], {"clockHz": 0, "supplyMv": 5000, "idMatch": []})

    def test_all_register_address_frames_and_enable_command_lengths(self):
        for model, wire, significant in (
            ("HT93C46@16", 6, 6), ("HT93C56@16", 8, 7), ("HT93C66@16", 8, 8),
        ):
            facts = self.record["modelFacts"][model]
            protocol = facts["protocol"]
            self.assertEqual(protocol["addressBits"], wire)
            self.assertEqual(protocol["significantAddressBits"], significant)
            self.assertEqual(protocol["leadingAddressDontCareBits"], wire - significant)
            for address in range(facts["organizationWords"]):
                frame = "110" + protocol["addressPrefixBits"] + format(address, f"0{significant}b")
                self.assertEqual(len(frame), 3 + wire)
                self.assertEqual(int(frame[3:], 2), address)
            self.assertEqual(protocol["writeEnableClocks"], 3 + wire)
            self.assertEqual(protocol["writeEnableTrailingDontCareBits"], wire - 2)
            self.assertEqual(protocol["writeEnablePrefixBits"], "10011")
            self.assertEqual(protocol["writeDisablePrefixBits"], "10000")
            self.assertEqual(protocol["eraseAllPrefixBits"], "10010")
            self.assertEqual(protocol["writeAllPrefixBits"], "10001")

    def test_ac_limits_and_programming_read_behavior(self):
        for facts in self.record["modelFacts"].values():
            limit = facts["acLimitsByDocument"][0]["limits"][0]
            self.assertEqual(limit["supplyMv"], {"min": 4500, "max": 5500})
            self.assertEqual(limit["temperatureRangeC"], {"min": -40, "max": 85})
            self.assertEqual(limit["maxClockHz"], 2000000)
            self.assertEqual(limit["maxWordWriteMs"], 2)
            self.assertEqual(limit["csDeselectMinNs"], 100)
            self.assertEqual(limit["statusValidMaxNs"], 100)
            self.assertEqual(limit["dataOutputDelayToOneMaxNs"], 400)
            protocol = facts["protocol"]
            self.assertTrue(protocol["powerUpWritesDisabled"])
            self.assertTrue(protocol["powerDownWritesDisabled"])
            self.assertTrue(protocol["autoEraseBeforeWrite"])
            self.assertTrue(protocol["readAddressAutoIncrement"])
            self.assertTrue(protocol["readAddressWrapsWithinArray"])
            self.assertTrue(protocol["readIndependentOfWriteEnable"])
            self.assertEqual(protocol["readDummyBits"], 1)
            self.assertEqual(protocol["readDummyValue"], 0)
            self.assertEqual(protocol["commandInputClockEdge"], "rising")
            self.assertEqual(protocol["dataOutputClockEdge"], "rising")
            self.assertEqual(protocol["readOpcodeBits"], "10")
            self.assertEqual(protocol["writeOpcodeBits"], "01")
            self.assertEqual(protocol["eraseOpcodeBits"], "11")

    def test_package_pin_variants_and_execution_scope(self):
        single = self.record["modelFacts"]["HT93C46@16"]["protocol"]
        self.assertFalse(single["organizationSelectable"])
        self.assertEqual(single["packagePinVariants"]["A"]["NC"], [6, 7])
        self.assertEqual(single["packagePinVariants"]["B"]["NC"], [1, 8])
        for model in ("HT93C56@16", "HT93C66@16"):
            protocol = self.record["modelFacts"][model]["protocol"]
            pins = protocol["packagePinVariants"]
            self.assertEqual(pins["A"]["ORG"], 6)
            self.assertEqual(pins["B"]["ORG"], 8)
            self.assertNotIn("ORG", pins["C"])
            self.assertNotIn("ORG", pins["D"])
            self.assertEqual(pins["D"]["NC"], [1, 8])
            self.assertEqual(protocol["selectedOrganizationByPackage"]["A"], "ORG tied to VDD")
        for model in self.record["models"]:
            self.assertNotIn("profile", self.chips[model])
            self.assertNotIn("microwireProtocol", self.chips[model])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])
        self.assertFalse(self.record["packagePinLayoutSelected"])


if __name__ == "__main__":
    unittest.main()
