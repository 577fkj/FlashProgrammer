import json
from pathlib import Path
import re
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/atmel-serial-dec18zzu-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class PendingAtmelManufacturerReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_all_six_exact_catalog_labels_remain_pending(self):
        self.assertEqual(set(self.entries), {"AT25DF041", "AT25F2048A", "AT25F4096A", "AT26DF081", "AT26DF321A", "AT25F004"})
        self.assertEqual(self.record["exactModelDefinitionsRetrieved"], 0)
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                self.assertEqual((entry["status"], self.rows[model]["status"]), ("pending", "pending"))
                self.assertEqual(self.rows[model]["reviewedFields"], [])
                self.assertFalse(entry["exactModelDefinitionRetrieved"])
                self.assertFalse(entry["candidateOperationalFieldsApplied"])
                self.assertEqual(self.rows[model]["remainingFields"], entry["remainingFields"])
                self.assertIn(RECORD, self.rows[model]["sourceSearchRecords"])

    def test_two_primary_hosted_related_model_publications(self):
        for model, candidate, version in [("AT25F2048A", "AT25F2048", "2455I-SFLSH-5/07"),
                                          ("AT25F4096A", "AT25F4096", "2454G-SFLSH-5/06")]:
            with self.subTest(model=model):
                doc = self.entries[model]["candidateDocuments"][0]
                self.assertEqual((doc["model"], doc["version"], doc["pageCount"]), (candidate, version, 19))
                self.assertTrue(doc["url"].startswith("https://ww1.microchip.com/downloads/en/DeviceDoc/"))
                with fitz.open(ROOT / doc["path"]) as pdf:
                    self.assertEqual(len(pdf), 19)
                    cover = pdf[0].get_text().replace("–", "-")
                    self.assertIn(candidate, cover)
                    self.assertIn(version, cover)
                    self.assertNotIn(model, cover)
                    self.assertNotIn(model, pdf[14].get_text())

    def test_two_byte_identification_uses_the_documented_15_command(self):
        for model, identifier in [("AT25F2048A", "1F63"), ("AT25F4096A", "1F64")]:
            with self.subTest(model=model):
                fact = self.entries[model]["candidateManufacturerFacts"][0]
                self.assertEqual((fact["identifier"], fact["readIdentificationCommand"], fact["identificationBytes"]),
                                 (identifier, "15", 2))
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFF")])
                self.assertFalse(fact["catalogIdentityMappingResolved"])
                with fitz.open(ROOT / fact["documentPath"]) as pdf:
                    self.assertIn("0001 X101", pdf[6].get_text())
                    self.assertIn(identifier[2:] + "H", pdf[7].get_text().upper())
                difference = next(x for x in self.entries[model]["fieldDifferences"]
                                  if x["field"] == "status identification transaction")
                self.assertEqual((difference["catalogGenericCommand"], difference["manufacturerCandidateCommand"]), ("9F", "15"))

    def test_related_status_tables_do_not_assign_an_exact_catalog_layout(self):
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                for fact in entry["candidateManufacturerFacts"]:
                    self.assertFalse(fact["appliedToCatalog"])
                    self.assertFalse(fact["catalogIdentityMappingResolved"])
                    with fitz.open(ROOT / fact["documentPath"]) as pdf:
                        for page in fact.get("statusPages", []):
                            self.assertIn("Status Register", pdf[page - 1].get_text())
                self.assertTrue(entry["fieldDifferences"])
                self.assertTrue(all(not x.get("mappingResolved", False) for x in entry["fieldDifferences"]))
        fact = self.entries["AT26DF321A"]["candidateManufacturerFacts"][0]
        self.assertEqual((fact["identifier"], fact["identifierFigureAsPrinted"]), ("1F4700", "1F4600"))
        self.assertFalse(fact["identifierTableFigureDiscrepancyResolved"])

    def test_only_local_status_write_access_changes(self):
        self.assertEqual(self.record["catalogAccessPoliciesChanged"], 6)
        for model, entry in self.entries.items():
            with self.subTest(model=model):
                chip = self.chips[model]
                before = entry["catalogFieldsBeforeReview"]
                for key in ["manufacturer", "model", "bus", "idMatch", "geometry", "voltageMv", "clockHz"]:
                    self.assertEqual(chip[key], before[key])
                status = chip["statusRegisters"]
                register = status["registers"][0]
                self.assertEqual(status["source"], "Catalog review")
                self.assertEqual(before["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")
                self.assertEqual(register["bits"], before["statusRegisters"]["registers"][0]["bits"])
                self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("FF", "00", "00"))
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(self.rows[model]["catalogAccessPolicy"], entry["catalogAccessPolicy"])
                self.assertFalse(entry["catalogAccessPolicy"]["importedBitLabelsVerified"])
                self.assertFalse(entry["catalogAccessPolicy"]["importedReadTransactionVerified"])

    def test_transfer_notice_retains_its_listed_root_scope(self):
        notice = self.record["transferNotice"]
        self.assertEqual((notice["pageCount"], notice["publicationDate"]), (2, "2012-10-12"))
        with fitz.open(ROOT / notice["path"]) as pdf:
            roots = pdf[0].get_text()
            self.assertIn("September 28, 2012", roots)
            self.assertIn("There is no change in ordering part number", " ".join(pdf[1].get_text().split()))
            for model, entry in self.entries.items():
                with self.subTest(model=model):
                    self.assertIsNone(re.search(r"\b" + re.escape(model) + r"\b", roots))
                    scope = entry["transferNotice"]
                    self.assertFalse(scope["exactCatalogRootListed"])
                    self.assertFalse(scope["catalogIdentityMappingResolved"])
                    for related in scope["relatedRootsListed"]:
                        self.assertRegex(roots, r"\b" + re.escape(related) + r"\b")

    def test_unretrieved_manufacturer_requests_add_no_device_facts(self):
        attempts = self.record["manufacturerSourceAttempts"]
        self.assertEqual(len(attempts), 6)
        unavailable = [x for x in attempts if not x["pdfRetrieved"]]
        self.assertEqual({x["requestedModel"] for x in unavailable}, {"AT26DF041", "AT26DF081A", "AT26DF321", "AT26F004"})
        self.assertTrue(all(x["httpStatus"] == 403 for x in unavailable))

    def test_saved_documents_are_registered_without_hardware_claims(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 2)
        self.assertEqual(registry[self.record["existingManufacturerNoticeReused"]]["pageCount"], 2)
        for entry in self.entries.values():
            self.assertFalse(entry["hardwareTestPerformed"])
            for doc in entry["candidateDocuments"]:
                self.assertEqual(registry[doc["path"]]["pageCount"], doc["pageCount"])

    def test_same_model_parallel_start_failures_are_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzu" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn("model override omitted", obstacle["modelPolicy"])


if __name__ == "__main__":
    unittest.main()
