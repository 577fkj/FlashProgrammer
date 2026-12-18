import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/fudan-w-dec18zzo-review.json"
CASES = {
    "FM25W01": ("0.2", "2018-08", 69, "A12811", 131072, [2, 2], 4000),
    "FM25W02": ("0.2", "2018-08", 70, "A12812", 262144, [2, 2], 10000),
    "FM25W04": ("1.3", "2023-09", 72, "A12813", 524288, [5, 3], 15000),
    "FM25W16": ("1.3", "2019-10", 73, "A12815", 2097152, [3, 3], 50000),
    "FM25W32": ("1.2", "2019-10", 73, "A12816", 4194304, [3, 3], 100000),
    "FM25W128": ("1.5", "2023-09", 80, "A12818", 16777216, [5, 3], 500000),
}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class FudanWideSeriesReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entries = {x["model"]: x for x in cls.record["entries"]}
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_exact_model_manual_versions_and_pages(self):
        self.assertEqual(set(self.entries), set(CASES))
        self.assertEqual(self.record["newManufacturerDocumentsSaved"], 6)
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        for model, (version, date, pages, *_rest) in CASES.items():
            with self.subTest(model=model):
                doc = self.entries[model]["document"]
                self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]),
                                 (f"Ver. {version}", date, pages))
                self.assertEqual(doc["url"], f"https://eng.fmsh.com/nvm/{model}_ds_eng.pdf")
                self.assertEqual(registry[doc["path"]]["pageCount"], pages)
                with fitz.open(ROOT / doc["path"]) as pdf:
                    self.assertEqual(len(pdf), pages)
                    self.assertIn(model, pdf[0].get_text())
                for references in doc["pages"].values():
                    self.assertTrue(all(1 <= page <= pages for page in references))

    def test_identity_geometry_and_supply_per_model(self):
        for model, (_version, _date, _pages, identification, capacity, *_rest) in CASES.items():
            with self.subTest(model=model):
                chip, entry = self.chips[model], self.entries[model]
                self.assertEqual(chip["manufacturer"], "Fudan")
                self.assertEqual(chip["idMatch"], [dict(value=identification, mask="FFFFFF")])
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["voltageMv"], dict(selected=0))
                self.assertEqual(chip["clockHz"], 468750)
                self.assertEqual(entry["identity"]["jedecId"], identification)
                self.assertEqual(entry["identity"]["voltageRangeMv"], dict(min=1650, max=3600))
                self.assertEqual((entry["identity"]["readIdAddressBytes"], entry["identity"]["readIdDummyBytes"],
                                  entry["identity"]["readIdResponseBytes"]), (0, 0, 3))
                self.assertFalse(entry["selectedSettings"]["voltageSelectionVerified"])

    def test_read_only_status_registers_per_model(self):
        for model in CASES:
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                commands = ["05", "35", "15"] if model == "FM25W128" else ["05", "35"]
                self.assertEqual((status["source"], status["model"], status["match"], status["protocol"]),
                                 ("Datasheet", model, "model", "catalog-status-v1"))
                self.assertEqual([x["readCommand"] for x in status["registers"]], commands)
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                                    == ("FF", "00", "00") for r in status["registers"]))
                self.assertEqual(status["registers"][0]["bits"],
                                 ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])

    def test_small_member_status_definitions(self):
        for model in ["FM25W01", "FM25W02", "FM25W04"]:
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["statusRegisters"]["registers"][1]["bits"],
                                 ["SRP1", "QE", "LB", "DRV0", "DRV1", "ERR", "CMP", "RFU"])

    def test_16_and_32_member_ambiguous_indices(self):
        for model in ["FM25W16", "FM25W32"]:
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["statusRegisters"]["registers"][1]["bits"],
                                 ["SRP1", "QE", "LB", "DRV0", "S12", "ERR", "S14", "RFU"])
                difference = next(x for x in self.entries[model]["sourceDifferences"] if x["field"] == "CMP bit index")
                self.assertEqual((difference["figureIndex"], difference["section10_6Index"]), (14, 12))
                self.assertFalse(difference["resolved"])

    def test_128_member_third_register_and_qe_options(self):
        entry = self.entries["FM25W128"]
        registers = self.chips["FM25W128"]["statusRegisters"]["registers"]
        self.assertEqual(registers[1]["bits"], ["SRP1", "QE", "LB", "WPS", "DRV0", "DRV1", "CMP", "HOLD/RST"])
        self.assertEqual(registers[2]["bits"], ["RFU", "RFU", "RFU", "ERR", "RFU", "RFU", "RFU", "SUS"])
        self.assertEqual((entry["manufacturerStatusDefinition"]["errIndex"], entry["manufacturerStatusDefinition"]["susIndex"]), (19, 23))
        self.assertEqual(entry["orderingFacts"]["qeFactoryOptions"], dict(Q0=0, Q1=1))
        self.assertFalse(entry["orderingFacts"]["catalogOptionSelected"])
        self.assertTrue(entry["protectionFacts"]["secMustBeZero"])

    def test_member_specific_maximum_operation_times(self):
        for model, (*_rest, page_program, chip_erase) in CASES.items():
            with self.subTest(model=model):
                timing = self.entries[model]["timingByVoltage"]
                self.assertEqual(timing["pageProgramMaxMsLowHigh"], page_program)
                self.assertEqual(timing["chipEraseMaxMs"], chip_erase)
                self.assertEqual(timing["readStatusIdMaxHzLowHigh"], [33000000, 50000000])
                self.assertEqual(timing["fastReadMaxHzLowHigh"],
                                 [50000000 if model == "FM25W128" else 75000000, 100000000])
                self.assertEqual((timing["writeStatusMaxMs"], timing["sector4KiBEraseMaxMs"],
                                  timing["block32KiBEraseMaxMs"], timing["block64KiBEraseMaxMs"]), (15, 300, 1500, 2000))
                self.assertEqual(self.rows[model]["verifiedValues"]["maxClockHz"], 100000000)

    def test_status_write_semantics_and_power_up(self):
        for model in CASES:
            with self.subTest(model=model):
                entry = self.entries[model]
                effect = "unaffected" if model == "FM25W128" else "clears DRV1/DRV0/CMP/QE"
                self.assertEqual(entry["statusWriteDescription"]["oneByte01EffectOnSr2"], effect)
                self.assertEqual(entry["statusWriteDescription"]["dataBytesAcceptedFor01"], [1, 2])
                self.assertEqual(entry["powerUp"]["vccMinToCsLowMinUs"], 10)
                self.assertEqual(entry["powerUp"]["writeInstructionDelayMs"], dict(min=1, max=10))
                self.assertEqual(entry["powerUp"]["writeInhibitThresholdMv"], dict(min=1000, max=1400))

    def test_review_records_preserve_remaining_fields(self):
        for model in CASES:
            with self.subTest(model=model):
                row, entry = self.rows[model], self.entries[model]
                self.assertEqual(row["status"], "fields-reviewed")
                self.assertEqual(row["remainingFields"], entry["remainingFields"])
                self.assertTrue(row["remainingFields"])
                self.assertEqual(row["protocolFacts"]["record"], RECORD)
                self.assertIn(RECORD, row["sourceSearchRecords"])
                self.assertFalse(entry["statusWritesConfigured"])
                self.assertFalse(entry["programEraseExecutorConfigured"])
                self.assertFalse(entry["hardwareTestPerformed"])
                self.assertNotIn("profile", self.chips[model])

    def test_visual_artifacts_are_small(self):
        images = [path for entry in self.entries.values() for path in entry["manufacturerStatusDefinition"]["visualReviewImages"]]
        self.assertEqual(len(images), 3)
        for path in images:
            with self.subTest(path=path):
                self.assertGreater((ROOT / path).stat().st_size, 0)
                self.assertLess((ROOT / path).stat().st_size, 1048576)


if __name__ == "__main__":
    unittest.main()
