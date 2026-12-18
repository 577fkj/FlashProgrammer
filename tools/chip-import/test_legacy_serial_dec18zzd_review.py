"""Check exact model scope, AMIC publications and unverified status access."""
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


class LegacySerialReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/legacy-serial-dec18zzd-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.serial = ["A25L80PT", "A25L80PU", "EN25F64"] + [f"AF25BC{x}" for x in ("08", "16", "32", "64", "128", "256")]

    def test_nine_exact_model_states_remain_pending(self):
        for model in self.serial:
            row = self.rows[model]
            self.assertEqual(row["status"], "pending")
            self.assertEqual(row["reviewedFields"], [])
            self.assertEqual(row["catalogAccessPolicy"]["statusWrites"], "disabled")
            self.assertTrue(row["remainingFields"])
            self.assertEqual(self.entries[model]["verifiedValues"], {})
            self.assertIn("unverified", row["catalogAccessPolicy"]["statusReadDefinition"])

    def test_all_unverified_status_definitions_are_read_only(self):
        for model in self.serial:
            chip = self.chips[model]
            status = chip["statusRegisters"]
            self.assertEqual(status["source"], "Catalog review")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(len(status["registers"]), 1)
            self.assertEqual(status["registers"][0]["readCommand"], "05")
            self.assertEqual([status["registers"][0][key] for key in ("readOnlyMask", "editableMask", "oneTimeMask")],
                             ["FF", "00", "00"])
            self.assertNotIn("catalogAccessPolicy", chip)
            self.assertNotIn("profile", chip)

    def test_reimport_preserves_every_restricted_definition(self):
        tree = ET.parse(SOURCE).getroot()
        for model in self.serial:
            chip = self.chips[model]
            original = copy.deepcopy(chip)
            self.assertEqual(definition(chip, tree), chip["statusRegisters"])
            self.assertEqual(chip, original)

    def test_permissions_change_preserves_imported_commands_and_labels(self):
        permission_keys = {"readOnlyMask", "editableMask", "oneTimeMask"}
        for model in self.serial:
            difference = self.entries[model]["fieldDifferences"][0]
            before, after = difference["before"], difference["after"]
            self.assertEqual(difference["field"], "statusRegisters.applicationPermissions")
            for key in ("model", "match", "regtype"):
                self.assertEqual(before[key], after[key])
            self.assertEqual([{k: v for k, v in r.items() if k not in permission_keys} for r in before["registers"]],
                             [{k: v for k, v in r.items() if k not in permission_keys} for r in after["registers"]])
            self.assertEqual(before.get("protocol"), after.get("protocol"))

    def test_catalog_identity_geometry_supply_and_clock_are_preserved(self):
        expected = {"A25L80PT": ("372024", 1048576), "A25L80PU": ("372014", 1048576), "EN25F64": ("1C3117", 8388608)}
        for model, (ident, capacity) in expected.items():
            self.assertEqual(self.chips[model]["idMatch"], [{"value": ident, "mask": "FFFFFF"}])
            self.assertEqual(self.chips[model]["geometry"], {"capacityBytes": capacity, "pageBytes": 256})
        for entry in self.record["entries"]:
            for key, value in entry["preservedCatalogFields"].items():
                self.assertEqual(self.chips[entry["model"]][key], value)

    def test_amics_temperature_suffix_does_not_establish_boot_aliases(self):
        index = load(self.record["manufacturerIndexRecord"])
        self.assertEqual(len(index["productRows"]), 23)
        for model in ("A25L80PT", "A25L80PU"):
            self.assertEqual(index["exactModelMatches"][model], [])
            facts = self.rows[model]["candidateModelFacts"]["A25L80P v1.5"]
            self.assertFalse(facts["appliedToCatalog"])
            self.assertEqual(facts["sourcePages"]["orderingTemperatureSuffix"], [32, 33])
            self.assertIn("-U identifies industrial temperature", facts["facts"]["orderingTemperatureSuffix"])
        with fitz.open(ROOT / "datasheets/amic/A25L80P-1.5.pdf") as pdf:
            self.assertIn("Temperature", pdf[31].get_text())
            self.assertIn("A25L80P-U", pdf[32].get_text())
            self.assertNotIn("A25L80PT", pdf[32].get_text())

    def test_two_direct_manufacturer_sources_have_exact_versions(self):
        expected = {"A29002/A290021": ("Version 1.8", "2020-10-20", 32, "October, 2020 Version 1.8"),
                    "A29040B": ("Version 1.7", "2017-11-16", 29, "November, 2017, Version 1.7")}
        for doc in self.record["newDocuments"]:
            version, date, count, cover_text = expected[doc["model"]]
            self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]), (version, date, count))
            self.assertTrue(doc["url"].startswith("https://www.amictechnology.com/upload_attach/"))
            with fitz.open(ROOT / doc["path"]) as pdf:
                self.assertEqual(len(pdf), count)
                self.assertIn(cover_text, pdf[0].get_text())
                self.assertIn("AMIC Technology, Corp.", pdf[0].get_text())

    def test_a29002_version18_ordering_does_not_establish_bottom_alias(self):
        row = self.rows["A29002B"]
        self.assertEqual(row["status"], "pending")
        candidate = row["candidateModelFacts"]["A29002U Version 1.8"]
        self.assertFalse(candidate["appliedToCatalog"])
        self.assertEqual(candidate["facts"]["deviceHex"], "0D")
        self.assertEqual(candidate["sourcePages"]["ordering"], [29])
        with fitz.open(ROOT / candidate["document"]) as pdf:
            self.assertIn("A29002U-70", pdf[28].get_text())
            self.assertNotIn("A29002B", pdf[28].get_text())

    def test_a29002_top_geometry_commands_and_timing_are_version_scoped(self):
        values = self.rows["A29002T"]["verifiedValues"]
        prefix = "manufacturerRevision1.8."
        self.assertEqual(values[prefix + "ordering"]["value"]["speedGradesNs"], [70])
        geometry = values[prefix + "geometry"]["value"]
        self.assertEqual(sum(geometry["sectorBytesAscending"]), geometry["capacityBytes"])
        self.assertEqual(geometry["programUnitBytes"], 1)
        commands = values[prefix + "commands"]["value"]
        self.assertEqual(commands["autoSelect"], [["555", "AA"], ["2AA", "55"], ["555", "90"]])
        self.assertEqual(commands["unlockAndCommandAddressBits"], [0, 11])
        self.assertEqual(commands["commandCycleIntervalStrictlyLessThanUs"], 50)
        self.assertFalse(commands["executorConfigured"])
        timing = values[prefix + "timing"]["value"]
        self.assertEqual((timing["sectorEraseMaxMs"], timing["chipEraseMaxMs"], timing["byteProgramMaxUs"]), (8000, 64000, 300))
        self.assertEqual((timing["acTableByteProgramTypicalUs"], timing["performanceTableByteProgramTypicalUs"]), (7, 35))
        self.assertTrue(any("7 us" in x and "35 us" in x for x in self.rows["A29002T"]["remainingFields"]))
        self.assertEqual(self.rows["A29002T"]["status"], "fields-reviewed")

    def test_original_sources_preserve_unresolved_high_voltage_fields(self):
        top = self.rows["A29002T"]["verifiedValues"]["manufacturerRevision1.8.protection"]["value"]
        self.assertEqual((top["hardwareA9VidProseMinMv"], top["hardwareA9VidDcTableMinMv"]), (11500, 10500))
        self.assertFalse(top["sectorProtectUnprotectPulseProcedureProvided"])
        current = self.rows["A29040B"]["manufacturerOriginalSourceCrossCheck"]
        self.assertEqual(current["hardwareVidMinimumMv"], {"prose": 11500, "dcTable": 10500})
        self.assertFalse(current["remainingFieldsResolved"])
        self.assertFalse(current["executorConfigured"])
        self.assertEqual(len(self.rows["A29040B"]["remainingFields"]), 3)

    def test_document_registry_and_review_records_cover_all_new_pages(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for doc in self.record["newDocuments"]:
            registered = registry[doc["path"]]
            self.assertEqual((registered["pageCount"], registered["role"]), (doc["pageCount"], "cited"))
            self.assertTrue({n for pages in doc["pages"].values() for n in pages} <= set(registered["pages"]))
        for entry in self.record["entries"]:
            self.assertEqual(entry["remainingFields"], self.rows[entry["model"]]["remainingFields"])
            for value in entry["verifiedValues"].values():
                self.assertTrue(set(value["pages"]) <= set(registry[value["document"]]["pages"]))
        self.assertEqual((self.record["newManufacturerDocumentsSaved"], self.record["newPublicationVersionsRetrieved"],
                          self.record["modelsNewlyCompleted"]), (2, 1, 0))
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
