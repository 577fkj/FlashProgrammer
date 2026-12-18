import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = {
    "N25Q032A", "N25Q064A", "N25Q00AA13G", "N25Q0128A", "N25Q0U64A", "N25Q0U128A",
    "N25Q00A..3G", "N25Q032..1E", "N25Q032..3E", "N25Q064..1E", "N25Q064..3E",
    "N25Q128..1E", "N25Q128..3E", "N25Q256..1E", "N25Q256..3E", "N25Q512..1G", "N25Q512..3G",
}
UNRESOLVED = {"N25Q016", "N25Q00A..1G"}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class N25QReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/n25q-dec18zy-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_exact_publications_enable_only_status_reads(self):
        self.assertEqual(set(self.entries), MODELS)
        for model, entry in self.entries.items():
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["protocol"], "catalog-status-v1")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(len(status["registers"]), 1)
            register = status["registers"][0]
            self.assertEqual((register["readCommand"], register["readLength"], register["readByteIndex"]), ("05", 1, 0))
            self.assertEqual((register["editableMask"], register["readOnlyMask"], register["oneTimeMask"]), ("00", "FF", "00"))
            self.assertEqual(entry["statusBitAccess"]["catalogEditableBits"], [])
            self.assertEqual(self.rows[model]["verifiedValues"]["statusRegisters.layout"], status)
            self.assertFalse(entry["hardwareTestPerformed"])

    def test_manufacturer_bit_permissions_are_separate_from_catalog_permissions(self):
        for model, entry in self.entries.items():
            access = entry["statusBitAccess"]
            if model.startswith("N25Q032"):
                self.assertEqual(access["manufacturerWritableBits"], [2, 3, 4, 5, 7])
                self.assertEqual(access["manufacturerReservedBits"], [6])
                self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][6], "")
            else:
                self.assertEqual(access["manufacturerWritableBits"], [2, 3, 4, 5, 6, 7])
                self.assertEqual(access["manufacturerReservedBits"], [])
                self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][6], "BP3")
            self.assertEqual(access["manufacturerReadOnlyBits"], [0, 1])
            self.assertEqual(access["manufacturerOneTimeBits"], [7] if model == "N25Q128..3E" else [])

    def test_flag_layout_and_suspend_constraints_are_model_specific(self):
        large = {"N25Q00AA13G", "N25Q00A..3G", "N25Q256..1E", "N25Q256..3E", "N25Q512..1G", "N25Q512..3G"}
        for model, entry in self.entries.items():
            flag = entry["flagStatusRegister"]
            self.assertEqual((flag["readCommand"], flag["clearCommand"], flag["readBytes"]), ("70", "50", 1))
            self.assertEqual(flag["bitsLowFirst"], ["ADDRESS_4BYTE" if model in large else "", "PROTECTION_ERROR",
                             "PROGRAM_SUSPEND", "VPP_ERROR", "PROGRAM_ERROR", "ERASE_ERROR", "ERASE_SUSPEND", "READY"])
            self.assertEqual((flag["readyMask"], flag["readyValue"], flag["suspendMask"]), ("80", "80", "44"))
            self.assertFalse(flag["executorConfigured"])
            execution = entry["statusWriteExecutionReview"]
            self.assertTrue(execution["stateTableRejectsWrsrDuringSuspend"])
            self.assertFalse(execution["canWriteStatus"])
            with fitz.open(ROOT / execution["document"]) as pdf:
                text = "\n".join(pdf[p - 1].get_text() for p in execution["pages"])
                self.assertIn("WRITE STATUS REGISTER", text)
                self.assertIn("Operations Allowed/Disallowed During Device States", text)

    def test_new_uniform_and_stacked_parts_are_only_partially_reviewed(self):
        for model, expected in {"N25Q128..3E": ("20BA18", 16777216, "3", "E"),
                                "N25Q512..1G": ("20BB20", 67108864, "1", "G")}.items():
            entry = self.entries[model]
            identity = entry["manufacturerIdentity"]
            self.assertEqual((identity["id"], identity["capacityBytes"], identity["voltageCode"], identity["blockStructureCode"]), expected)
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertEqual(self.chips[model]["geometry"], {"capacityBytes": expected[1], "pageBytes": 256})
            self.assertTrue(entry["remainingFields"])
        self.assertEqual(self.entries["N25Q512..1G"]["manufacturerIdentity"]["dieCount"], 2)
        self.assertEqual(self.entries["N25Q512..1G"]["manufacturerIdentity"]["dieCapacityBytes"], 33554432)

    def test_missing_exact_publications_do_not_enable_status_execution(self):
        unresolved = {x["model"]: x for x in self.record["unresolvedEntries"]}
        self.assertEqual(set(unresolved), UNRESOLVED)
        for model, entry in unresolved.items():
            self.assertNotIn("statusRegisters", self.chips[model])
            self.assertEqual(entry["importedStatusDefinition"]["source"], "NeoProgrammer 2.2.0.10")
            self.assertNotIn("protocol", entry["importedStatusDefinition"])
            self.assertFalse(entry["manufacturerStatusLayoutVerified"])
            self.assertFalse(entry["catalogStatusExecutionAvailable"])
            self.assertTrue(entry["remainingFields"])
            self.assertEqual(self.rows[model]["status"], "fields-reviewed" if model == "N25Q016" else "pending")
        self.assertEqual(self.chips["N25Q016"]["idMatch"], [{"value": "20BA15", "mask": "FFFFFF"}])
        self.assertNotIn("flagStatusRegister", self.rows["N25Q016"]["verifiedValues"])

    def test_catalog_selection_and_nonstatus_fields_are_preserved(self):
        for model, entry in self.entries.items():
            chip = self.chips[model]
            self.assertEqual(entry["selectionSettings"]["supplyMv"], chip["voltageMv"]["selected"])
            self.assertEqual(entry["selectionSettings"]["clockHz"], chip["clockHz"])
            self.assertEqual(entry["selectionSettings"]["idMatch"], chip["idMatch"])
            self.assertEqual(entry["selectionSettings"]["geometry"], chip["geometry"])
            self.assertEqual(entry["remainingFields"], self.rows[model]["remainingFields"])
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")

    def test_new_publications_are_saved_and_registered(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(len(self.record["newDocuments"]), 3)
        for doc in self.record["newDocuments"]:
            self.assertEqual(registry[doc["path"]]["pageCount"], doc["pageCount"])
            with fitz.open(ROOT / doc["path"]) as pdf:
                self.assertEqual(len(pdf), doc["pageCount"])
                self.assertIn(doc["versionMarker"], pdf[0].get_text())
                self.assertIn("Micron", pdf[0].get_text())

    def test_exact_source_wording_differences_remain_recorded(self):
        for model in ("N25Q256..1E", "N25Q256..3E"):
            entry = self.entries[model]
            self.assertTrue(any(x["field"] == "flag-status read-command wording" and not x["resolved"]
                                for x in entry["sourceDifferences"]))
            self.assertTrue(any("wording" in x for x in entry["remainingFields"]))
        for model in ("N25Q00AA13G", "N25Q00A..3G", "N25Q512..1G", "N25Q512..3G"):
            self.assertTrue(any(x["field"] == "flag-status clear-command wording" and not x["resolved"]
                                for x in self.entries[model]["sourceDifferences"]))

    def test_parallel_research_and_network_obstacles_are_recorded(self):
        research = load("datasheets/research-status.json")["parallelResearchObstacles"]
        for suffix in ("dec18zx", "dec18zy"):
            item = next(x for x in research if all(suffix in group for group in x["groups"]))
            self.assertEqual(len(item["groups"]), 3)
            self.assertFalse(item["researchResultsReceived"])
        self.assertTrue(any(x.get("httpStatus") == 403 for x in self.record["sourceAttempts"]))
        self.assertTrue(any(x.get("httpStatus") == 429 for x in self.record["sourceAttempts"]))
        related = next(x for x in self.record["sourceAttempts"] if x.get("documentScope") == "3V")
        self.assertEqual(related["model"], "N25Q00A..1G")
        self.assertTrue(related["pdfRetrieved"])
        self.assertFalse(related["appliedToCatalog"])


if __name__ == "__main__":
    unittest.main()
