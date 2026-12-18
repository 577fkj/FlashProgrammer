"""Check manufacturer product tables and unresolved exact-model status access."""
import copy
import json
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

from bs4 import BeautifulSoup
import fitz

from import_neo_status import definition, SOURCE


ROOT = Path(__file__).resolve().parents[2]
MODELS = {"GD25F256F", "GD55LT512WE"}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class GigaDeviceFLtReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/gigadevice-f-lt-dec18zzv-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_exact_product_tables_are_saved_with_distinct_source_scope(self):
        self.assertEqual(set(self.entries), MODELS)
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for model, entry in self.entries.items():
            doc = entry["document"]
            self.assertEqual(doc["sourceType"], "manufacturer web table excerpt")
            self.assertIn(model.lower(), doc["url"])
            self.assertEqual((doc["pageCount"], doc["pages"]), (1, [1]))
            self.assertEqual(registry[doc["path"]]["role"], "cited")
            with fitz.open(ROOT / doc["path"]) as pdf:
                self.assertEqual(len(pdf), 1)
                text = pdf[0].get_text()
                self.assertIn(model, text)
                self.assertIn("Captured 2026-12-18", text)
                self.assertIn("Packages:", text)
                self.assertIn("Contact us to request the Datasheet", text)

    def test_package_and_temperature_values_match_captured_manufacturer_html(self):
        for model, entry in self.entries.items():
            soup = BeautifulSoup((ROOT / entry["document"]["htmlCapture"]).read_text(
                encoding="utf-8"), "html.parser")
            fields = {x.select_one(".fful-box-ri-tit").get_text(" ", strip=True):
                      x.select_one(".fful-box-ri-text").get_text(" ", strip=True)
                      for x in soup.select(".fful-box-ri")}
            values = self.rows[model]["verifiedValues"]
            self.assertEqual(values["packageOptions"]["value"], fields["Packages"].split(","))
            self.assertEqual(values["industrialTemperatureOptions"]["value"],
                             fields["Temperature (Industrial)"].replace("℃", " C").split(","))
            self.assertEqual(values["productFeatureLabels"]["value"], fields["Features"].split(","))
            self.assertEqual(entry["manufacturerProductFields"], fields)
            self.assertIn("SOP16 300mil", values["packageOptions"]["value"])
            self.assertIn("TFBGA24 5x5 ball array", values["packageOptions"]["value"])

    def test_unresolved_labels_do_not_authorize_status_writes(self):
        for model in MODELS:
            chip = self.chips[model]
            status = chip["statusRegisters"]
            self.assertEqual((status["source"], status["match"]),
                             ("Catalog review", "manufacturer-default"))
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35"])
            self.assertEqual([(x["readOnlyMask"], x["editableMask"], x["oneTimeMask"])
                              for x in status["registers"]], [("FF", "00", "00")] * 2)
            self.assertFalse(self.rows[model]["catalogAccessPolicy"]["statusWritesEnabled"])
            self.assertFalse(self.rows[model]["catalogAccessPolicy"]["importedBitLabelsVerified"])
            self.assertNotIn("norStatusEditor", chip)
            self.assertNotIn("nor", chip)
            self.assertNotIn("profile", chip)

    def test_reimport_retains_catalog_access_policy_without_mutation(self):
        tree = ET.parse(SOURCE).getroot()
        for model in MODELS:
            chip = copy.deepcopy(self.chips[model])
            original = copy.deepcopy(chip)
            self.assertEqual(definition(chip, tree), original["statusRegisters"])
            self.assertEqual(chip, original)

    def test_existing_identification_geometry_and_host_settings_are_preserved(self):
        for model, signature, capacity, supply in [
            ("GD25F256F", "C84319", 33554432, 0),
            ("GD55LT512WE", "C8661A", 67108864, 1800),
        ]:
            chip = self.chips[model]
            self.assertEqual(chip["idMatch"], [{"value": signature, "mask": "FFFFFF"}])
            self.assertEqual(chip["geometry"], {"capacityBytes": capacity, "pageBytes": 256})
            self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (supply, 0))
            self.assertNotIn("idMatch", self.rows[model]["reviewedFields"])
            self.assertNotIn("geometry.pageBytes", self.rows[model]["reviewedFields"])
            self.assertNotIn("statusRegisters", self.rows[model]["reviewedFields"])
            for key, value in self.entries[model]["catalogIdentityPreserved"].items():
                self.assertEqual(chip[key], value)

    def test_public_summary_and_distributor_downloads_remain_candidates(self):
        summary = self.entries["GD25F256F"]["publicSummaryCandidate"]
        self.assertEqual((summary["reportedVersion"], summary["reportedFullPageCount"]), ("1.0", 66))
        self.assertFalse(summary["originalPdfRetrieved"])
        self.assertFalse(summary["pageNumbersVerified"])
        self.assertFalse(summary["appliedToCatalog"])
        self.assertEqual(summary["summaryClaims"]["programPageBytes"], 256)
        self.assertFalse(self.rows["GD25F256F"]["manufacturerCandidateReview"]["technicalFieldsApplied"])
        registered = {x["path"] for x in load("datasheets/document-review.json")}
        for rejected in self.record["excludedDownloads"]:
            self.assertNotIn(rejected["path"], registered)
        self.assertEqual(self.record["exactManufacturerDatasheetsRetrieved"], 0)

    def test_partial_review_and_all_catalog_entries_are_retained(self):
        self.assertEqual(len(load("chips.json")["chips"]), 3185)
        self.assertEqual(len(load("datasheets/review.json")["chips"]), 3185)
        self.assertEqual(self.record["modelsNewlyCompleted"], 0)
        for model, entry in self.entries.items():
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertEqual(self.rows[model]["remainingFields"], entry["remainingFields"])
            self.assertTrue(any("JEDEC ID" in x for x in entry["remainingFields"]))
            self.assertEqual(len(entry["fieldDifferences"]), 3)
            self.assertEqual(self.rows[model]["documents"][-1], entry["document"])

    def test_parallel_service_failure_is_recorded_without_research_results(self):
        records = load("datasheets/research-status.json")["parallelResearchObstacles"]
        record, = [x for x in records if len(x["groups"]) == 3 and
                   all("dec18zzv" in group for group in x["groups"])]
        self.assertIn("model override omitted", record["modelPolicy"])
        self.assertIn("Unknown model gpt-6.1-sol", record["result"])
        self.assertFalse(record["researchResultsReceived"])
        self.assertTrue(any(x.get("publicPageLimit") == 2 and x.get("httpStatus") == 403
                            for x in self.record["sourceAttempts"]))


if __name__ == "__main__":
    unittest.main()
