"""Check the exact GD25VQ64C Rev.1.2 publication and catalog transactions."""
import copy
import json
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

import fitz

from import_neo_status import definition, SOURCE


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class GigaDeviceVq64ReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "GD25VQ64C")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["model"] == "GD25VQ64C")
        cls.record = load("datasheets/gigadevice-vq64c-dec18zzw-review.json")
        cls.entry, = cls.record["entries"]
        cls.document = cls.entry["document"]

    def test_saved_publication_has_exact_identity_revision_and_page_scope(self):
        doc = self.document
        self.assertEqual((doc["version"], doc["publicationDate"]), ("Rev.1.2", "2018-12-04"))
        self.assertEqual((doc["pageCount"], doc["manufacturerPages"], doc["distributorAppendixPages"]),
                         (64, 63, [64]))
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 64)
            self.assertIn("GD25VQ64C", pdf[0].get_text())
            self.assertIn("2018-12-4", pdf[61].get_text())
            self.assertIn("1.2", pdf[61].get_text())
            self.assertIn("GigaDevice Semiconductor (Beijing) Inc.", pdf[62].get_text())
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual((registry[doc["path"]]["pageCount"], registry[doc["path"]]["role"]), (64, "cited"))

    def test_jedec_id_page_size_and_addressing_match_original_text(self):
        with fitz.open(ROOT / self.document["path"]) as pdf:
            words = pdf[14].get_text().split("Table of ID Definitions:")[1].split()
            i = words.index("9FH")
            self.assertEqual("".join(words[i + 1:i + 4]), "C84217")
            self.assertIn("256 bytes per programmable page", pdf[3].get_text())
            self.assertIn("3-byte address (A23-A0)", pdf[18].get_text())
        self.assertEqual(self.chip["idMatch"], [{"value": "C84217", "mask": "FFFFFF"}])
        self.assertEqual(self.chip["geometry"], {"capacityBytes": 8388608, "pageBytes": 256})
        frame = self.row["verifiedValues"]["readId.transaction"]["value"]
        self.assertEqual((frame["opcode"], frame["addressBytes"], frame["dummyBytes"],
                          frame["responseLength"], frame["responseHex"]), ("9F", 0, 0, 3, "C84217"))

    def test_three_register_layout_and_one_byte_writes_use_exact_manual(self):
        status = self.chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["match"]),
                         ("Datasheet", "GD25VQ64C", "model"))
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "SUS2", "LB1", "LB2", "LB3", "CMP", "SUS1"])
        self.assertEqual(status["registers"][2]["bits"], ["", "", "", "", "HPF", "DRV0", "DRV1", ""])
        self.assertEqual(status["writeCommands"], [{"command": "01", "registers": [0]}])
        self.assertEqual(self.row["verifiedValues"]["statusRegisters.layout"]["value"], status)
        facts = self.row["verifiedValues"]["statusWrite.transaction"]["value"]
        self.assertEqual([x["dataBytes"] for x in facts["commands"]], [1, 1, 1])
        self.assertEqual((facts["configuredCommand"], facts["configuredDataBytes"]), ("01", 1))
        with fitz.open(ROOT / self.document["path"]) as pdf:
            self.assertIn("after the eighth bit of the data byte", pdf[17].get_text())
            self.assertIn("S23, S20, S19, S18, S17, S16, S15, S10, S1 and S0", pdf[17].get_text())

    def test_application_permissions_are_separate_from_manufacturer_permissions(self):
        status = self.chip["statusRegisters"]
        self.assertEqual([(x["readOnlyMask"], x["editableMask"], x["oneTimeMask"])
                          for x in status["registers"]],
                         [("83", "7C", "00"), ("FF", "00", "00"), ("FF", "00", "00")])
        facts = self.row["verifiedValues"]["statusRegisters.hardwarePermissions"]["value"]
        self.assertEqual(facts["hardwareReadOnlyMasks"], ["03", "84", "9F"])
        self.assertEqual(facts["hardwareWritableMasks"], ["FC", "7B", "60"])
        self.assertEqual(facts["oneTimeProgrammableMasks"], ["00", "38", "00"])
        self.assertEqual(facts["suspendMeaning"], {"SUS1": "erase suspended", "SUS2": "program suspended"})
        original = copy.deepcopy(self.chip)
        self.assertEqual(definition(self.chip, ET.parse(SOURCE).getroot()), status)
        self.assertEqual(self.chip, original)

    def test_timing_conditions_and_existing_host_settings_are_retained(self):
        values = self.row["verifiedValues"]
        timing = values["programEraseTiming"]["value"]
        self.assertEqual((timing["statusWriteMaxMs"], timing["pageProgramMaxUs"],
                          timing["sector4KiBEraseMaxMs"], timing["block32KiBEraseMaxMs"],
                          timing["block64KiBEraseMaxMs"], timing["chipEraseMaxMs"]),
                         (40, 2400, 300, 1600, 2000, 60000))
        self.assertEqual(values["clockHz.selectionValidation"]["value"]["read03MaximumHz"], 60000000)
        self.assertEqual((self.chip["voltageMv"]["selected"], self.chip["clockHz"]), (3300, 468750))
        self.assertLess(self.chip["clockHz"], 60000000)
        self.assertGreater(values["hostStatusWrite"]["value"]["timeoutMs"], timing["statusWriteMaxMs"])
        self.assertNotIn("nor", self.chip)
        self.assertNotIn("profile", self.chip)
        for key, value in self.entry["preservedCatalogFields"].items():
            self.assertEqual(self.chip[key], value)

    def test_remaining_security_and_ordering_fields_prevent_completion(self):
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(self.row["remainingFields"], self.entry["remainingFields"])
        self.assertTrue(any("A7:A0" in x and "A9:A0" in x for x in self.row["remainingFields"]))
        self.assertTrue(any("ordering suffix" in x for x in self.row["remainingFields"]))
        self.assertTrue(any("RDSR/WRSR clock maximum" in x for x in self.row["remainingFields"]))
        self.assertEqual(self.record["modelsNewlyCompleted"], 0)
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 1)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertEqual(len(self.entry["fieldDifferences"]), 5)


if __name__ == "__main__":
    unittest.main()
