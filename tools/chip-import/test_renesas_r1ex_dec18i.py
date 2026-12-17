import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
MODELS = ("R1EX25002A", "R1EX25004A")


class RenesasR1exChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding="utf-8"))

        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/renesas-r1ex-dec18i-review.json")
        cls.search = load("datasheets/manufacturer-source-searches-dec18i.json")
        cls.documents = load("datasheets/document-review.json")

    def test_exact_base_scope_and_japanese_revision(self):
        expected_codes = {
            "R1EX25002A": ["R1EX25002ASA00I#S0", "R1EX25002ATA00I#S0"],
            "R1EX25004A": ["R1EX25004ASA00I#S0", "R1EX25004ATA00I#U0",
                           "R1EX25004ATA00I#S0"],
        }
        for model in MODELS:
            with self.subTest(model=model):
                review = self.reviews[model]
                document = review["documents"][0]
                self.assertEqual(document["version"], "R10DS0106JJ0200 Rev.2.00")
                self.assertEqual(document["publicationDate"], "2013-11-12")
                self.assertEqual(document["language"], "Japanese")
                self.assertEqual(document["publisher"], "Renesas Electronics Corporation")
                self.assertEqual(document["versionPages"], [1, 20])
                self.assertEqual(document["pageCount"], 21)
                self.assertEqual(document["numberedDatasheetPages"], 19)
                self.assertEqual(review["verifiedValues"]["orderingCodes"],
                                 expected_codes[model])
                scope = review["verifiedScope"]
                self.assertEqual(scope["catalogBaseExplicitlyNamedOnPdfPages"], [9, 14, 16])
                self.assertEqual(scope["authoritativeDocument"], document["path"])
                self.assertFalse(scope["olderTerminalSuffixEquivalenceAsserted"])
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_saved_original_manuscript_is_registered(self):
        path = self.reviews["R1EX25002A"]["documents"][0]["path"]
        self.assertEqual(path, self.reviews["R1EX25004A"]["documents"][0]["path"])
        self.assertEqual((ROOT / path).read_bytes()[:5], b"%PDF-")
        self.assertEqual([x for x in self.documents if x["path"] == path],
                         [dict(path=path, pageCount=21, role="cited")])
        for model in MODELS:
            document = self.reviews[model]["documents"][0]
            self.assertIn("renesas.com", document["manufacturerUrl"])
            self.assertIn(document["url"],
                          [x["location"] for x in self.chips[model]["source"]])

    def test_capacity_page_and_opcode_address_bit(self):
        for model, capacity, address_bits, address_bit, read_high, write_high in (
            ("R1EX25002A", 256, 8, None, None, None),
            ("R1EX25004A", 512, 9, 3, "0B", "0A"),
        ):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["geometry"],
                                 dict(capacityBytes=capacity, pageBytes=16))
                self.assertEqual(facts["significantAddressBits"], address_bits)
                self.assertEqual(facts["addressBytes"], 1)
                self.assertEqual(facts["physicalPageBytes"], 16)
                self.assertEqual(facts["pageWriteWrapBoundaryBytes"], 16)
                self.assertEqual(facts["sequentialReadWrapBoundaryBytes"], capacity)
                read, write = facts["readAddressEncoding"], facts["writeAddressEncoding"]
                self.assertEqual(read["addressHighBitInOpcode"], address_bit)
                self.assertEqual(write["addressHighBitInOpcode"], address_bit)
                self.assertEqual(read["lowAddressOpcode"], "03")
                self.assertEqual(write["lowAddressOpcode"], "02")
                self.assertEqual(read["highAddressOpcode"], read_high)
                self.assertEqual(write["highAddressOpcode"], write_high)

    def test_fixed_status_bits_and_document_only_execution(self):
        for model in MODELS:
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                facts = review["protocolFacts"]["status"]
                self.assertNotIn("protocol", status)
                self.assertEqual(status["writeCommands"], [])
                register, = status["registers"]
                self.assertEqual(register["bits"],
                                 ["WIP", "WEL", "BP0", "BP1", "", "", "", ""])
                for field in ("readOnlyMask", "editableMask", "oneTimeMask"):
                    self.assertNotIn(field, register)
                self.assertEqual((facts["fixedReadMask"], facts["fixedReadValue"]),
                                 ("F0", "F0"))
                self.assertEqual(facts["intrinsicWritableMask"], "0C")
                self.assertTrue(facts["bpNonvolatile"])
                self.assertTrue(facts["readWhileBusySupported"])
                self.assertEqual((facts["readOpcode"], facts["writeOpcode"],
                                  facts["dataBytes"]), ("05", "01", 1))
                self.assertNotIn("profile", chip)
                self.assertNotIn("spiEeprom", chip)

    def test_voltage_clock_protection_and_power_on(self):
        for model, capacity, quarter_start, half_start in (
            ("R1EX25002A", 256, 192, 128), ("R1EX25004A", 512, 384, 256)
        ):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["voltageMv"], dict(selected=3300))
                self.assertEqual(chip["clockHz"], 468750)
                self.assertEqual(review["selectionSettings"],
                                 dict(clockHz=468750, supplyMv=3300, idMatch=[]))
                self.assertEqual(facts["acLimitsByVoltage"],
                                 [dict(minSupplyMv=1800, maxClockHz=3000000,
                                       maxWriteCycleMs=5),
                                  dict(minSupplyMv=2500, maxClockHz=5000000,
                                       maxWriteCycleMs=5)])
                self.assertEqual(facts["protectionRangesByBpCode"],
                                 [[], [dict(start=quarter_start, endExclusive=capacity)],
                                  [dict(start=half_start, endExclusive=capacity)],
                                  [dict(start=0, endExclusive=capacity)]])
                self.assertTrue(facts["writeProtectPin"]["lowClearsWel"])
                self.assertTrue(facts["writeProtectPin"]["lowDoesNotInterruptRunningWrite"])
                self.assertEqual(facts["powerOn"]["riseTimePerVoltMinUs"], 2)
                self.assertTrue(facts["powerOn"]["supplyStartsAtZero"])
                self.assertFalse(facts["shipmentState"]["identificationPattern"])
                self.assertEqual(chip["idMatch"], [])
                self.assertFalse(facts["host"]["writeCycleTimeoutPolicyConfigured"])

    def test_source_retrieval_preserves_unresolved_hn_models(self):
        self.assertEqual(len(self.search["entries"]), 11)
        successful, = [x for x in self.search["entries"]
                        if x["attempt"]["exactPdfObtained"]]
        self.assertEqual(successful["models"], list(MODELS))
        attempt = successful["attempt"]
        self.assertEqual(attempt["httpStatus"], 200)
        self.assertTrue(attempt["appliedToCatalog"])
        self.assertIn("marutsu.co.jp", attempt["url"])
        self.assertEqual(attempt["publicationVersion"], "R10DS0106JJ0200 Rev.2.00")
        self.assertIn(13, attempt["checkedPdfPages"])
        for model in ("HN58X2502", "HN58X2504"):
            review = self.reviews[model]
            self.assertEqual(review["status"], "fields-reviewed")
            self.assertTrue(review["remainingFields"])
            self.assertTrue(all(not x["exactPdfObtained"] for x in
                                review["sourceAttempts"]
                                if x["date"] == "2026-12-18" and
                                "renesas.com" in x.get("url", "")))


if __name__ == "__main__":
    unittest.main()
