"""Check the scope of the National Semiconductor candidate-publication review."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Nsc24C02LCandidateChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/nsc-24c02l-candidate-review.json")
                                .read_text(encoding="utf-8"))

    def test_distinct_manufacturer_publications_are_saved(self):
        documents = self.record["documents"]
        index = {d["path"]: d for d in json.loads(
            (ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))}
        self.assertEqual([d["id"] for d in documents], ["TL/D/11272", "TL/D/11738"])
        for document in documents:
            self.assertEqual(document["publisher"], "National Semiconductor")
            self.assertEqual(document["pages"], [1])
            self.assertEqual(index[document["path"]]["role"], "cited")
            self.assertEqual(index[document["path"]]["pages"], [1])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 12)
                self.assertEqual(pdf[0].get_text().strip(), "")
        for image in self.record["images"]:
            self.assertTrue(image["inspected"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1024 * 1024)

    def test_front_page_facts_belong_only_to_nm24c02l(self):
        for facts in self.record["referenceModelFacts"]:
            self.assertEqual(facts["physicalModel"], "NM24C02L")
            self.assertEqual(facts["capacityBytes"], 256)
            self.assertEqual(facts["physicalPageWriteBytes"], 16)
            self.assertEqual(facts["voltageOperatingRangeMv"], {"min": 2500, "max": 5500})
            self.assertEqual(facts["writeCycleTypicalMs"], 5)
            self.assertFalse(facts["writeCycleMaximumEstablished"])
            self.assertFalse(facts["catalogIdentityEstablished"])
            self.assertEqual(facts["pages"], [1])

    def test_catalog_labels_remain_pending_with_original_configuration(self):
        for model, page, supply in (("24C02L", 8, 5000), ("NSC24C02L", 0, 0)):
            chip, review = self.chips[model], self.reviews[model]
            self.assertEqual(chip["geometry"], {"capacityBytes": 256, "pageBytes": page})
            self.assertEqual(chip["voltageMv"]["selected"], supply)
            self.assertEqual(chip["clockHz"], 0)
            self.assertNotIn("profile", chip)
            self.assertNotIn("i2cRead", chip)
            self.assertEqual(review["status"], "pending")
            self.assertEqual(review["reviewedFields"], [])
            self.assertTrue(review["remainingFields"])
            self.assertFalse(review["verification"]["catalogFieldsApplied"])
            self.assertEqual(review["referenceModels"], ["NM24C02L"])
            self.assertEqual(review["referenceModelFacts"], self.record["referenceModelFacts"])
        self.assertEqual(self.record["status"], "pending")
        self.assertFalse(self.record["catalogFieldsApplied"])
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
