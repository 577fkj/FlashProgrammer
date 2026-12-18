import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = {"N25Q256A13", "N25Q512A83", "MT25QL128AB", "MT25QL256A", "MT25QL512A", "MT25QL02GC"}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class MicronStatusReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/micron-dec18zw-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_six_status_definitions_are_read_only(self):
        self.assertEqual(set(self.entries), MODELS)
        for model in MODELS:
            chip = self.chips[model]
            status = chip["statusRegisters"]
            self.assertEqual(status["protocol"], "catalog-status-v1")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(len(status["registers"]), 1)
            register = status["registers"][0]
            self.assertEqual(register["readCommand"], "05")
            self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]),
                             ("FF", "00", "00"))
            self.assertEqual(register["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "BP3", "SRWD"])
            layout = self.rows[model]["verifiedValues"]["statusRegisters.layout"]
            self.assertEqual(layout["writeCommands"], [])
            self.assertEqual(layout["registers"][0]["editableMask"], "00")
            access = self.entries[model]["statusBitAccess"]
            self.assertEqual(access["manufacturerWritableBits"], [2, 3, 4, 5, 6, 7])
            self.assertEqual(access["manufacturerReadOnlyBits"], [0, 1])
            self.assertEqual(access["catalogEditableBits"], [])

    def test_flag_register_values_remain_model_specific(self):
        for model, entry in self.entries.items():
            flag = entry["flagStatusRegister"]
            self.assertEqual(flag["readCommand"], "70")
            self.assertEqual(flag["clearCommand"], "50")
            self.assertEqual(flag["readyMask"], "80")
            self.assertEqual(flag["readyValue"], "80")
            self.assertEqual(flag["suspendMask"], "44")
            self.assertFalse(flag["executorConfigured"])
            self.assertEqual(flag["bitsLowFirst"][2], "PROGRAM_SUSPEND")
            self.assertEqual(flag["bitsLowFirst"][6], "ERASE_SUSPEND")
            self.assertEqual(flag["bitsLowFirst"][7], "READY")
            self.assertEqual(flag["bitsLowFirst"][3], "VPP_ERROR" if model.startswith("N25") else "")
            self.assertEqual(flag["bitsLowFirst"][0], "" if model == "MT25QL128AB" else "ADDRESS_4BYTE")
            self.assertFalse(entry["statusWriteExecutionReview"]["canWriteStatus"])
            self.assertTrue(entry["statusWriteExecutionReview"]["stateTableRejectsWrsrDuringSuspend"])

    def test_host_supply_and_catalog_identity_are_preserved(self):
        for model, entry in self.entries.items():
            chip = self.chips[model]
            self.assertEqual(chip["voltageMv"]["selected"], 0)
            self.assertEqual(chip["clockHz"], 468750 if model == "MT25QL128AB" else 0)
            self.assertEqual(entry["selectionSettings"]["idMatch"], chip["idMatch"])
            self.assertEqual(entry["selectionSettings"]["geometry"], chip["geometry"])
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertEqual(entry["remainingFields"], self.rows[model]["remainingFields"])
            self.assertTrue(entry["remainingFields"])
            self.assertFalse(entry["hardwareTestPerformed"])

    def test_n25q_voltage_option_and_timing_are_sourced(self):
        for model in ("N25Q256A13", "N25Q512A83"):
            self.assertEqual(self.entries[model]["orderingVoltageCode"],
                             {"code": "3", "minMv": 2700, "maxMv": 3600})
        timing = self.entries["N25Q256A13"]["timingLimitsRevU"]
        self.assertEqual(timing, {"maxRead03Hz": 54000000, "maxOtherStrHz": 108000000,
                                 "writeStatusMaxMs": 8, "writeNvConfigurationMaxMs": 3000,
                                 "pageProgramMaxMs": 5, "subsector4KiBEraseMaxMs": 800,
                                 "sector64KiBEraseMaxMs": 3000, "chipEraseMaxMs": 480000})

    def test_two_gigabit_revision_scope_is_explicit(self):
        entry = self.entries["MT25QL02GC"]
        self.assertEqual(entry["referenceModels"], ["MT25QL02GCBA", "MT25QL02GCBB"])
        self.assertEqual(entry["bbRevisionFacts"]["dieCount"], 4)
        self.assertEqual(entry["bbRevisionFacts"]["dieCapacityBytes"], 67108864)
        self.assertEqual(entry["bbRevisionFacts"]["capacityBytes"], 268435456)
        self.assertEqual(entry["bbRevisionFacts"]["id"], "20BA22")
        self.assertFalse(entry["bbRevisionFacts"]["establishesBaTiming"])
        difference = entry["sourceDifferences"][0]
        self.assertFalse(difference["resolvedForBaRevision"])
        self.assertEqual(difference["olderFeatureOptions"], {"densityMb": 1024, "stack": "A", "dieCount": 1})

    def test_retrieved_original_manufacturer_publications_are_registered(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(len(self.record["newDocuments"]), 3)
        for document in self.record["newDocuments"]:
            self.assertEqual(registry[document["path"]]["pageCount"], document["pageCount"])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn("Micron", pdf[0].get_text())
                self.assertIn(document["versionMarker"], pdf[0].get_text())
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_same_model_parallel_research_obstacle_and_source_results_are_recorded(self):
        attempts = self.record["sourceAttempts"]
        self.assertTrue(any(x.get("httpStatus") == 403 for x in attempts))
        self.assertTrue(any(x.get("httpStatus") == 200 and not x.get("pdfRetrieved") for x in attempts))
        research = load("datasheets/research-status.json")["parallelResearchObstacles"]
        attempt = next(x for x in research if all("dec18zw" in group for group in x["groups"]))
        self.assertFalse(attempt["researchResultsReceived"])
        self.assertEqual(len(attempt["groups"]), 3)


if __name__ == "__main__":
    unittest.main()
