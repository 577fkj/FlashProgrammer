"""Check the version-specific Microchip 32 Kbit publication review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Microchip32LegacyChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/microchip-32-legacy-review.json")
                                .read_text(encoding="utf-8"))

    def test_individual_publications_and_index(self):
        index = {d["path"]: d for d in json.loads(
            (ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))}
        for document in self.record["documents"]:
            with self.subTest(model=document["model"]), fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 12)
                self.assertIn(document["id"], pdf[0].get_text())
                self.assertIn(document["model"], pdf[0].get_text())
                self.assertEqual(index[document["path"]]["role"], "cited")
                self.assertEqual(index[document["path"]]["pages"], list(range(1, 12)))
                self.assertIn(document, self.reviews[document["model"]]["documents"])
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_version_specific_address_clock_and_write_limits(self):
        for model, minimum in (("24AA32", 1800), ("24LC32", 2500)):
            with self.subTest(model=model):
                facts = self.record["versionFacts"][model]
                self.assertEqual(facts["geometry"]["capacityBytes"], 4096)
                self.assertEqual(facts["geometry"]["physicalPageBytes"], 8)
                self.assertEqual(facts["geometry"]["writeCacheBytes"], 64)
                self.assertEqual(facts["supplyAndClock"]["standardMode"], {
                    "supplyMv": {"min": minimum, "max": 6000}, "maxClockHz": 100000})
                self.assertEqual(facts["supplyAndClock"]["fastMode"], {
                    "supplyMv": {"min": 4500, "max": 6000}, "maxClockHz": 400000})
                self.assertEqual(facts["addressing"]["wordAddressBytes"], 2)
                self.assertEqual(facts["addressing"]["wordAddressBits"], 12)
                self.assertEqual(facts["addressing"]["addressHighByteMustBeZeroMask"], "F0")
                self.assertEqual(facts["writeAndRead"]["fullCacheWriteMaxMs"], 40)
                self.assertEqual(facts["writeAndRead"]["writeCycleMaxMsPerPhysicalPage"], 5)
                self.assertTrue(facts["writeAndRead"]["randomReadUsesRepeatedStart"])
                self.assertFalse(facts["writeAndRead"]["wpPin"])
                self.assertIn(facts, self.reviews[model]["revisionFacts"])

    def test_document_statements_keep_their_own_version(self):
        for model in ("24AA32", "24LC32"):
            statements = self.record["versionFacts"][model]["documentStatements"]
            self.assertEqual(statements["sequentialReadBoundary"]["sequentialReadLastNamedAddress"],
                             "07FF")
            endurance = statements["standardBlockEndurance"]
            self.assertEqual(endurance["featuresGuaranteedCycles"], 1000000)
            self.assertEqual(endurance["acTablePrintedColumn"], "Max")
            self.assertEqual(endurance["splitEnduranceSectionGuaranteedCycles"], 100000)
            with fitz.open(ROOT / self.record["versionFacts"][model]["document"]) as pdf:
                self.assertIn("07FF", pdf[7].get_text())
                self.assertIn("unused memory space", pdf[7].get_text())
                self.assertIn("1,000,000", pdf[0].get_text())
                self.assertIn("100,000", pdf[5].get_text())
        ordering = self.record["versionFacts"]["24AA32"]["documentStatements"]["orderingCapacity"]
        self.assertEqual(ordering["descriptionCapacityBits"], 32768)
        self.assertEqual(ordering["orderingTableCapacityBits"], 16384)
        self.assertNotIn("orderingCapacity",
                         self.record["versionFacts"]["24LC32"]["documentStatements"])

    def test_unresolved_models_retain_catalog_configuration(self):
        for model, page_bytes in (("24AA32", 8), ("24LC32", 32)):
            chip = self.chips[model]
            self.assertEqual(chip["geometry"], {"capacityBytes": 4096, "pageBytes": page_bytes})
            self.assertEqual(chip["voltageMv"]["selected"], 5000)
            self.assertEqual(chip["clockHz"], 0)
            self.assertNotIn("i2cRead", chip)
            self.assertNotIn("profile", chip)
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
            self.assertTrue(self.reviews[model]["remainingFields"])
            self.assertTrue(self.reviews[model]["historicalRevisionRemainingFields"])
        self.assertTrue(all(not d["resolved"] for d in self.record["fieldDifferences"]))
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
