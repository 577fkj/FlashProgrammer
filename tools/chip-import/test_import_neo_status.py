import json
from copy import deepcopy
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

    def test_preserves_datasheet_definition_without_editor(self):
        chip = self.chip("Winbond", "EF3011", model="W25X10")
        chip.update(key="reviewed-w25x10", geometry=dict(capacityBytes=131072, pageBytes=256),
                    statusRegisters=dict(source="Datasheet", model="W25X10", match="model", regtype=1,
                        registers=[dict(index=0, name="SR1", readCommand="05", readLength=1, readByteIndex=0,
                            bits=["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "", "SRP"],
                            readOnlyMask="E3", editableMask="1C", oneTimeMask="00")],
                        writeCommands=[dict(command="01", registers=[0])], protocol="catalog-status-v1"))
        original = deepcopy(chip)
        self.assertEqual(definition(chip, self.tree), original["statusRegisters"])
        self.assertEqual(chip, original)

    def test_preserves_read_only_catalog_review_definition(self):
        chip = self.chip("ATMEL", "1F4400", model="AT25DF041")
        status = definition(chip, self.tree)
        status["source"] = "Catalog review"
        status["writeCommands"] = []
        for register in status["registers"]:
            register.update(readOnlyMask="FF", editableMask="00", oneTimeMask="00")
        chip["statusRegisters"] = status
        original = deepcopy(chip)
        self.assertEqual(definition(chip, self.tree), original["statusRegisters"])
        self.assertEqual(chip, original)

    def test_catalog_entries(self):
        root = Path(__file__).resolve().parents[2]
        chips = json.loads((root / "chips.json").read_text(encoding="utf-8"))["chips"]
        count = 0
        pending_sst = {"SST25LF080(A)", "SST25VF020A", "SST25VF040A"}
        for chip in chips:
            if chip["bus"] not in ("SPI_NOR", "SPI_NAND", "SPI_EEPROM"):
                continue
            if chip["model"] in pending_sst:
                with self.subTest(key=chip["key"]):
                    self.assertNotIn("statusRegisters", chip)
                    self.assertEqual(chip["idMatch"], [])
                    self.assertEqual(chip["clockHz"], 0)
                    self.assertEqual(chip["voltageMv"]["selected"], 0)
                continue
            if chip["model"] in {"N25Q016"}:
                with self.subTest(key=chip["key"]):
                    self.assertNotIn("statusRegisters", chip)
                    self.assertEqual(chip["idMatch"], [dict(value="20BA15" if chip["model"] == "N25Q016" else "20BB21", mask="FFFFFF")])
                    self.assertNotIn("norStatusEditor", chip)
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


class DatasheetCatalogTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[2]
        cls.chips = {chip["model"]: chip for chip in json.loads((root / "chips.json").read_text(encoding="utf-8"))["chips"]}

    def test_w25x_single_status_register(self):
        for model in ("W25X10", "W25X20", "W25X40", "W25X80"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual((status["source"], status["model"], status["match"], status["regtype"]),
                                 ("Datasheet", model, "model", 1))
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05"])
                self.assertEqual(status["registers"][0]["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "", "SRP"])
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])

    def test_w25q128bv_two_status_registers(self):
        status = self.chips["W25Q128BV"]["statusRegisters"]
        self.assertEqual(status["regtype"], 2)
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "", "LB1 (OTP)", "LB2 (OTP)", "LB3 (OTP)", "CMP", "SUS"])
        self.assertEqual(status["registers"][1]["oneTimeMask"], "38")
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])

    def test_gd25q32c_three_status_registers(self):
        status = self.chips["GD25Q32C"]["statusRegisters"]
        self.assertEqual(status["regtype"], 4)
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "SUS2", "LB1 (OTP)", "LB2 (OTP)", "LB3 (OTP)", "CMP", "SUS1"])
        self.assertEqual(status["registers"][2]["bits"], ["", "", "", "", "HPF", "DRV0", "DRV1", ""])
        self.assertEqual(status["writeCommands"], [dict(command=command, registers=[index])
                                                 for index, command in enumerate(("01", "31", "11"))])

    def test_gd25q_two_register_status_bits_and_permissions(self):
        for model in ("GD25Q20C", "GD25Q40C", "GD25Q16C"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
                self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "LB (OTP)", "", "", "HPF", "CMP", "SUS"])
                self.assertEqual([(r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) for r in status["registers"]],
                                 [("83", "7C", "00"), ("BB", "40", "04")])
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])

    def test_gd25q80c_editor_status_bits(self):
        chip = self.chips["GD25Q80C"]
        self.assertEqual(chip["statusRegisters"]["registers"][1]["bits"],
                         ["SRP1", "QE", "LB (OTP)", "", "", "HPF", "CMP", "SUS"])
        editor = chip["norStatusEditor"]
        self.assertEqual(editor["idle2Mask"], "80")
        fields = {field["key"]: field for field in editor["registers"][1]["fields"]}
        for name, mask in (("HPF", "20"), ("SUS", "80")):
            with self.subTest(field=name):
                self.assertEqual(fields[name]["mask"], mask)
                self.assertFalse(fields[name]["editable"])

    def test_gpr25l161b_datasheet_parameters(self):
        chip = self.chips["GPR25L161B"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=2097152, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="C22015", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        status = chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["match"]), ("Datasheet", "GPR25L161B", "model"))
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05"])
        register = status["registers"][0]
        self.assertEqual(register["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "CP", "SRWD"])
        self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("C3", "3C", "00"))
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
        self.assertEqual([source["location"] for source in chip["source"] if source["kind"] == "datasheet"],
                         ["https://datasheet.datasheetarchive.com/originals/library/Datasheet-076/DSAE0032031.pdf"])

    def test_25aa256_and_25lc256_wpen(self):
        for model in ("25LC256-I/SN", "_25AA256", "_25LC256", "25AA256", "25LC256"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05"])
                self.assertEqual(status["registers"][0]["bits"][7], "WPEN")

    def test_w25n01gv_feature_write_commands(self):
        for model in ("W25N01GVZEIG", "W25N01GV"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["0FA0", "0FB0", "0FC0"])
                self.assertEqual(status["writeCommands"], [dict(command="1FA0", registers=[0]),
                                                         dict(command="1FB0", registers=[1])])

    def test_microchip_93xx46_write_units(self):
        models = [(f"93{family}46{organization}", page) for family in ("AA", "LC", "C")
                  for organization, page in (("A", 1), ("B", 2))]
        for model, page in models + [("93LC46B-I/SN", 2)]:
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["manufacturer"].upper(), "MICROCHIP")
                self.assertEqual((chip["geometry"]["capacityBytes"], chip["geometry"]["pageBytes"]), (128, page))


if __name__ == "__main__":
    unittest.main()
