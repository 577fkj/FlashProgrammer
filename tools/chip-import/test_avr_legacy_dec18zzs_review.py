import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/avr-legacy-dec18zzs-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class LegacyAvrManufacturerReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_exact_model_scope_and_official_pdf_sources(self):
        self.assertEqual(set(self.entries), {"ATmega164", "ATmega324", "ATmega165", "ATmega169", "ATtiny15"})
        for model, version, count in [("ATmega165", "2573G-AVR-07/09", 336), ("ATmega169", "2514P-AVR-07/06", 365)]:
            with self.subTest(model=model):
                doc = self.entries[model]["document"]
                self.assertEqual((doc["version"], doc["pageCount"]), (version, count))
                self.assertTrue(doc["url"].startswith("https://ww1.microchip.com/downloads/en/DeviceDoc/"))
                with fitz.open(ROOT / doc["path"]) as pdf:
                    self.assertEqual(len(pdf), count)
                    self.assertIn(model, pdf[0].get_text())

    def test_extended_fuse_write_access_is_disabled(self):
        for model in ["ATmega165", "ATmega169"]:
            with self.subTest(model=model):
                ext = next(x for x in self.chips[model]["features"]["avr"]["registers"] if x["name"] == "ext")
                self.assertEqual(ext["bits"], ["RSTDISBL", "BODLEVEL0", "BODLEVEL1", "BODLEVEL2", "", "", "", ""])
                self.assertFalse(ext["writable"])
                access = self.entries[model]["extendedFuseAccess"]
                self.assertEqual((access["writableMaskHex"], access["readCommand"]), ("00", "50080000"))
                self.assertFalse(access["catalogWriteCommandEnabled"])
                self.assertEqual(self.rows[model]["protocolFacts"]["extendedFuseAccess"], access)
                self.assertNotIn("ext", self.rows[model]["protocolFacts"]["isp"]["writeRegister"])
                self.assertEqual(access["writeCommandDocumented"], "ACA4")
                self.assertNotIn("features.avr.registers.ext.bits", self.rows[model]["reviewedFields"])

    def test_catalog_signatures_and_geometry_are_retained(self):
        for model, identification in [("ATmega165", "1E9410"), ("ATmega169", "1E9411")]:
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=identification, mask="FFFFFF")])
                self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=16384, pageBytes=64))
                entry = self.entries[model]
                self.assertEqual(entry["manufacturerFacts"]["documentedSignature"], "1E9405")
                self.assertFalse(entry["catalogSignatureChanged"])
                self.assertFalse(entry["catalogBitLabelsChanged"])
                self.assertTrue(all(not difference.get("revisionAssociationResolved", False)
                                    for difference in entry["sourceDifferences"]))

    def test_reserved_bit_note_is_in_the_original_manual(self):
        for model, page in [("ATmega165", 247), ("ATmega169", 267)]:
            with self.subTest(model=model):
                entry = self.entries[model]
                self.assertTrue(entry["manufacturerFacts"]["extendedFuseBit0MustRemainUnprogrammed"])
                self.assertEqual(entry["manufacturerFacts"]["extendedFuseBitsLowFirst"][0], "RESERVED")
                with fitz.open(ROOT / entry["document"]["path"]) as pdf:
                    text = pdf[page - 1].get_text()
                    self.assertIn("RESERVED", text)
                    self.assertIn("This bit should never be programmed", text)

    def test_device_pack_has_no_exact_unsuffixed_definitions(self):
        fact = self.record["devicePackSearch"]
        self.assertEqual(fact["version"], "3.6.299")
        self.assertEqual(set(fact["requestedMembers"]), {f"atdf/{m}.atdf" for m in ["ATmega164", "ATmega324", "ATmega165", "ATmega169"]})
        self.assertEqual(fact["matchingMembersFound"], [])
        self.assertFalse(fact["exactModelDefinitionsRetrieved"])
        self.assertFalse(fact["relatedModelsAppliedToCatalog"])
        self.assertIn("atdf/ATmega165A.atdf", fact["relatedMembersPresent"])

    def test_candidate_model_documents_are_not_applied(self):
        for model in ["ATmega164", "ATmega324"]:
            entry = self.entries[model]
            self.assertEqual((entry["candidateDocument"]["model"], entry["candidateDocument"]["version"]),
                             ("ATmega644", "2593O-AVR-02/12"))
            self.assertFalse(entry["candidateDocumentAppliedToCatalog"])
            self.assertFalse(entry["catalogOperationalFieldsChanged"])
            self.assertTrue(entry["catalogSourceAdded"])
            source = next(x for x in self.chips[model]["source"]
                          if x["location"] == entry["candidateDocument"]["url"])
            self.assertIn("ATmega644/V", source["details"])
            self.assertIn("not applied", source["details"])
            with fitz.open(ROOT / entry["candidateDocument"]["path"]) as pdf:
                self.assertEqual(len(pdf), 376)
                self.assertIn("ATmega644/V", pdf[0].get_text())
        tiny = self.entries["ATtiny15"]
        self.assertEqual(tiny["candidateDocument"]["model"], "ATtiny15L")
        self.assertFalse(tiny["candidateDocumentAppliedToCatalog"])
        self.assertFalse(tiny["catalogFieldsChanged"])

    def test_documents_are_registered_and_statuses_remain_incomplete(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 3)
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                doc = entry.get("document", entry.get("candidateDocument"))
                self.assertEqual(registry[doc["path"]]["pageCount"], doc["pageCount"])
                self.assertEqual(self.rows[model]["status"], "fields-reviewed")
                self.assertEqual(self.rows[model]["remainingFields"], entry["remainingFields"])
                self.assertTrue(entry["remainingFields"])
                self.assertFalse(entry["hardwareTestPerformed"])
                self.assertIn(RECORD, self.rows[model]["sourceSearchRecords"])

    def test_same_model_parallel_failure_is_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzs" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
