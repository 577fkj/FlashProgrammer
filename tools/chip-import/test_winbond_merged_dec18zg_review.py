"""Verify per-model Winbond status transactions and publication records."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(name):
    return json.loads((ROOT / name).read_text(encoding="utf-8"))


class WinbondMergedReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/winbond-merged-dec18zg-review.json")
        cls.facts = cls.record["modelFacts"]

    def test_each_model_has_its_own_publications_and_pages(self):
        self.assertEqual(set(self.facts), {"W25Q64BV", "W25Q64CV", "W25Q64FV", "W25Q80BV", "W25Q80DV"})
        for model, facts in self.facts.items():
            for doc in facts["documents"]:
                with self.subTest(model=model, version=doc["version"]), fitz.open(ROOT / doc["path"]) as pdf:
                    self.assertEqual(len(pdf), doc["pageCount"])
                    first = pdf[0].get_text()
                    self.assertIn(model, first)
                    self.assertIn("Revision " + doc["version"], first)
                    self.assertTrue(doc["publicationDate"])
                    self.assertTrue(doc["url"].startswith("https://"))
                    self.assertEqual(doc["publisher"], "Winbond Electronics Corporation")
                    for pages in doc["pages"].values():
                        self.assertTrue(pages)
                        for page in pages:
                            self.assertGreaterEqual(page, 1)
                            self.assertLessEqual(page, len(pdf))

    def test_physical_status_layouts_and_lock_masks(self):
        for facts in self.facts.values():
            self.assertEqual(facts["status"]["registerCount"], 2)
            self.assertEqual(facts["status"]["readCommands"], ["05", "35"])
            self.assertEqual(facts["status"]["sr1DeviceWritableMask"], "FC")
            self.assertEqual(facts["statusWrite"]["hostDataBytes"], 2)
            self.assertEqual(facts["statusWrite"]["registerOrder"], ["SR1", "SR2"])
            self.assertEqual(facts["statusWrite"]["enableCommand"], "06")
        self.assertEqual(self.facts["W25Q64BV"]["status"]["sr2Bits"][2:], ["Reserved"] * 6)
        self.assertEqual(self.facts["W25Q64BV"]["status"]["sr2DeviceWritableMask"], "03")
        self.assertEqual(self.facts["W25Q80BV"]["status"]["sr2OtpMask"], "3C")
        self.assertEqual(self.facts["W25Q80DV"]["status"]["sr2ReservedMask"], "04")
        self.assertEqual(self.facts["W25Q80BV"]["statusWrite"]["singleDataByteClears"], ["CMP", "QE", "SRP1"])
        status = self.chips["W25Q80BV"]["statusRegisters"]["registers"][1]
        self.assertEqual((status["readOnlyMask"], status["editableMask"], status["oneTimeMask"]), ("83", "40", "3C"))

    def test_merged_80_status_has_only_documented_transactions(self):
        status = self.chips["W25Q80BV/W25Q80DV"]["statusRegisters"]
        self.assertEqual(status["source"], "Datasheet")
        self.assertEqual(status["model"], "W25Q80BV/W25Q80DV")
        self.assertEqual(status["regtype"], 2)
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35"])
        self.assertEqual(status["writeCommands"], [{"command": "01", "registers": [0, 1]}])
        self.assertEqual(status["registers"][1]["bits"][2], "LB0 (BV)/Reserved (DV)")
        self.assertEqual(status["registers"][1]["editableMask"], "40")

    def test_merged_64_status_and_publication_issue_remain_read_only(self):
        chip = self.chips["W25Q64BV/W25Q64CV/W25Q64FV"]
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["writeCommands"], [])
        self.assertTrue(all(x["editableMask"] == "00" and x["readOnlyMask"] == "FF"
                            for x in status["registers"]))
        issues = self.facts["W25Q64FV"]["publicationIssues"]
        self.assertEqual(issues[0]["versions"], ["D", "S"])
        self.assertFalse(issues[0]["resolved"])
        entry = self.reviews["W25Q64FV"]
        self.assertEqual(entry["status"], "fields-reviewed")
        self.assertTrue(entry["remainingFields"])

    def test_host_configuration_and_review_states_are_explicit(self):
        for merged in self.record["mergedRecords"]:
            model = merged["model"]
            chip, review = self.chips[model], self.reviews[model]
            if model == "W25Q80BV/W25Q80DV":
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
                self.assertEqual(chip["profile"], "nor-111-3byte")
                self.assertTrue(review["selectionSettings"]["programEraseExecutorConfigured"])
            else:
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
                self.assertNotIn("profile", chip)
                self.assertFalse(review["selectionSettings"]["programEraseExecutorConfigured"])
            self.assertEqual(review["modelVariantFacts"], {m: self.facts[m] for m in model.split("/")})
            for physical in model.split("/"):
                facts = self.facts[physical]
                self.assertEqual({k: chip["geometry"][k] for k in facts["geometry"]}, facts["geometry"])
                self.assertLessEqual(chip["clockHz"], facts["read03hMaximumClockHz"])
                supply = facts["operatingSupplyMv"]
                self.assertLessEqual(supply["min"], chip["voltageMv"]["selected"])
                self.assertGreaterEqual(supply["max"], chip["voltageMv"]["selected"])
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_timing_values_are_stored_by_publication_and_condition(self):
        self.assertEqual(self.facts["W25Q64FV"]["algorithmMaximumTimes"]["chipEraseMaxMs"], 120000)
        self.assertEqual(self.facts["W25Q64FV"]["laterMaximumTimes"]["chipEraseMaxMs"], 100000)
        timing = self.facts["W25Q80DV"]["laterMaximumTimes"]
        self.assertEqual(timing["version"], "J")
        self.assertEqual(timing["temperatureConditionsC"], [85, 105])
        self.assertEqual(timing["pageProgramMaxMs"], [3, 4])
        self.assertEqual(timing["block64KiBEraseMaxMsAsPrinted"], [1000, 200])

    def test_images_and_document_registry(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for image in self.record["images"]:
            path = ROOT / image["path"]
            self.assertTrue(path.is_file())
            self.assertEqual(path.stat().st_size, image["bytes"])
            self.assertLess(image["bytes"], 1024 * 1024)
        for facts in self.facts.values():
            for doc in facts["documents"]:
                self.assertIn(doc["path"], registry)
                self.assertEqual(registry[doc["path"]]["pageCount"], doc["pageCount"])

    def test_source_labels_and_unavailable_research_are_not_manufacturer_specs(self):
        origin = load("datasheets/import-sources/siemens-xml-dec18zg.json")
        self.assertFalse(origin["manufacturerSpecificationsConfirmed"])
        self.assertEqual(len(origin["records"]), 12)
        for record in origin["records"]:
            self.assertEqual(record["manufacturer"], "SIEMENS")
            self.assertEqual(record["attributes"]["spicmd"], "95")
            entry = self.reviews[record["model"]]
            self.assertEqual(entry["status"], "pending")
            self.assertFalse(entry["originResearch"]["manufacturerManualObtained"])
        searches = load("datasheets/manufacturer-source-searches-dec18zg.json")["entries"]
        self.assertEqual(sum(x.get("httpStatus") == 404 for x in searches), 12)
        attempts = load("datasheets/research-status.json")["parallelResearchObstacles"][-4:]
        self.assertEqual(len(attempts), 4)
        self.assertTrue(all(not x["researchResultsReceived"] for x in attempts))


if __name__ == "__main__":
    unittest.main()
