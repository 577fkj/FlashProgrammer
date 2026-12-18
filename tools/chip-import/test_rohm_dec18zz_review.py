import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = {"BR24C01", "BR24L01", "BR24L02", "BR24L04", "BR24L08", "BR24L16", "BR24L32", "BR24L64"}


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class RohmScopeReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/rohm-dec18zz-review.json")
        cls.entries = {x["model"]: x for x in cls.record["entries"]}

    def test_reference_publications_do_not_confirm_unsuffixed_parts(self):
        self.assertEqual(set(self.entries), MODELS)
        for model, entry in self.entries.items():
            self.assertFalse(entry["catalogIdentityEstablished"])
            self.assertFalse(entry["referenceFactsAppliedToCatalog"])
            self.assertEqual(self.rows[model]["status"], entry["status"])
            self.assertTrue(entry["remainingFields"])
            self.assertEqual(entry["selectionSettings"]["geometry"], self.chips[model]["geometry"])
            self.assertEqual(entry["selectionSettings"]["supplyMv"], self.chips[model]["voltageMv"]["selected"])
            self.assertEqual(self.chips[model]["clockHz"], 0)
            self.assertNotIn("i2cRead", self.chips[model])

    def test_each_w_variant_has_its_own_geometry_and_addressing(self):
        expected = {"BR24L01": ("BR24L01A-W", 128, 8, 7, 0, 3), "BR24L02": ("BR24L02-W", 256, 8, 8, 0, 3),
                    "BR24L04": ("BR24L04-W", 512, 16, 8, 1, 2), "BR24L08": ("BR24L08-W", 1024, 16, 8, 2, 1),
                    "BR24L16": ("BR24L16-W", 2048, 16, 8, 3, 0), "BR24L32": ("BR24L32-W", 4096, 32, 12, 0, 3),
                    "BR24L64": ("BR24L64-W", 8192, 32, 13, 0, 3)}
        for model, values in expected.items():
            facts = self.entries[model]["referenceWVariantFacts"]
            self.assertEqual((facts["model"], facts["capacityBytes"], facts["pageBytes"], facts["wordAddressBits"],
                              facts["bankAddressBits"], facts["pinAddressBits"]), values)
            self.assertEqual(facts["wordAddressBytes"], 2 if values[1] >= 4096 else 1)
            self.assertEqual(facts["organizationBits"], 8)
            self.assertEqual(facts["baseAddress7Bit"], 80)
            self.assertEqual(facts["writeCycleMaxMs"], 5)
            self.assertFalse(facts["appliedToCatalog"])

    def test_supply_and_write_protection_remain_scoped_to_w_variants(self):
        for model in MODELS - {"BR24C01"}:
            facts = self.entries[model]["referenceWVariantFacts"]
            self.assertEqual(facts["voltageMinMv"], 1700 if model in {"BR24L02", "BR24L16", "BR24L32"} else 1800)
            self.assertEqual(facts["voltageMaxMv"], 5500)
            self.assertEqual(facts["standardModeMaxHz"], 100000)
            self.assertEqual(facts["fastModeMaxHz"], 400000)
            self.assertEqual(facts["fastModeMinSupplyMv"], 2500)
            self.assertTrue(facts["wpHighProtectsAllAddresses"])
            self.assertTrue(facts["wpMustRemainLowDuringWriteCycle"])
        self.assertEqual(self.entries["BR24C01"]["replacementGuideScope"]["oldParts"], ["BR24C01AF-W", "BR24C02F-W", "BR24C04F-W"])

    def test_package_markings_do_not_replace_ordering_identity(self):
        markings = self.entries["BR24L01"]["referenceMarkingFacts"]
        self.assertEqual(markings["orderingFamily"], "BR24L01A-W")
        self.assertEqual(markings["marking"], "L01")
        self.assertEqual(markings["packages"], ["MSOP8", "TSSOP-B8J"])
        self.assertFalse(markings["establishesUnsuffixedCatalogOrdering"])

    def test_original_manufacturer_documents_are_saved_and_registered(self):
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(len(self.record["newDocuments"]), 3)
        for document in self.record["newDocuments"]:
            self.assertEqual(registry[document["path"]]["pageCount"], document["pageCount"])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), document["pageCount"])
                self.assertIn(document["versionMarker"], pdf[0].get_text())
                self.assertIn("ROHM", pdf[0].get_text())
        primary = self.record["newDocuments"][0]
        with fitz.open(ROOT / primary["path"]) as pdf:
            self.assertIn("BR24L01A-W", pdf[0].get_text())
            self.assertIn("tWR", pdf[2].get_text())
            self.assertIn("5ms at maximum", pdf[15].get_text())
            self.assertIn("During tWR", pdf[17].get_text())

    def test_same_model_parallel_research_obstacle_is_recorded(self):
        obstacles = load("datasheets/research-status.json")["parallelResearchObstacles"]
        row = next(x for x in obstacles if all("dec18zz" in group for group in x["groups"]))
        self.assertEqual(len(row["groups"]), 3)
        self.assertFalse(row["researchResultsReceived"])
        self.assertTrue(any(x.get("httpStatus") == 403 for x in self.record["sourceAttempts"]))
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
