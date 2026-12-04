import json
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

from import_neo_status import definition, SOURCE


class NeoStatusTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tree = ET.parse(SOURCE).getroot()

    def chip(self, manufacturer, signature, bus="SPI_NOR", model="Example"):
        return dict(manufacturer=manufacturer, model=model, bus=bus,
                    idMatch=[dict(value=signature, mask="FF" * (len(signature) // 2))])

    def test_one_two_three_regions(self):
        for manufacturer, signature, count in [("MACRONIX", "C22017", 1), ("WINBOND", "EF4017", 2),
                                                ("WINBOND", "EF4018", 3), ("GIGADEVICE", "C84017", 3)]:
            with self.subTest(signature=signature):
                actual = definition(self.chip(manufacturer, signature), self.tree)
                self.assertEqual(len(actual["registers"]), count)
                self.assertEqual(actual["match"], "id")

    def test_nand_features(self):
        actual = definition(self.chip("Winbond", "EFAA21", "SPI_NAND"), self.tree)
        self.assertEqual(actual["regtype"], 10)
        self.assertEqual([r["readCommand"] for r in actual["registers"]], ["0FA0", "0FB0", "0FC0"])
        self.assertEqual(actual["registers"][1]["bits"][4], "ECC-E")

    def test_shared_read_transaction(self):
        actual = definition(self.chip("ADESTO", "1F4000"), self.tree)
        self.assertEqual([(r["readCommand"], r["readLength"], r["readByteIndex"]) for r in actual["registers"]],
                         [("05", 2, 0), ("05", 2, 1)])

    def test_register_permissions(self):
        actual = definition(self.chip("MACRONIX", "C22016", model="MX25L3205"), self.tree)
        self.assertEqual([(r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) for r in actual["registers"]],
                         [("C3", "3C", "00")])
        actual = definition(self.chip("WINBOND", "EF4017"), self.tree)
        self.assertEqual(actual["registers"][1]["oneTimeMask"], "38")

    def test_defaults_and_eeprom(self):
        actual = definition(self.chip("UNKNOWN", "010203"), self.tree)
        self.assertEqual((actual["match"], len(actual["registers"])), ("default", 1))
        actual = definition(self.chip("ST", "", "SPI_EEPROM", "M35080"), self.tree)
        self.assertEqual(actual["registers"][0]["bits"][4], "INC")

    def test_catalog_entries(self):
        root = Path(__file__).resolve().parents[2]
        chips = json.loads((root / "chips.json").read_text(encoding="utf-8"))["chips"]
        count = 0
        for chip in chips:
            if chip["bus"] not in ("SPI_NOR", "SPI_NAND", "SPI_EEPROM"):
                continue
            count += 1
            with self.subTest(key=chip["key"]):
                self.assertEqual(chip["statusRegisters"], definition(chip, self.tree))
                self.assertTrue(all(len(r["bits"]) == 8 for r in chip["statusRegisters"]["registers"]))
        self.assertGreater(count, 1900)

    def test_exact_status_editor_definitions(self):
        root = Path(__file__).resolve().parents[2]
        chips = json.loads((root / "chips.json").read_text(encoding="utf-8"))["chips"]
        for chip in (chip for chip in chips if chip.get("norStatusEditor")):
            with self.subTest(model=chip["model"]):
                actual = definition(chip, self.tree)
                self.assertEqual(actual["match"], "model")
                self.assertEqual(actual["model"], chip["model"])
                self.assertEqual(len(actual["registers"]), chip["norStatusEditor"]["registerCount"])
        q64 = next(chip for chip in chips if chip["model"] == "W25Q64JVSSIQ")
        actual = definition(q64, self.tree)
        self.assertEqual([r["readCommand"] for r in actual["registers"]], ["05", "35", "15"])
        self.assertEqual(actual["registers"][0]["bits"][7], "SRP")
        self.assertEqual(actual["registers"][1]["bits"][0], "SRL")
        self.assertEqual(actual["registers"][2]["bits"], ["", "", "WPS", "", "", "DRV0", "DRV1", ""])


if __name__ == "__main__":
    unittest.main()
