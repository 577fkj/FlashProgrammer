"""Check GD25LF256F Rev.1.3 facts and read-only catalog access."""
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


class GigaDeviceLf256ReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "GD25LF256F")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["key"] == cls.chip["key"])
        cls.record = load("datasheets/gigadevice-lf256-dec18zza-review.json")
        cls.entry, = cls.record["entries"]
        cls.document = cls.entry["document"]
        cls.values = cls.row["verifiedValues"]

    def test_exact_publication_identity_revision_and_author(self):
        document = self.document
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         ("Rev.1.3", "2025-04-03", 121))
        self.assertEqual(document["publisher"], "GigaDevice Semiconductor Inc.")
        self.assertEqual(document["downloadUrl"],
                         "https://api.github.com/repos/polaris-chn/spi_ctrl/contents/GD25LF256F.pdf?ref=master")
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 121)
            self.assertIn("GD25LF256F-Rev1.3", pdf[0].get_text())
            self.assertIn("2025-4-3", pdf[119].get_text())
            self.assertIn(document["publisher"], pdf[120].get_text())
            words = pdf[53].get_text().split("Table of ID Definitions")[1].split()
            index = words.index("9Fh")
            self.assertEqual("".join(words[index + 1:index + 4]), "C86319")
        self.assertTrue(any(x.get("pdfRetrieved") and x.get("httpStatus") == 200
                            for x in self.record["sourceAttempts"]))

    def test_three_register_layout_preserves_reserved_bits_and_permanent_qe(self):
        status = self.chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["match"], status["regtype"]),
                         ("Datasheet", "GD25LF256F", "model", 4))
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "SUS2", "LB1", "LB2", "LB3", "CMP", "SUS1"])
        self.assertEqual(status["registers"][2]["bits"], ["DC0", "DC1", "PWD", "ADS", "ADP", "PWDRD", "", ""])
        hardware = self.values["statusRegisters.hardwarePermissions"]["value"]
        self.assertEqual(hardware["hardwareReadOnlyMasks"], ["03", "86", "C8"])
        self.assertEqual(hardware["hardwareWritableMasks"], ["FC", "79", "37"])
        self.assertEqual(hardware["oneTimeProgrammableMasks"], ["00", "38", "04"])
        self.assertEqual(hardware["quadEnable"], {"register": "SR2", "bit": 1, "fixedValue": 1, "writable": False})
        self.assertEqual(self.values["statusRegisters.layout"]["value"], status)

    def test_application_rejects_all_status_writes_and_import_preserves_definition(self):
        status = self.chip["statusRegisters"]
        self.assertEqual(status["writeCommands"], [])
        self.assertTrue(all((x["readOnlyMask"], x["editableMask"], x["oneTimeMask"]) == ("FF", "00", "00")
                            for x in status["registers"]))
        self.assertEqual(self.row["catalogAccessPolicy"]["statusWrites"], "disabled")
        self.assertNotIn("catalogAccessPolicy", self.chip)
        host = self.values["hostStatusAccess"]["value"]
        self.assertFalse(host["writesEnabled"])
        self.assertFalse(host["fsrAndEarReadByStatusExecutor"])
        self.assertFalse(host["passwordProtectionHandledByStatusExecutor"])
        original = copy.deepcopy(self.chip)
        self.assertEqual(definition(self.chip, ET.parse(SOURCE).getroot()), status)
        self.assertEqual(self.chip, original)

    def test_hardware_status_write_lengths_and_one_byte_side_effect(self):
        facts = self.values["statusWrite.transaction"]["value"]
        self.assertEqual(facts["commands"], [
            {"opcode": "01", "registers": ["SR1", "SR2"], "dataBytes": [1, 2]},
            {"opcode": "11", "registers": ["SR3"], "dataBytes": [1]},
        ])
        self.assertTrue(facts["singleByte01ClearsAlterableSr2Bits"])
        self.assertTrue(facts["preservingSr2RequiresTwoByte01"])
        self.assertEqual(facts["configuredWriteCommands"], [])
        self.assertEqual(facts["readOnlyAbsoluteBitIndices"], [19, 15, 10, 9, 1, 0])
        with fitz.open(ROOT / self.document["path"]) as pdf:
            text = pdf[56].get_text()
            self.assertIn("will be cleared to 0", text)
            self.assertIn("01h command is used to write Status Register-1&2", text)
            self.assertIn("11h command is used to write Status Register-3", text)

    def test_extended_address_flag_status_and_ecc_conditions(self):
        ear = self.values["extendedAddressRegister"]["value"]
        fsr = self.values["flagStatusRegister"]["value"]
        self.assertEqual((ear["readOpcode"], ear["writeOpcode"], ear["writeDataBytes"]), ("C8", "C5", 1))
        self.assertEqual(ear["bits"], ["A24", "", "", "", "", "", "", "SAF"])
        self.assertEqual(ear["safeBootFailure"]["usableValue"], 0)
        self.assertEqual(fsr["readOpcode"], "70")
        self.assertEqual(fsr["bits"], ["EE", "PE", "PWDVFY", "", "", "SUS3", "CRCA", "RY/BY#"])
        self.assertEqual((fsr["programFailureMask"], fsr["eraseFailureMask"],
                          fsr["passwordVerifiedMask"], fsr["dataIntegritySuspendedMask"]), ("02", "01", "04", "20"))
        self.assertEqual(self.values["protocolFacts.pageProgram"]["value"]["eccEnabledProgramming"],
                         {"alignmentBytes": 8, "lengthMultipleBytes": 8, "programsPerAlignedUnitBetweenErases": 1})
        addressing = self.values["addressing"]["value"]
        self.assertEqual(addressing["maximumAddressHex"], "01FFFFFF")
        self.assertEqual(addressing["arrayRead13"], {"addressBytes": 4, "dummyBytes": 0})

    def test_temperature_specific_timing_and_existing_catalog_fields(self):
        timing = self.values["programEraseTimingByTemperature"]["value"]
        self.assertEqual([(x["temperatureSuffix"], x["temperatureMaxC"], x["statusWriteMaxMs"],
                           x["pageProgramMaxMs"], x["sector4KiBEraseMaxMs"], x["block32KiBEraseMaxMs"],
                           x["block64KiBEraseMaxMs"], x["chipEraseMaxMs"]) for x in timing], [
            ("I", 85, 20, 1.2, 300, 800, 1200, 180000),
            ("J", 105, 20, 1.5, 400, 1000, 1500, 250000),
            ("E", 125, 25, 1.8, 500, 1200, 1500, 250000),
        ])
        clocks = self.values["clockHz.selectionValidation"]["value"]
        self.assertEqual((clocks["read03And13MaximumHz"], clocks["otherCommandsMaximumHz"]),
                         (60000000, 166000000))
        self.assertTrue(clocks["otherCommandLimitIncludesStatusReadWrite"])
        self.assertEqual((self.chip["voltageMv"]["selected"], self.chip["clockHz"]), (1650, 0))
        self.assertEqual(self.chip["idMatch"], [{"value": "C86319", "mask": "FFFFFF"}])
        self.assertEqual(self.chip["geometry"], {"capacityBytes": 33554432, "pageBytes": 256})
        for key, value in self.entry["preservedCatalogFields"].items():
            self.assertEqual(self.chip[key], value)

    def test_unresolved_manufacturer_text_and_executor_conditions_prevent_completion(self):
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(self.row["remainingFields"], self.entry["remainingFields"])
        remaining = "\n".join(self.row["remainingFields"])
        for text in ["RDID response length", "03FFFFFFh", "01FFFFFFh", "S8", "S19", "BP2-BP0",
                     "BP4-BP0", "FSR SUS3", "EAR SAF", "physical ordering suffix"]:
            self.assertIn(text, remaining)
        self.assertEqual(self.record["modelsNewlyCompleted"], 0)
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 1)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertEqual(len(self.entry["fieldDifferences"]), 7)

    def test_all_fact_and_difference_pages_are_registered(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        registered = registry[self.document["path"]]
        self.assertEqual((registered["pageCount"], registered["role"]), (121, "cited"))
        referenced = set()

        def collect(value):
            if isinstance(value, dict):
                pages = value.get("pages")
                if isinstance(pages, list):
                    referenced.update(pages)
                for item in value.values():
                    collect(item)
            elif isinstance(value, list):
                for item in value:
                    collect(item)

        collect(self.entry)
        self.assertTrue(referenced <= set(registered["pages"]))
        self.assertTrue(all(1 <= page <= 121 for page in registered["pages"]))


if __name__ == "__main__":
    unittest.main()
