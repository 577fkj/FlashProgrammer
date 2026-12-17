"""Check the exact National Semiconductor fixed-x16 model review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class NscMicrowire1996Checks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/nsc-microwire-1996-review.json")
                                .read_text(encoding="utf-8"))

    def test_original_publisher_revision_and_page_references(self):
        index = {d["path"]: d for d in json.loads(
            (ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))}
        self.assertEqual([d["pageCount"] for d in self.record["documents"]], [11, 10])
        for document in self.record["documents"]:
            self.assertEqual(document["publisher"], "National Semiconductor")
            self.assertEqual(document["version"], "TL/D/10751, August 1996")
            self.assertEqual(document["pages"], list(range(1, 9)))
            self.assertEqual(index[document["path"]]["role"], "cited")
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn("August 1996", pdf[0].get_text())
                self.assertIn("16-bit", pdf[0].get_text())
                self.assertIn("Address bit A7", pdf[4].get_text())
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_three_exact_fixed_x16_catalog_entries(self):
        for physical, words, wire, significant in (
            ("NM93C46", 64, 6, 6),
            ("NM93C56", 128, 8, 7),
            ("NM93C66", 256, 8, 8),
        ):
            model = physical + "@16"
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = self.record["modelFacts"][model]
                self.assertEqual(chip["manufacturer"], "NSC")
                self.assertEqual(chip["geometry"], {"capacityBytes": words * 2, "pageBytes": 2})
                self.assertEqual(chip["bus"], "MICROWIRE")
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
                self.assertEqual(facts["organizationWords"], words)
                self.assertEqual(facts["organizationBits"], 16)
                self.assertEqual(facts["writeUnitBytes"], 2)
                self.assertEqual(len(review["revisionFacts"]), 2)
                for revision in review["revisionFacts"]:
                    self.assertEqual(revision["addressBits"], wire)
                    self.assertEqual(revision["significantAddressBits"], significant)
                self.assertEqual(set(review["selectionSettings"]), {"clockHz", "supplyMv", "idMatch"})
                self.assertEqual(review["selectionSettings"], {"clockHz": 0, "supplyMv": 5000, "idMatch": []})
                self.assertNotIn("profile", chip)
                self.assertNotIn("microwireProtocol", chip)

    def test_all_word_address_frames_and_seven_instructions(self):
        for model, facts in self.record["modelFacts"].items():
            with self.subTest(model=model):
                protocol = facts["protocol"]
                wire, significant = protocol["addressBits"], protocol["significantAddressBits"]
                for address in range(facts["organizationWords"]):
                    frame = "110" + protocol["addressPrefixBits"] + format(address, f"0{significant}b")
                    self.assertEqual(len(frame), 3 + wire)
                    self.assertEqual(int(frame[3:], 2), address)
                self.assertEqual(protocol["writeEnableClocks"], 3 + wire)
                self.assertEqual(protocol["writeEnableTrailingDontCareBits"], wire - 2)
                self.assertEqual(protocol["readDummyBits"], 1)
                self.assertEqual(protocol["readDummyValue"], 0)
                self.assertEqual(protocol["writeDataBits"], 16)
                self.assertEqual(protocol["readOpcodeBits"], "10")
                self.assertEqual(protocol["writeOpcodeBits"], "01")
                self.assertEqual(protocol["eraseOpcodeBits"], "11")
                self.assertEqual(protocol["writeEnablePrefixBits"], "10011")
                self.assertEqual(protocol["writeDisablePrefixBits"], "10000")
                self.assertEqual(protocol["eraseAllPrefixBits"], "10010")
                self.assertEqual(protocol["writeAllPrefixBits"], "10001")
                self.assertEqual(protocol["commandInputClockEdge"], "rising")
                self.assertEqual(protocol["dataOutputClockEdge"], "rising")
                self.assertTrue(protocol["powerUpWritesDisabled"])
                self.assertTrue(protocol["autoEraseBeforeWrite"])
                self.assertFalse(protocol["writeAllRequiresPriorErase"])
                self.assertTrue(protocol["readIndependentOfWriteEnable"])
                self.assertNotIn("readAddressAutoIncrement", protocol)

    def test_clock_and_write_limits_retain_temperature_conditions(self):
        for facts in self.record["modelFacts"].values():
            for ac in facts["acLimitsByDocument"]:
                self.assertEqual(ac["pages"], [3, 4])
                limits = ac["limits"]
                self.assertEqual([l["temperatureGrade"] for l in limits], ["standard", "E", "V"])
                self.assertEqual([l["clockHighMinNs"] for l in limits], [250, 300, 300])
                self.assertEqual([l["dataInputSetupMinNs"] for l in limits], [100, 200, 200])
                for limit in limits:
                    self.assertEqual(limit["supplyMv"], {"min": 4500, "max": 5500})
                    self.assertEqual(limit["maxClockHz"], 1000000)
                    self.assertEqual(limit["minimumClockPeriodNs"], 1000)
                    self.assertEqual(limit["maxWordWriteMs"], 10)
                    self.assertEqual(limit["csDeselectMinNs"], 250)
                    self.assertEqual(limit["statusValidMaxNs"], 500)
                    self.assertEqual(limit["dataInputHoldMinNs"], 20)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])

    def test_x8_catalog_entries_remain_unverified(self):
        for physical in ("NM93C46", "NM93C56", "NM93C66"):
            model = physical + "@8"
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                research = review["identityResearch"]
                self.assertEqual(review["status"], "pending")
                self.assertFalse(review.get("verifiedValues"))
                self.assertEqual(chip["manufacturer"], "NCS")
                self.assertEqual(chip["geometry"]["pageBytes"], 16)
                self.assertNotIn("source", chip)
                self.assertEqual(research["documentedOrganizationBits"], 16)
                self.assertEqual(research["catalogOrganizationBits"], 8)
                self.assertFalse(research["catalogOrganizationEstablished"])
                self.assertFalse(research["aSuffixOrganizationTransferred"])
                self.assertFalse(research["appliedToCatalog"])
                self.assertTrue(review["remainingFields"])


if __name__ == "__main__":
    unittest.main()
