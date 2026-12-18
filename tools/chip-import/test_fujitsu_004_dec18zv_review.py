import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class Fujitsu004ReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/fujitsu-004-dec18zv-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.extra = load("datasheets/manufacturer-extra-dec18zv-review.json")

    def test_identification_and_selection_values_are_individually_reviewed(self):
        self.assertEqual(set(self.entries), {"MBM29F004BC", "MBM29F004TC"})
        for model, device in (("MBM29F004BC", "7B"), ("MBM29F004TC", "77")):
            with self.subTest(model=model):
                chip, row = self.chips[model], self.rows[model]
                self.assertEqual(chip["manufacturer"], "Fujitsu")
                self.assertEqual(chip["bus"], "PARALLEL")
                self.assertEqual(chip["idMatch"], [{"value": "0400" + device, "mask": "FFFFFF"}])
                self.assertEqual(row["verifiedValues"]["idMatch"]["value"], chip["idMatch"])
                self.assertEqual(row["protocolFacts"]["identificationBytes"], ["04", device])
                self.assertEqual(row["protocolFacts"]["catalogIdPadding"], "00 between the manufacturer and device bytes")
                self.assertEqual(chip["geometry"], {"capacityBytes": 524288, "pageBytes": 1})
                self.assertEqual(chip["clockHz"], 0)
                self.assertEqual(chip["voltageMv"]["selected"], 4500)
                self.assertIn("clockHz", row["reviewedFields"])

    def test_ordering_and_speed_grade_conditions_are_explicit(self):
        for model in self.entries:
            facts = self.rows[model]["protocolFacts"]
            expected = [model + "-" + grade + package for grade in ("70", "90")
                        for package in ("PFTN", "PFTR", "PD")]
            self.assertEqual(facts["orderingPartNumbers"], expected)
            self.assertEqual(facts["readCycleMinNsBySpeedGrade"], {"-70": 70, "-90": 90})
            self.assertEqual(facts["writeCycleMinNsBySpeedGrade"], {"-70": 70, "-90": 90})
            self.assertEqual(facts["ambientTemperatureCBySpeedGrade"],
                             {"-70": {"min": -20, "max": 70}, "-90": {"min": -40, "max": 85}})
            self.assertEqual(facts["writePulseMinNsBySpeedGrade"], {"-70": 35, "-90": 45})
            self.assertEqual(facts["dataSetupMinNsBySpeedGrade"], {"-70": 30, "-90": 45})
            self.assertEqual(facts["addressHoldMinNs"], 45)
            self.assertEqual(facts["powerUpVccSetupMinUs"], 50)

    def test_sector_ranges_cover_each_array_without_inferring_address_column_values(self):
        for model, sizes in (("MBM29F004BC", [16384, 8192, 8192, 32768] + [65536] * 7),
                             ("MBM29F004TC", [65536] * 7 + [32768, 8192, 8192, 16384])):
            facts = self.rows[model]["protocolFacts"]
            self.assertEqual(facts["sectorBytesInAddressOrder"], sizes)
            ranges = facts["sectorAddressRanges"]
            self.assertEqual(len(ranges), 11)
            address = 0
            for size, sector in zip(sizes, ranges):
                self.assertEqual(sector["firstByte"], address)
                self.assertEqual(sector["lastByte"], address + size - 1)
                address += size
            self.assertEqual(address, 524288)

    def test_algorithm_times_do_not_supply_an_unpublished_chip_erase_maximum(self):
        for model in self.entries:
            facts = self.rows[model]["protocolFacts"]
            self.assertEqual(facts["byteProgramTypicalUs"], 8)
            self.assertEqual(facts["byteProgramMaxUs"], 150)
            self.assertEqual(facts["sectorEraseMaxMsExcludingPreprogram"], 8000)
            self.assertEqual(facts["chipProgramMaxMs"], 10000)
            self.assertIsNone(facts["chipEraseMaxMs"])
            self.assertEqual(facts["sectorEraseWindowUs"], 50)
            self.assertEqual(facts["eraseSuspendMaxUs"], 15)
            self.assertFalse(self.rows[model]["verification"]["executorProfileConfigured"])
            self.assertFalse(self.record["hardwareTestPerformed"])

    def test_source_differences_preserve_partial_status(self):
        for model, count in (("MBM29F004BC", 2), ("MBM29F004TC", 1)):
            row, entry = self.rows[model], self.entries[model]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(entry["remainingFields"], row["remainingFields"])
            self.assertTrue(row["remainingFields"])
            self.assertEqual(len(entry["sourceDifferences"]), count)
            self.assertTrue(all(not x["resolved"] for x in entry["sourceDifferences"]))
            self.assertFalse(row["verification"]["correctedPublicationObtained"])
            self.assertNotIn("autoselectCommand", row["protocolFacts"])
            self.assertFalse(row["protocolFacts"]["autoselectEntryCommandConfirmed"])
        difference = self.entries["MBM29F004BC"]["sourceDifferences"][1]
        self.assertEqual(difference["a13AsPrinted"], {"SA8": "0", "SA9": "1"})
        self.assertEqual(difference["addressRangesAsPrinted"],
                         {"SA8": "50000h-5FFFFh", "SA9": "60000h-6FFFFh"})

    def test_independent_publication_and_small_images_are_saved(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual([x["pageCount"] for x in self.record["documents"]], [54, 53])
        for document in self.record["documents"]:
            self.assertEqual(registry[document["path"]]["pageCount"], document["pageCount"])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                offset = 1 if document["pageCount"] == 54 else 0
                self.assertIn("DS05-20876-3E", pdf[offset].get_text())
                command = pdf[7 + offset].get_text()
                self.assertIn("Manufacture Code", command)
                self.assertIn("F0h", command)
                self.assertIn("90h", command)
        for item in self.record["images"]:
            path = ROOT / item["path"]
            self.assertTrue(path.is_file())
            self.assertEqual(path.stat().st_size, item["bytes"])
            self.assertLess(item["bytes"], 1024 * 1024)

    def test_independent_catalyst_and_amic_sources_keep_their_revision_scope(self):
        entries = {x["model"]: x for x in self.extra["entries"]}
        self.assertEqual(entries["CAT25C65"]["newDocument"]["version"], "Catalyst Doc. 1000 Rev. H, September 22, 2005")
        self.assertEqual(entries["CAT25C65"]["sourceDifferences"][0]["wrsrWritableBitsAsPrinted"], [2, 3, 7])
        for model in ("CAT25C65", "A25L40PT", "A25L40PU"):
            self.assertFalse(entries[model]["correctedPublicationObtained"])
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertTrue(self.rows[model]["remainingFields"])
            self.assertFalse(entries[model]["catalogFunctionalFieldsChanged"])
            self.assertTrue(entries[model]["catalogSourceMetadataUpdated"])
        for model in ("A25L40PT", "A25L40PU"):
            difference = entries[model]["sourceDifferences"][0]
            self.assertEqual(difference["table11"], {"writeStatusMaxMs": 15, "chipEraseMaxMs": 10000})
            self.assertEqual(difference["table13"], {"writeStatusMaxMs": 300, "chipEraseMaxMs": 12000})

    def test_unavailable_exact_sources_do_not_complete_entries(self):
        entries = {x["model"]: x for x in self.extra["entries"]}
        for model in ("M35080V6", "M35080VP"):
            self.assertEqual(self.rows[model]["status"], "pending")
            self.assertFalse(entries[model]["exactManufacturerManualObtained"])
            self.assertTrue(all(x["httpStatus"] == 567 for x in entries[model]["sourceAttempts"]))
        for model in ("MB85RS128T", "MB85RS256T", "MB85RS2ML"):
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertFalse(entries[model]["exactManufacturerManualObtained"])
            self.assertTrue(all("global.fujitsu" in x["finalUrl"] for x in entries[model]["sourceAttempts"]))
        research = load("datasheets/research-status.json")["parallelResearchObstacles"]
        for suffix in ("dec18zt", "dec18zv"):
            item = next(x for x in research if all(suffix in group for group in x["groups"]))
            self.assertEqual(len(item["groups"]), 3)
            self.assertFalse(item["researchResultsReceived"])
            self.assertIn("Unknown model gpt-6.1-sol", item["result"])


if __name__ == "__main__":
    unittest.main()
