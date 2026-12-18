"""Check model-specific source searches and read-only imported status definitions."""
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


class PendingSerialReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["key"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["key"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/pending-serial-dec18zzb-review.json")

    def test_imported_commands_and_labels_are_preserved_without_writes(self):
        for entry in self.record["entries"]:
            chip = self.chips[entry["key"]]
            status = chip["statusRegisters"]
            with self.subTest(model=chip["model"]):
                self.assertEqual(status["source"], "Catalog review")
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual({k: status[k] for k in ["model", "match", "regtype"]},
                                 entry["preservedImportedStatusIdentity"])
                self.assertEqual([{k: reg[k] for k in ["index", "name", "readCommand", "readLength", "readByteIndex", "bits"]}
                                  for reg in status["registers"]], entry["preservedImportedRegisters"])
                self.assertTrue(all((reg["readOnlyMask"], reg["editableMask"], reg["oneTimeMask"]) == ("FF", "00", "00")
                                    for reg in status["registers"]))
                for key, value in entry["preservedCatalogFields"].items():
                    self.assertEqual(chip[key], value)

    def test_import_preserves_both_read_only_definitions(self):
        tree = ET.parse(SOURCE).getroot()
        for entry in self.record["entries"]:
            chip = self.chips[entry["key"]]
            original = copy.deepcopy(chip)
            self.assertEqual(definition(chip, tree), chip["statusRegisters"])
            self.assertEqual(chip, original)
            self.assertNotIn("catalogAccessPolicy", chip)
            self.assertEqual(self.rows[entry["key"]]["catalogAccessPolicy"]["statusWrites"], "disabled")

    def test_exact_winbond_document_listing_does_not_establish_protocol_equivalence(self):
        entry = next(x for x in self.record["entries"] if x["model"] == "W25R256JW")
        self.assertEqual(self.chips[entry["key"]]["statusRegisters"]["model"], "W25Q256JW_1.8V")
        official = next(x for x in entry["sourceAttempts"] if x["name"] == "official")
        self.assertEqual(official["httpStatus"], 200)
        self.assertTrue(any(x["text"] == "W25R256JW Data Sheet" and "DA00-W25R256JW.html" in x["url"]
                            for x in official["links"]))
        redirect = next(x for x in entry["sourceAttempts"] if x["name"] == "official-javascript-redirect")
        self.assertEqual(redirect["httpStatus"], 403)
        self.assertFalse(entry["fullManufacturerManualRetrieved"])
        with fitz.open(ROOT / entry["document"]["path"]) as pdf:
            self.assertIn("W25R256JW", pdf[33].get_text())

    def test_gigadevice_package_and_temperature_options_use_exact_product_table(self):
        entry = next(x for x in self.record["entries"] if x["model"] == "GD25LF512MF")
        row = self.rows[entry["key"]]
        self.assertEqual(row["verifiedValues"]["packageOptions"]["value"],
                         ["SOP16 300mil", "WSON8 8x6mm", "TFBGA24 5x5 ball array"])
        self.assertEqual(row["verifiedValues"]["productTable.temperatureRangesC"]["value"],
                         [[-40, 85], [-40, 105], [-40, 125]])
        self.assertEqual(row["verifiedValues"]["productTable.featureNames"]["value"],
                         "PASSWORD,CRC,ECC,Default 4I/O,H/W RESET,WP#,Security Registers with OTP Locks,Suspend,Unique ID")
        with fitz.open(ROOT / entry["document"]["path"]) as pdf:
            text = pdf[0].get_text()
            for expected in ["GD25LF512MF", "SOP16 300mil", "WSON8 8x6mm", "TFBGA24 5x5 ball array"]:
                self.assertIn(expected, text)
        manufacturer = next(x for x in entry["sourceAttempts"] if x["name"] == "manufacturer")
        self.assertEqual(manufacturer["httpStatus"], 200)
        self.assertFalse(manufacturer["pdfRetrieved"])
        self.assertNotIn("GD25LF256F", " ".join(x["path"] for x in row["documents"]))

    def test_source_retrieval_failures_preserve_partial_review(self):
        for entry in self.record["entries"]:
            row = self.rows[entry["key"]]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(row["remainingFields"], entry["remainingFields"])
            self.assertFalse(entry["fullManufacturerManualRetrieved"])
            self.assertTrue(all(not attempt.get("pdfRetrieved", False) for attempt in entry["sourceAttempts"]))
            self.assertEqual(len(entry["fieldDifferences"]), 3)
        self.assertEqual(self.record["modelsNewlyCompleted"], 0)
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 0)
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_parallel_delegation_record_reports_no_child_results(self):
        item = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                    if any("dec18zzb" in group for group in x["groups"]))
        self.assertEqual(len(item["groups"]), 3)
        self.assertTrue(all("dec18zzb" in group for group in item["groups"]))
        self.assertIn("Unknown model gpt-6.1-sol", item["result"])
        self.assertFalse(item["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
