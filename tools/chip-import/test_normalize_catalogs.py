from copy import deepcopy
import unittest

from normalize_catalogs import normalize


class NormalizeChecks(unittest.TestCase):
    def test_microwire_adapter_and_pinless_i2c_device(self):
        records = [dict(model="_93C46_8bits", manufacturer="Generic", family=family,
                        parameters=dict(adapt="adap93C", size="128")) for family in ("I2C", "Microwire")]
        records.append(dict(model="_24C00", manufacturer="Generic", family="I2C",
                            parameters=dict(size="16", page="1", addrtype="1")))
        microwire, eeprom = normalize([], [dict(format="neo-encrypted-xml", records=records)])
        self.assertEqual(microwire["bus"], "MICROWIRE")
        self.assertNotIn("i2cRead", microwire)
        self.assertEqual(eeprom["i2cRead"]["wordAddressBits"], 4)
        self.assertEqual(eeprom["i2cRead"]["pinAddressBits"], 0)

    def test_preserves_reviewed_bus_classification(self):
        for model, bus, old_bus in [("AT45DB041D", "SPI_DATAFLASH", "SPI Flash NOR"),
                                    ("M95M02", "SPI_EEPROM", "SPI Flash NOR"),
                                    ("FM25640", "SPI_FRAM", "SPI EEPROM"),
                                    ("MR25H256", "SPI_MRAM", "SPI_F-RAM"),
                                    ("FM24CL64", "I2C_FRAM", "I2C"),
                                    ("ST25C16", "I2C_EEPROM", "SPI EEPROM")]:
            with self.subTest(model=model):
                chip = dict(key="reviewed-chip", model=model, bus=bus,
                            source=[dict(kind="datasheet", location="https://example.org/datasheet.pdf")])
                catalogs = [dict(format="chiplist-xml", records=[dict(model=model, manufacturer="Test",
                                family=old_bus, parameters={})])]
                self.assertEqual(normalize([chip], catalogs), [chip])

    def test_preserves_datasheet_selection_entry(self):
        chip = dict(key="reviewed-w25x10", manufacturer="Winbond", model="W25X10", bus="SPI_NOR",
                    idMatch=[dict(value="EF3011", mask="FFFFFF")],
                    geometry=dict(capacityBytes=131072, pageBytes=256), voltageMv=dict(selected=3300), clockHz=1000000,
                    source=[dict(kind="source-code", location="https://github.com/flashrom/flashrom"),
                            dict(kind="datasheet", location="https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25X10%2C20%2C40%2C80.pdf")])
        catalogs = [dict(format="chiplist-xml", records=[dict(manufacturer="WINBOND", model="w25x10", family="SPI",
                         parameters=dict(id="ABCDEF", size="1048576", page="16", vcc="5.0"))])]
        original = deepcopy(chip)
        for imported in ([], catalogs):
            with self.subTest(imported=bool(imported)):
                self.assertEqual(normalize([chip], imported), [original])
                self.assertEqual(chip, original)

    def test_flashrom_programmer_placeholder_is_not_a_chip(self):
        placeholder = dict(key="prog-opaque-flash-chip", model="Opaque flash chip", bus="PROG")
        catalogs = [dict(format="flashrom-compiled", records=[
            dict(manufacturer="Programmer", model="Opaque flash chip", family="PROG", parameters={}),
            dict(manufacturer="Winbond", model="W25Q80", family="SPI", parameters=dict(capacityBytes=1048576))])]
        chips = normalize([placeholder], catalogs)
        self.assertEqual([(chip["bus"], chip["model"]) for chip in chips], [("SPI_NOR", "W25Q80")])
        self.assertEqual(normalize(chips, catalogs), chips)

    def test_merge_and_repeat_import(self):
        profile = dict(key="reviewed", model="W25Q64", bus="SPI_NOR", profile="nor")
        def record(model, family="SPI", **parameters):
            return dict(manufacturer="Test", model=model, family=family, parameters=parameters)
        catalogs = [dict(format="chiplist-xml", records=[record("w25q64", size="1"),
            record("24C04", "I2C", size="512", page="16"), record("NOR", size="1024", id="ABCDEF"),
            record("Unknown", "AVR"), record("A/B"), record("A B")]),
            dict(format="neo-encrypted-xml", records=[record("24C04", "I2C", size="512", page="16", addrtype="2")]),
            dict(format="neo-statbits", records=[record("default", "FLASH25"), record("Extra", "FLASH25")])]
        chips = normalize([profile], catalogs)
        self.assertEqual(chips[0], profile)
        self.assertEqual(len(chips), 7)
        self.assertEqual(len({chip["key"] for chip in chips}), len(chips))
        i2c = next(chip for chip in chips if chip["model"] == "24C04")
        self.assertEqual(i2c["i2cRead"]["bankAddressBits"], 1)
        self.assertEqual(i2c["clockHz"], 100000)
        nor = next(chip for chip in chips if chip["model"] == "NOR")
        self.assertEqual(nor["idMatch"], [dict(value="ABCDEF", mask="FFFFFF")])
        self.assertEqual(nor["clockHz"], 468750)
        self.assertEqual(normalize(chips, catalogs), chips)
        self.assertFalse(any(chip["model"] == "default" for chip in chips))

    def test_source_formats(self):
        catalogs = [dict(format="skygz-database", records=[dict(manufacturer="MXIC", model="MX25L512", family="0",
            parameters=dict(ManufactureID="194", TypeID="32", CapacityID="16", Size="65536"))]),
            dict(format="flashrom-compiled", records=[dict(manufacturer="Test", model="Parallel", family="PARALLEL",
                parameters=dict(manufacturerId=1, modelId=52, capacityBytes=262144, pageBytes=256,
                                voltageMv=dict(min=4750, max=5250)))]),
            dict(format="neo-device-list", records=[dict(manufacturer="Test", model="Device* (note)", family="AVR", parameters={})])]
        chips = normalize([], catalogs)
        self.assertEqual(chips[0]["idMatch"][0]["value"], "C22010")
        self.assertEqual(chips[1]["voltageMv"]["selected"], 4750)
        self.assertEqual(chips[1]["idMatch"][0]["value"], "010034")
        self.assertEqual(chips[2]["model"], "Device")
        self.assertEqual(chips[2]["geometry"], dict(capacityBytes=0, pageBytes=0))


if __name__ == "__main__":
    unittest.main()
