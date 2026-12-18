import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = {
    "N25Q032A", "N25Q032..1E", "N25Q032..3E", "N25Q064A", "N25Q0U64A",
    "N25Q064..1E", "N25Q064..3E", "N25Q0128A", "N25Q0U128A", "N25Q128..1E",
    "N25Q128..3E", "N25Q256A11", "N25Q256A13", "N25Q256..1E", "N25Q256..3E",
    "N25Q512A83", "N25Q512..1G", "N25Q512..3G", "N25Q00AA13G", "N25Q00A..3G",
}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class N25QConfigurationReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/n25q-config-dec18zzd-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_twenty_voltage_specific_entries_have_current_sources(self):
        self.assertEqual(set(self.entries), MODELS)
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                row = self.rows[model]
                self.assertEqual(entry["status"], "fields-reviewed")
                self.assertEqual(entry["remainingFields"], row["remainingFields"])
                self.assertEqual(row["status"], "fields-reviewed")
                doc = next(d for d in row["documents"] if d["path"] == entry["document"])
                self.assertEqual(entry["source"], doc["url"])
                with fitz.open(ROOT / entry["document"]) as pdf:
                    self.assertEqual(len(pdf), entry["pageCount"])
                    self.assertIn(entry["versionMarker"], pdf[0].get_text())
                    for field, pages in entry["pages"].items():
                        self.assertTrue(pages, field)
                        self.assertTrue(all(1 <= n <= len(pdf) for n in pages))

    def test_configuration_command_lengths_and_byte_order_match_original_tables(self):
        for entry in self.entries.values():
            config = entry["configurationRegisters"]
            self.assertEqual((config["nonVolatile"]["readCommand"], config["nonVolatile"]["writeCommand"],
                              config["nonVolatile"]["bytes"], config["nonVolatile"]["factoryValueHex"]),
                             ("B5", "B1", 2, "FFFF"))
            self.assertEqual(config["nonVolatile"]["byteOrder"], "least-significant byte first")
            self.assertEqual((config["volatile"]["readCommand"], config["volatile"]["writeCommand"],
                              config["volatile"]["bytes"]), ("85", "81", 1))
            self.assertEqual((config["enhancedVolatile"]["readCommand"], config["enhancedVolatile"]["writeCommand"],
                              config["enhancedVolatile"]["bytes"]), ("65", "61", 1))
            with fitz.open(ROOT / entry["document"]) as pdf:
                text = "\n".join(pdf[n - 1].get_text() for n in entry["pages"]["byteOrder"])
                self.assertIn("least significant byte", text)
                commands = "\n".join(pdf[n - 1].get_text() for n in entry["pages"]["commands"])
                for command in ("B5h", "B1h", "85h", "81h", "65h", "61h"):
                    self.assertIn(command, commands)
                xip = " ".join("\n".join(pdf[n - 1].get_text() for n in entry["pages"]["xip"]).split())
                self.assertIn("volatile configuration reg- ister bit 3 to 0", xip)

    def test_volatile_reserved_and_protocol_fields_are_separate(self):
        for entry in self.entries.values():
            nv, v, ev = (entry["configurationRegisters"][k] for k in ("nonVolatile", "volatile", "enhancedVolatile"))
            self.assertEqual(nv["dummyCyclesBits"], [15, 14, 13, 12])
            self.assertEqual(nv["xipPowerOnBits"], [11, 10, 9])
            self.assertEqual(nv["quadProtocolBit"], 3)
            self.assertEqual(nv["dualProtocolBit"], 2)
            self.assertEqual(v["reservedBits"], [2])
            self.assertEqual(v["wrapBytesByValue"], {"00": 16, "01": 32, "10": 64, "11": 0})
            self.assertEqual(ev["reservedBits"], [5])
            self.assertEqual((ev["quadProtocolBit"], ev["dualProtocolBit"], ev["vppAccelerationBit"]), (7, 6, 3))
            self.assertFalse(entry["configurationWritesConfigured"])

    def test_128mb_low_bit_assignments_remain_unresolved(self):
        models = {"N25Q0128A", "N25Q0U128A", "N25Q128..1E", "N25Q128..3E"}
        for model in models:
            entry = self.entries[model]
            nv = entry["configurationRegisters"]["nonVolatile"]
            self.assertEqual(nv["unresolvedBits"], [0])
            self.assertNotIn("lockBit", nv)
            self.assertTrue(any(d["field"] == "NVCR bit 0" and not d["resolved"] for d in entry["sourceDifferences"]))
            self.assertTrue(any("NVCR bit 0" in s for s in entry["remainingFields"]))

    def test_ear_width_and_read_boundaries_are_density_specific(self):
        for model, entry in self.entries.items():
            config, mode = entry["configurationRegisters"], entry["addressMode"]
            capacity = self.chips[model]["geometry"]["capacityBytes"]
            if capacity <= 16777216:
                self.assertNotIn("extendedAddress", config)
                self.assertEqual(mode["addressBytes"], [3])
                self.assertNotIn("enter4ByteCommand", mode)
                continue
            ear = config["extendedAddress"]
            expected = "01" if capacity == 33554432 else "03" if capacity == 67108864 else "07"
            self.assertEqual(ear["segmentMask"], expected)
            self.assertEqual((ear["readCommand"], ear["writeCommand"], ear["bytes"]), ("C8", "C5", 1))
            self.assertTrue(ear["ignoredIn4ByteMode"])
            self.assertEqual((mode["enter4ByteCommand"], mode["exit4ByteCommand"]), ("B7", "E9"))
            self.assertEqual(mode["continuousReadBoundaryBytes"], 33554432)
            self.assertFalse(mode["continuousReadCrossesDies"])
            self.assertEqual(mode["continuousReadCoversWholeDevice"], capacity == 33554432)

    def test_1gb_address_mode_wren_has_no_reset_pin_exception(self):
        for model in ("N25Q00AA13G", "N25Q00A..3G"):
            self.assertEqual(self.entries[model]["addressMode"]["writeEnableRule"], "required")
        for model in ("N25Q256A11", "N25Q256A13", "N25Q256..1E", "N25Q256..3E",
                      "N25Q512A83", "N25Q512..1G", "N25Q512..3G"):
            self.assertEqual(self.entries[model]["addressMode"]["writeEnableRule"],
                             "required except additional RESET# pin ordering options")

    def test_n25q256a11_status_is_read_only_and_flag_execution_is_unconfigured(self):
        chip, row = self.chips["N25Q256A11"], self.rows["N25Q256A11"]
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "catalog-status-v1")
        self.assertEqual(status["registers"][0]["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "BP3", "SRWD"])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["registers"][0]["readOnlyMask"], "FF")
        self.assertEqual(status["registers"][0]["editableMask"], "00")
        flag = row["verifiedValues"]["flagStatusRegister"]["value"]
        self.assertEqual((flag["readCommand"], flag["clearCommand"], flag["readyMask"], flag["suspendMask"]),
                         ("70", "50", "80", "44"))
        self.assertFalse(flag["executorConfigured"])
        self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (0, 0))

    def test_no_memory_executor_or_status_write_is_enabled(self):
        for model, entry in self.entries.items():
            chip = self.chips[model]
            self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
            self.assertEqual(chip["statusRegisters"]["registers"][0]["editableMask"], "00")
            self.assertNotIn("profile", chip)
            self.assertFalse(entry["hardwareTestPerformed"])
            self.assertEqual(self.rows[model]["verifiedValues"]["configurationRegisters"]["value"], entry["configurationRegisters"])
            self.assertEqual(self.rows[model]["verifiedValues"]["addressMode"]["value"], entry["addressMode"])

    def test_parallel_attempts_are_registered_without_results(self):
        obstacles = load("datasheets/research-status.json")["parallelResearchObstacles"]
        for suffix in ("dec18zzc", "dec18zzd"):
            row = next(x for x in obstacles if all(suffix in group for group in x["groups"]))
            self.assertEqual(len(row["groups"]), 3)
            self.assertFalse(row["researchResultsReceived"])

    def test_individual_table_crops_are_saved_below_one_mib(self):
        images = self.record["imageObservations"]
        self.assertEqual(len(images), 2)
        for observation in images:
            path = ROOT / observation["image"]
            self.assertTrue(path.is_file())
            self.assertGreater(path.stat().st_size, 0)
            self.assertLess(path.stat().st_size, 1048576)


if __name__ == "__main__":
    unittest.main()
