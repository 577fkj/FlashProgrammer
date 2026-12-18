import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = {"N25Q032A", "N25Q064A", "N25Q00AA13G", "N25Q0128A", "N25Q0U64A", "N25Q0U128A",
          "N25Q00A..3G", "N25Q032..1E", "N25Q032..3E", "N25Q064..1E", "N25Q064..3E",
          "N25Q128..1E", "N25Q128..3E", "N25Q256..1E", "N25Q256..3E", "N25Q512..1G", "N25Q512..3G"}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class N25QTimingReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/n25q-timing-dec18zza-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_standard_timing_values_have_voltage_specific_sources(self):
        self.assertEqual(set(self.entries), MODELS)
        for model, entry in self.entries.items():
            limits = entry["standardTimingLimits"]
            self.assertEqual({key: limits[key] for key in ("maxRead03Hz", "maxOtherStrHz", "writeStatusMaxMs",
                              "writeNvConfigurationMaxMs", "pageProgram256BytesMaxMs", "subsector4KiBEraseMaxMs", "sector64KiBEraseMaxMs")},
                             {"maxRead03Hz": 54000000, "maxOtherStrHz": 108000000, "writeStatusMaxMs": 8,
                              "writeNvConfigurationMaxMs": 3000, "pageProgram256BytesMaxMs": 5,
                              "subsector4KiBEraseMaxMs": 800, "sector64KiBEraseMaxMs": 3000})
            self.assertEqual(self.rows[model]["verifiedValues"]["standardTimingLimits"]["value"], limits)
            self.assertFalse(entry["timingValuesAppliedToExecutor"])
            with fitz.open(ROOT / entry["document"]) as pdf:
                text = "\n".join(pdf[n - 1].get_text() for n in entry["pages"])
                for symbol in ("fR", "fC", "tW", "tWNVCR", "tPP", "tSSE", "tSE", "tBE"):
                    self.assertIn(symbol, text)

    def test_full_chip_and_single_die_erase_times_are_distinct(self):
        for model, entry in self.entries.items():
            limits = entry["standardTimingLimits"]
            if model in {"N25Q00AA13G", "N25Q00A..3G"}:
                self.assertEqual(limits["dieEraseMaxMs"], 480000)
                self.assertNotIn("chipEraseMaxMs", limits)
                self.assertNotIn("conditionalBulkEraseMaxMs", limits)
            elif model.startswith("N25Q512"):
                self.assertEqual(limits["dieEraseMaxMs"], 480000)
                self.assertEqual(limits["conditionalBulkEraseMaxMs"], 480000)
                self.assertNotIn("chipEraseMaxMs", limits)
                self.assertTrue(entry["bulkEraseScope"]["requiresAdditionalResetPin"])
                self.assertFalse(entry["bulkEraseScope"]["completeOrderingNumberSelected"])
                if model == "N25Q512..3G":
                    self.assertEqual(entry["bulkEraseScope"]["allowedOrderingParts"],
                                     ["N25Q512A83GSF40x", "N25Q512A83G1240x", "N25Q512A83GSFA0F"])
            else:
                expected = 60000 if model.startswith("N25Q032") else 120000 if "64" in model else 480000 if "256" in model else 250000 if model == "N25Q128..3E" else 240000
                self.assertEqual(limits["chipEraseMaxMs"], expected)

    def test_enhanced_timing_requires_exact_ordering_and_manufacturing_week(self):
        enhanced = self.entries["N25Q128..3E"]["enhancedTimingLimits"]
        self.assertEqual(enhanced["value"], {"pageProgram256BytesMaxMs": 0.4, "subsector4KiBEraseMaxMs": 200,
                                          "sector64KiBEraseMaxMs": 1000, "chipEraseMaxMs": 250000})
        self.assertEqual(enhanced["orderingPattern"], "N25Q128A13Exx4xx")
        self.assertEqual((enhanced["manufacturingYear"], enhanced["minimumManufacturingWeek"]), (2014, 36))
        self.assertFalse(enhanced["appliedToCatalog"])
        self.assertEqual(self.entries["N25Q128..3E"]["standardTimingLimits"]["pageProgram256BytesMaxMs"], 5)

    def test_catalog_read_only_permissions_and_selection_settings_are_preserved(self):
        for model, entry in self.entries.items():
            chip = self.chips[model]
            self.assertEqual(entry["selectionSettings"]["clockHz"], chip["clockHz"])
            self.assertEqual(entry["selectionSettings"]["supplyMv"], chip["voltageMv"]["selected"])
            self.assertEqual(entry["selectionSettings"]["idMatch"], chip["idMatch"])
            self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
            self.assertEqual(chip["statusRegisters"]["registers"][0]["editableMask"], "00")
            self.assertEqual(self.rows[model]["status"], "fields-reviewed")
            self.assertTrue(self.rows[model]["remainingFields"])
            self.assertFalse(entry["hardwareTestPerformed"])
        self.assertNotIn("N25Q016", self.entries)
        self.assertNotIn("N25Q00A..1G", self.entries)

    def test_same_model_research_obstacle_is_recorded(self):
        obstacles = load("datasheets/research-status.json")["parallelResearchObstacles"]
        row = next(x for x in obstacles if all("dec18zza" in group for group in x["groups"]))
        self.assertEqual(len(row["groups"]), 3)
        self.assertFalse(row["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
