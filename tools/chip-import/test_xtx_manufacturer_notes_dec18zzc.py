"""Check XTX application-note scope, model-specific facts and status-write restrictions."""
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


class XtxManufacturerNoteChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/xtx-manufacturer-notes-dec18zzc-review.json")

    def test_two_new_publications_have_exact_model_dates_and_publisher(self):
        expected = {"XT25F128B": ("2022-04-21", "Apr. 21. 2022"),
                    "XT25F16B": ("2023-11-22", "2023-11-22")}
        self.assertEqual(len(self.record["newDocuments"]), 2)
        for document in self.record["newDocuments"]:
            date, printed_date = expected[document["model"]]
            self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                             ("Rev.1.0", date, 9))
            self.assertEqual(document["publisher"], "XTX Technology Inc.")
            self.assertIn("websiteDownload?fileId=", document["url"])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 9)
                self.assertIn(document["model"], pdf[0].get_text())
                self.assertIn(document["publisher"], pdf[0].get_text())
                self.assertIn(printed_date, pdf[8].get_text())

    def test_sixteen_megabit_note_preserves_supply_discrepancy_and_disables_writes(self):
        row = self.rows["XT25F16B"]
        values = row["verifiedValues"]
        conditions = values["manufacturerNote.operatingConditions"]["value"]
        self.assertEqual((conditions["supplyMinMv"], conditions["supplyMaxMv"], conditions["normalRead03MaxHz"]),
                         (2700, 3600, 80000000))
        self.assertEqual(row["protocolFacts"]["operatingSupplyMv"]["min"], 2300)
        self.assertEqual(self.chips["XT25F16B"]["voltageMv"]["selected"], 3300)
        self.assertEqual(values["manufacturerNote.operationMaxMs"]["value"],
                         {"statusWrite": 3000, "pageProgram": 0.7, "sector4KiBErase": 4000,
                          "block32KiBErase": 3000, "block64KiBErase": 4000, "chipErase": 20000,
                          "conditionTemperatureMaxC": 85})
        self.assertTrue(any("1000 ms" in x and "3000 ms" in x for x in row["remainingFields"]))
        self.assertTrue(any("2.3 V" in x and "2.7 V" in x for x in row["remainingFields"]))
        self.assertFalse(row["protocolFacts"]["host"]["statusWritesEnabled"])
        self.assertFalse(values["manufacturerNote.statusRegisters"]["value"]["uniqueIdFramingEstablished"])

    def test_uid_address_is_density_specific_and_excludes_sixteen_megabit_device(self):
        for model, address in [("XT25F32B", "000194"), ("XT25F64B", "000194"), ("XT25F128B", "000094")]:
            frame = self.rows[model]["verifiedValues"]["manufacturerNote.uniqueIdTransaction"]["value"]
            self.assertEqual((frame["opcode"], frame["addressBytes"], frame["addressHex"],
                              frame["dummyBytes"], frame["responseBytes"]), ("5A", 3, address, 1, 16))
            self.assertFalse(frame["executorConfigured"])
        self.assertNotIn("manufacturerNote.uniqueIdTransaction", self.rows["XT25F16B"]["verifiedValues"])
        document = self.record["existingManufacturerNote"]
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertIn("32&64&128", pdf[1].get_text())
            self.assertIn("000194H(3 Bytes)", pdf[2].get_text())
            self.assertIn("XT25F128B UID access address is 000094H", pdf[2].get_text())

    def test_specific_128_megabit_layout_is_retained_under_generic_lock_conflict(self):
        row = self.rows["XT25F128B"]
        status = self.chips["XT25F128B"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "LB0(OTP)", "LB1(OTP)", "WPS", "", "CMP", ""])
        note = row["verifiedValues"]["manufacturerNote.statusRegisters"]["value"]
        self.assertEqual(note["bitsLowFirst"][1], ["SRP1", "QE", "LB0", "LB1", "WPS", "", "CMP", ""])
        self.assertTrue(any("AN10061" in x and "S10" in x and "S11" in x and "S12" in x
                            for x in row["remainingFields"]))
        self.assertFalse(row["protocolFacts"]["securityLockScopeEstablished"])
        self.assertEqual(row["documents"][0]["revisionHistoryDate"], "2020-03-30")
        self.assertTrue(any("Mar/20/2020" in x and "Mar-30-2020" in x for x in row["remainingFields"]))

    def test_three_writable_catalog_definitions_are_now_read_only(self):
        tree = ET.parse(SOURCE).getroot()
        for model, registers in [("XT25F16B", 2), ("XT25F32B", 1), ("XT25F64B", 2)]:
            chip = self.chips[model]
            status = chip["statusRegisters"]
            self.assertEqual(len(status["registers"]), registers)
            self.assertEqual(status["writeCommands"], [])
            self.assertTrue(all((reg["readOnlyMask"], reg["editableMask"], reg["oneTimeMask"]) == ("FF", "00", "00")
                                for reg in status["registers"]))
            self.assertEqual(status["source"], "Datasheet" if model == "XT25F16B" else "Catalog review")
            original = copy.deepcopy(chip)
            self.assertEqual(definition(chip, tree), status)
            self.assertEqual(chip, original)
            self.assertNotIn("catalogAccessPolicy", chip)

    def test_current_product_api_matches_do_not_change_pending_model_identity(self):
        search = self.record["pendingExactModelSearches"]
        index = load(search["record"])
        self.assertEqual([x["recordCount"] for x in index["responses"]], [125, 128])
        for model in search["models"]:
            self.assertEqual(self.rows[model]["status"], "pending")
            self.assertTrue(all(response["exactModelMatches"][model] == [] for response in index["responses"]))
            self.assertEqual(self.rows[model]["documents"], [])
        self.assertTrue(all(x["httpStatus"] == 200 and x["responseStatus"] for x in index["responses"]))

    def test_cited_pages_cover_all_new_note_facts(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for document in self.record["newDocuments"]:
            registered = registry[document["path"]]
            self.assertEqual((registered["pageCount"], registered["role"]), (9, "cited"))
            referenced = {n for group in document["pages"].values() for n in group}
            self.assertTrue(referenced <= set(registered["pages"]))
        for entry in self.record["entries"]:
            for value in entry["verifiedValues"].values():
                self.assertTrue(set(value["pages"]) <= set(registry[value["document"]]["pages"]))

    def test_unresolved_fields_and_preserved_catalog_values_prevent_completion(self):
        for entry in self.record["entries"]:
            row = self.rows[entry["model"]]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(row["remainingFields"], entry["remainingFields"])
            self.assertTrue(row["remainingFields"])
            for key, value in entry["preservedCatalogFields"].items():
                self.assertEqual(self.chips[entry["model"]][key], value)
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 2)
        self.assertEqual(self.record["modelsNewlyCompleted"], 0)
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
