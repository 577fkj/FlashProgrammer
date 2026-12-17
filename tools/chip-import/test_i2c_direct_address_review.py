"""Check exact-device review records and control-byte memory addressing."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class I2cDirectAddressReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.records = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.report = json.loads((ROOT / "datasheets/i2c-direct-address-review.json").read_text(encoding="utf-8"))

    def test_seven_memory_address_bits_and_data_only_page_writes(self):
        expected = dict(baseAddress7Bit=0, wordAddressBytes=0, wordAddressBits=0,
                        bankAddressBits=0, pinAddressBits=0, writeCompletion="ack-poll",
                        writeCycleTimeoutMs=20, bankBitsLow=True, controlByteAddressBits=7)
        for model in ("AT24C01", "AT24C01_no_addr", "X24C01_no_addr", "X24C01",
                      "_24C01_no_addr", "24C01_no_addr"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.records[model]
                self.assertEqual(chip["i2cRead"], expected)
                self.assertEqual(record["verifiedValues"]["i2cRead"], expected)
                self.assertEqual(chip["geometry"], dict(capacityBytes=128, pageBytes=4))
                self.assertEqual(chip["clockHz"], 100000)
                self.assertEqual(chip["idMatch"], [])
                self.assertEqual(chip["features"]["i2c"], dict(byteReadWrite=True, address=False))
                self.assertEqual(record["protocolFacts"]["hostAddressing"]["readControlByte"],
                                 "(memoryAddress << 1) | 1")
                self.assertEqual(record["protocolFacts"]["hostAddressing"]["writeControlByte"],
                                 "memoryAddress << 1")
                self.assertEqual(record["protocolFacts"]["hostWriteTimeoutMs"], 20)
                self.assertTrue(record["verifiedValues"]["voltageMv.selectedValid"])

    def test_exact_model_sources_and_supply_selection(self):
        for model in ("AT24C01", "AT24C01_no_addr", "X24C01_no_addr", "X24C01"):
            with self.subTest(model=model):
                record = self.records[model]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["remainingFields"], [])
                self.assertTrue(all((ROOT / x["path"]).is_file() for x in record["documents"]))
        atmel = self.records["AT24C01_no_addr"]
        self.assertEqual(atmel["documents"][0]["publicationDate"], "2003-07")
        self.assertEqual(atmel["documents"][0]["textReviewPages"], list(range(1, 15)))
        self.assertEqual(self.chips["AT24C01_no_addr"]["voltageMv"]["selected"], 3300)
        self.assertEqual(atmel["protocolFacts"]["pinFunctions"]["TEST"], 7)
        for model in ("X24C01", "X24C01_no_addr"):
            record = self.records[model]
            self.assertEqual(record["documents"][0]["textReviewPages"], list(range(110, 120)))
            self.assertEqual(self.chips[model]["voltageMv"]["selected"], 5000)
            self.assertEqual(record["protocolFacts"]["powerUpMaxMs"], dict(read=1, write=5))

    def test_generic_identity_remains_unresolved(self):
        for model in ("_24C01_no_addr", "24C01_no_addr"):
            with self.subTest(model=model):
                record = self.records[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["referenceModels"], ["AT24C01", "X24C01"])
                self.assertEqual(record["remainingFields"], [
                    "Identify the physical manufacturer and exact device for this generic catalog label."])

    def test_saved_page_images_and_search_records(self):
        images = list((ROOT / "datasheets/review-images/i2c-direct-address").glob("*.png"))
        self.assertEqual(len(images), 8)
        self.assertTrue(all(0 < x.stat().st_size < 1048576 for x in images))
        self.assertEqual(len(self.report["items"]), 6)
        self.assertEqual(len(self.report["sourceSearches"]), 8)
        for model in ("EM93C46@8", "EM93C46@16", "ATC93C46@8", "ATC93C46@16",
                      "ATC93LC46@8", "ATC93LC46@16"):
            with self.subTest(model=model):
                record = self.records[model]
                self.assertEqual(record["status"], "pending")
                self.assertEqual(record["documents"], [])
                self.assertTrue(record["sourceAttempts"])

    def test_at24c01_exact_model_and_manufacturer(self):
        chip, record = self.chips["AT24C01"], self.records["AT24C01"]
        self.assertEqual(chip["manufacturer"], "ATMEL")
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        self.assertEqual(record["documents"][0]["model"], "AT24C01")
        self.assertEqual(record["documents"][0]["version"], "Atmel 0134G-SEEPR, July 2003")
        self.assertEqual(record["documents"][0]["pageCount"], 14)
        self.assertEqual(record["protocolFacts"]["pinFunctions"]["NC"], [1, 2, 3])
        self.assertEqual(record["protocolFacts"]["pinFunctions"]["TEST"], 7)
        self.assertEqual(record["protocolFacts"]["pageWriteBytes"], 4)
        self.assertEqual(record["protocolFacts"]["writeCycleMaxMs"], 10)


if __name__ == "__main__":
    unittest.main()
