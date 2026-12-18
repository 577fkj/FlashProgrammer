import json
from pathlib import Path
import re
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/esmt-2be-dec18zzg-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class EsmtPackagePublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load(RECORD)
        cls.entry, = cls.record["entries"]
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "F50L2G41XA")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["model"] == "F50L2G41XA")

    def test_2be_original_revision_and_ordering_code(self):
        doc = self.entry["document"]
        self.assertEqual((doc["version"], doc["publicationDate"], doc["pageCount"]),
                         ("Revision 1.1", "2026-09-10", 51))
        self.assertEqual(self.entry["ordering"]["productId"], "F50L2G41XA-104RAG2BE")
        self.assertEqual(self.entry["ordering"]["package"], "8-contact LGA, 8x6mm")
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 51)
            self.assertIn("F50L2G41XA (2BE)", pdf[0].get_text())
            self.assertIn("F50L2G41XA-104RAG2BE", pdf[0].get_text())
            self.assertIn("2026.09.10", pdf[49].get_text())
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[doc["path"]]["pageCount"], 51)

    def test_shared_identity_does_not_select_a_physical_package(self):
        facts = self.entry["familyFacts"]
        self.assertEqual(facts["jedecId"], "2C24")
        self.assertEqual((facts["readIdDummyBytes"], facts["readIdDummyHex"], facts["readIdResponseBytes"]), (1, "00", 2))
        self.assertNotIn("readIdAddressBytes", facts)
        image = self.entry["visualChecks"][0]
        self.assertEqual(image["pdfPage"], 20)
        self.assertLess((ROOT / image["path"]).stat().st_size, 1048576)
        self.assertEqual((facts["capacityBytes"], facts["mainPageBytes"], facts["sparePageBytes"]),
                         (268435456, 2048, 128))
        self.assertEqual(self.chip["idMatch"], [{"value": "2C24", "mask": "FFFF"}])
        self.assertEqual(self.chip["geometry"], {"capacityBytes": 268435456, "pageBytes": 2048})
        self.assertFalse(self.entry["physicalOrderingNumberSelected"])
        self.assertFalse(self.entry["catalogSpecificationFieldsChanged"])
        self.assertEqual(self.chip["voltageMv"]["selected"], 0)
        self.assertEqual(self.chip["clockHz"], 0)

    def test_feature_and_ecc_fields_are_documented_by_variant(self):
        features = self.entry["featureRegisters"]
        self.assertEqual(features["A0"]["bitsLowFirst"],
                         ["", "WP#/HOLD# Disable", "TB", "BP0", "BP1", "BP2", "BP3", "BRWD"])
        self.assertEqual(features["B0"]["bitsLowFirst"], ["", "CFG0", "", "", "ECC_EN", "LOT_EN", "CFG1", "CFG2"])
        self.assertEqual(features["C0"]["bitsLowFirst"], ["OIP", "WEL", "E_Fail", "P_Fail", "ECCS0", "ECCS1", "ECCS2", "CRBSY"])
        self.assertEqual(features["C0"]["setFeaturesWritableMask"], "00")
        self.assertEqual((self.entry["ecc"]["strengthBits"], self.entry["ecc"]["enableMask"]), (8, "10"))
        self.assertTrue(self.entry["ecc"]["enabledAtPowerUp"])
        self.assertEqual(self.entry["ecc"]["statusCodes"]["101"], "7-8 bits corrected; refresh required")
        self.assertNotIn("profile", self.chip)

    def test_vwi_unit_is_retained_without_a_voltage_assignment(self):
        vwi = self.entry["writeInhibitVoltageReview"]
        self.assertEqual(vwi["literalMaximum"], 2.5)
        self.assertEqual(vwi["literalUnit"], "us")
        self.assertIsNone(vwi["verifiedVoltageMv"])
        self.assertFalse(vwi["resolved"])
        self.assertEqual(vwi["2bePages"], [41, 46])
        self.assertEqual(vwi["2bPages"], [42, 47])
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            text = re.sub(r"\s+", " ", pdf[45].get_text())
            self.assertIn("Write inhibit voltage VWI - 2.5 us", text)
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(self.row["remainingFields"], self.entry["remainingFields"])
        self.assertTrue(self.row["remainingFields"])
        self.assertFalse(self.entry["resolvesAllRemainingFields"])

    def test_sources_and_failed_parallel_research_are_registered(self):
        doc = self.entry["document"]
        self.assertIn(doc["url"], [x["location"] for x in self.chip["source"] if x["kind"] == "datasheet"])
        self.assertIn(RECORD, self.row["sourceSearchRecords"])
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzg" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertFalse(self.record["hardwareTestPerformed"])


if __name__ == "__main__":
    unittest.main()
