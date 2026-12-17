"""Validate S-34C02B and S-34C04A publication and memory-protocol records."""
import copy
import json
from pathlib import Path
import unittest

import jsonschema


ROOT = Path(__file__).resolve().parents[2]


class AblicSpdReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.catalog = json.loads((ROOT / "chips.json").read_text(encoding="utf-8"))
        cls.chips = {x["model"]: x for x in cls.catalog["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.report = json.loads((ROOT / "datasheets/ablic-spd-review.json").read_text(encoding="utf-8"))
        cls.schema = json.loads((ROOT / "chips.schema.json").read_text(encoding="utf-8"))

    def test_exact_publications_and_complete_review(self):
        for model, pages, capacity, supply in (
                ("S-34C02B", 26, 256, 5000), ("S-34C04A", 27, 512, 3300)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                doc = record["documents"][0]
                self.assertEqual((record["status"], record["remainingFields"]), ("reviewed", []))
                self.assertEqual((doc["model"], doc["pageCount"]), (model, pages))
                self.assertEqual(doc["textReviewPages"], list(range(1, pages + 1)))
                self.assertTrue((ROOT / doc["path"]).is_file())
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=16))
                self.assertEqual(chip["voltageMv"]["selected"], supply)
                self.assertEqual(chip["clockHz"], 100000)
                self.assertEqual(chip["idMatch"], [])
        self.assertEqual(self.chips["S-34C04A"]["manufacturer"], "ABLIC")
        self.assertEqual(self.reviews["S-34C02B"]["verifiedValues"]["manufacturerName"],
                         "SII Semiconductor Corporation")

    def test_memory_operations_and_disabled_protection_changes(self):
        for model in ("S-34C02B", "S-34C04A"):
            chip, record = self.chips[model], self.reviews[model]
            protocol = chip["i2cRead"]
            self.assertEqual(chip["features"]["i2c"], dict(byteReadWrite=True, address=True))
            self.assertEqual((protocol["baseAddress7Bit"], protocol["wordAddressBytes"],
                              protocol["wordAddressBits"], protocol["bankAddressBits"],
                              protocol["pinAddressBits"]), (80, 1, 8, 0, 3))
            self.assertEqual((protocol["writeCompletion"], protocol["writeCycleTimeoutMs"]), ("ack-poll", 10))
            facts = record["protocolFacts"]["hostMemoryAccess"]
            self.assertEqual((facts["pageWriteBytes"], facts["writeCycleMaxMs"],
                              facts["hostWriteTimeoutMs"], facts["independentReadSamples"]), (16, 5, 10, 2))
            self.assertEqual(facts["pollingDirection"], "write")
            self.assertTrue(facts["readBackAfterEveryWrite"])
            self.assertFalse(facts["protectionChangeCommandsEnabled"])
            self.assertEqual(record["protocolFacts"]["softwareProtectionDeviceTypeIdentifier"], "0110")

    def test_two_window_commands_and_cleanup(self):
        self.assertNotIn("pageSelectStrategy", self.chips["S-34C02B"]["i2cRead"])
        facts = self.reviews["S-34C04A"]["protocolFacts"]["hostMemoryAccess"]
        self.assertEqual(self.chips["S-34C04A"]["i2cRead"]["pageSelectStrategy"], "spd-256")
        self.assertEqual(facts["pageSelectAddresses7Bit"], [54, 55])
        self.assertEqual(facts["pageSelectControlBytesHex"], ["6C", "6E"])
        self.assertEqual(facts["pageSelectDataBytesHex"], "0000")
        self.assertEqual((facts["finalPageSelection"], facts["cleanupCancellationToken"]), (0, "None"))
        self.assertTrue(facts["pageSelectBroadcast"])
        self.assertTrue(facts["selectBeforeEveryReadSample"])
        self.assertTrue(facts["selectBeforeEveryPageWriteAndReadback"])

    def test_schema_accepts_only_the_declared_spd_layout(self):
        jsonschema.Draft202012Validator(self.schema).validate(self.catalog)
        for field, value in (("pageSelectStrategy", "unknown"), ("wordAddressBytes", 2),
                             ("wordAddressBits", 9), ("bankAddressBits", 1), ("pinAddressBits", 2)):
            chip = copy.deepcopy(self.chips["S-34C04A"])
            chip["i2cRead"][field] = value
            with self.subTest(field=field), self.assertRaises(jsonschema.ValidationError):
                jsonschema.Draft202012Validator({"$defs": self.schema["$defs"],
                                                "$ref": "#/$defs/selectionChip"}).validate(chip)
        chip = copy.deepcopy(self.chips["S-34C04A"])
        chip["bus"] = "I2C_EEPROM"
        with self.assertRaises(jsonschema.ValidationError):
            jsonschema.Draft202012Validator({"$defs": self.schema["$defs"],
                                            "$ref": "#/$defs/selectionChip"}).validate(chip)

    def test_saved_images_and_source_attempts(self):
        self.assertEqual(len(self.report["items"]), 2)
        images = [image for item in self.report["items"] for image in item["visualReviewImages"]]
        self.assertEqual(len(images), 8)
        for path in images:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1048576)
        self.assertEqual([x["httpStatus"] for x in self.report["sourceAttempts"]], [404, 200])
        self.assertFalse(any(x["researchResultsReceived"] for x in json.loads(
            (ROOT / "datasheets/research-status.json").read_text(encoding="utf-8"))["parallelResearchObstacles"][-1:]))


if __name__ == "__main__":
    unittest.main()
