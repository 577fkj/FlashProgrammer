"""Check the separate National NM93C86 and NM93C86A reference scopes."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class Nsc93C86CandidateChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.record = json.loads((ROOT / "datasheets/nsc-93c86-candidate-review.json")
                                .read_text(encoding="utf-8"))

    def test_distinct_publication_dates_and_original_models(self):
        documents = self.record["documents"]
        self.assertEqual([d["publicationDate"] for d in documents], ["1995-09", "1996-08"])
        self.assertEqual([d["pageCount"] for d in documents], [12, 12])
        for document in documents:
            self.assertEqual(document["publisher"], "National Semiconductor")
            self.assertEqual(document["pages"], [1, 2, 6])
            with fitz.open(ROOT / document["path"]) as pdf:
                self.assertEqual(len(pdf), 12)
                self.assertIn("TL/D/11254", pdf[0].get_text())
                self.assertIn("2048 8-bit", pdf[0].get_text())
        with fitz.open(ROOT / documents[0]["path"]) as pdf:
            self.assertIn("NM93C86N", pdf[1].get_text())
            self.assertIn("NM93C86AN", pdf[1].get_text())
        with fitz.open(ROOT / documents[1]["path"]) as pdf:
            self.assertNotIn("NM93C86N", pdf[1].get_text())
            self.assertIn("NM93C86AN", pdf[1].get_text())

    def test_x8_organization_belongs_to_the_a_suffixed_part(self):
        facts = self.record["referenceModelFacts"]
        self.assertEqual(facts[0]["physicalModel"], "NM93C86")
        self.assertEqual(facts[0]["organizationBits"], 16)
        self.assertEqual(facts[0]["organizationWords"], 1024)
        self.assertEqual(facts[0]["addressBits"], 10)
        self.assertFalse(facts[0]["organizationSelectable"])
        for a_part in facts[1:]:
            self.assertEqual(a_part["physicalModel"], "NM93C86A")
            self.assertEqual(a_part["orgPin"], 6)
            self.assertEqual(a_part["organizationBitsByOrg"], {"VCC or floating": 16, "GND": 8})
            self.assertEqual(a_part["addressBitsByOrganization"], {"16": 10, "8": 11})

    def test_pending_catalog_identity_and_execution_settings_are_retained(self):
        chip, review = self.chips["NM93C86@8"], self.reviews["NM93C86@8"]
        self.assertEqual(review["status"], "pending")
        self.assertFalse(review.get("verifiedValues"))
        self.assertEqual(chip["manufacturer"], "NCS")
        self.assertEqual(chip["geometry"], {"capacityBytes": 2048, "pageBytes": 16})
        self.assertNotIn("source", chip)
        self.assertFalse(review["identityResearch"]["catalogOrganizationEstablished"])
        self.assertFalse(review["identityResearch"]["aSuffixOrganizationTransferred"])
        self.assertFalse(review["identityResearch"]["appliedToCatalog"])
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
