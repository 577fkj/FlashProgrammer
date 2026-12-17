"""Check the selected supply against both Winbond W29 publications."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class WinbondW29SupplyChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chip = next(c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]
            if c["model"] == "W29C512A/W29EE512")
        cls.review = next(c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]
            if c["model"] == "W29C512A/W29EE512")
        cls.record = json.loads((ROOT / "datasheets/winbond-w29-supply-review.json")
                                .read_text(encoding="utf-8"))

    def test_selected_supply_is_valid_for_each_model_and_condition(self):
        self.assertEqual(self.chip["voltageMv"]["selected"], 5000)
        self.assertEqual(self.chip["bus"], "PARALLEL")
        self.assertEqual(self.chip["clockHz"], 0)
        self.assertNotIn("profile", self.chip)
        facts = self.record["modelFacts"]
        self.assertEqual(facts["W29C512A"]["dcConditionSupplyMv"], dict(min=4750, max=5250))
        self.assertEqual(facts["W29EE512"]["dcConditionSupplyMv"], dict(min=4500, max=5500))
        for model in ("W29C512A", "W29EE512"):
            self.assertEqual(facts[model]["operatingModeSupplyMv"], dict(min=4500, max=5500))
            for condition in ("dcConditionSupplyMv", "operatingModeSupplyMv"):
                self.assertLessEqual(facts[model][condition]["min"], 5000)
                self.assertGreaterEqual(facts[model][condition]["max"], 5000)
        self.assertEqual(self.review["modelVariantFacts"], facts)
        self.assertEqual(self.review["verifiedValues"]["voltageMv.selected"]["value"], 5000)

    def test_individual_publications_and_review_pages(self):
        for document in self.record["documents"]:
            with self.subTest(model=document["model"]), fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 21)
                self.assertEqual(document["manufacturerPageCount"], 20)
                self.assertIn(document["model"], pdf[0].get_text())
                self.assertIn(document["version"], pdf[8].get_text())
                self.assertIn("Operating Characteristics", pdf[8].get_text())
                self.assertIn("TABLE OF OPERATING MODES", pdf[4].get_text())
        for image in self.record["images"]:
            path = ROOT / image["path"]
            self.assertTrue(path.is_file())
            self.assertLess(path.stat().st_size, 1024 * 1024)

    def test_remaining_research_and_parallel_execution_are_unchanged(self):
        self.assertEqual(self.review["status"], "fields-reviewed")
        self.assertEqual(len(self.review["remainingFields"]), 2)
        self.assertIn("clockHz host policy", self.review["remainingFields"])
        self.assertFalse(self.review["selectionSettings"]["programEraseExecutorConfigured"])
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
