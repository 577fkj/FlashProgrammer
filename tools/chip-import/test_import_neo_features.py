import copy
import json
from pathlib import Path
import unittest

from import_neo_features import apply


class NeoFeatureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = json.loads((Path(__file__).resolve().parents[2] / "chips.json").read_text(encoding="utf-8"))["chips"]

    def test_catalog_import_is_repeatable(self):
        imported = apply(copy.deepcopy(self.chips))
        self.assertEqual(imported, self.chips)
        self.assertEqual(apply(imported), self.chips)

    def test_avr_signature_case_and_exact_model(self):
        mega = next(c for c in self.chips if c["model"] == "ATmega328P")
        self.assertEqual(mega["features"]["avr"]["eepromBytes"], 1024)
        self.assertEqual([r["name"] for r in mega["features"]["avr"]["registers"]], ["low", "high", "ext", "lock"])
        self.assertFalse(mega["features"]["avr"]["registers"][-1]["writable"])
        unknown = copy.deepcopy(mega)
        unknown["idMatch"][0]["value"] = "1E0000"
        apply([unknown])
        self.assertNotIn("features", unknown)

    def test_per_chip_i2c_options(self):
        for chip in self.chips:
            f = chip.get("features", {}).get("i2c")
            if f is None:
                continue
            if f.get("protection"):
                self.assertEqual(chip["bus"], "I2C_SPD")
                self.assertIn(chip["model"], ("AT34C04", "M34E02", "M34E04"))
            if f["byteReadWrite"]:
                self.assertTrue("profile" in chip or "i2cRead" in chip)

    def test_permanent_spd_protection_is_not_imported_as_reversible(self):
        chip = copy.deepcopy(next(c for c in self.chips if c["model"] == "AT34C02"))
        chip["features"] = {"i2c": {"protection": "spd-reversible"}}
        apply([chip])
        self.assertNotIn("features", chip)

    def test_control_byte_memory_addresses_have_no_device_address_option(self):
        for model in ("AT24C01", "AT24C01_no_addr", "X24C01_no_addr", "X24C01",
                      "_24C01_no_addr", "24C01_no_addr"):
            with self.subTest(model=model):
                chip = copy.deepcopy(next(c for c in self.chips if c["model"] == model))
                chip.pop("features")
                apply([chip])
                self.assertEqual(chip["features"]["i2c"], dict(byteReadWrite=True, address=False))

    def test_datasheet_avr_options_are_retained(self):
        chip = copy.deepcopy(next(c for c in self.chips if c["model"] == "ATmega328P"))
        chip["source"] = [dict(kind="datasheet", location="https://example.com/ATmega328P.pdf")]
        options = chip["features"]["avr"]
        options.update(eepromBytes=512, eepromPageBytes=1, registers=[
            dict(name="low", bits=["SPIEN"] + [""] * 7, writable=False)])
        expected = copy.deepcopy(options)
        apply([chip])
        self.assertEqual(chip["features"]["avr"], expected)
        chip.pop("source")
        apply([chip])
        self.assertEqual(chip["features"]["avr"]["eepromBytes"], 1024)
        self.assertEqual([r["name"] for r in chip["features"]["avr"]["registers"]], ["low", "high", "ext", "lock"])

    def test_model_specific_mcu_config(self):
        for model, brownout_bits in (("N76E003", 2), ("N76E616", 2), ("N76E885", 3)):
            chip = next(c for c in self.chips if c["model"] == model)
            f = chip["features"]["mcu"]
            self.assertEqual(f["ldromSizes"], [0, 1024, 2048, 3072, 4096])
            self.assertEqual(sum(b.startswith("BOV") for b in f["registers"][2]["bits"]), brownout_bits)


if __name__ == "__main__":
    unittest.main()
