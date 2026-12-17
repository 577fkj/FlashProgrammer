"""Check ISSI C-suffix identity and revision-specific source scope."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class IssiCIdentityChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_020c_and_040c_identification_and_unresolved_parameters(self):
        for model, response in (("IS25LQ020C", "9D1142"), ("IS25LQ040C", "9D1243")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                document = record["documents"][0]
                self.assertEqual((document["model"], document["version"],
                                  document["publicationDate"], document["pageCount"]),
                                 (model, "Rev. A", "2012-11-13", 54))
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 3)
                self.assertFalse(record["protocolFacts"]["baseSeriesApplicabilityEstablished"])
                transaction = record["verifiedValues"]["readIdentification"]
                self.assertEqual((transaction["opcode"], transaction["addressBytes"],
                                  transaction["dummyBytes"], transaction["responseBytes"],
                                  transaction["responseHex"]),
                                 ("9F", 0, 0, 3, response))
                self.assertTrue(transaction["catalogResponseMatches"])
                self.assertEqual(chip["idMatch"], [dict(value=response, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("geometry.capacityBytes", record["reviewedFields"])
                self.assertTrue(any(s["location"] == document["url"]
                                    for s in chip["source"] if s["kind"] == "datasheet"))

    def test_080c_identification_does_not_replace_ambiguous_catalog_id(self):
        chip, record = self.chips["IS25LQ080C"], self.reviews["IS25LQ080C"]
        self.assertEqual(record["status"], "fields-reviewed")
        table = record["verifiedValues"]["productIdentificationTable"]
        self.assertEqual((table["model"], table["manufacturerId1"], table["manufacturerId2"],
                          table["deviceId1"], table["deviceId2"]),
                         ("IS25LQ080C", "9D", "7F", "13", "44"))
        read = record["protocolFacts"]["jedecRead"]
        self.assertEqual(read["responseHex"], "7F9D44")
        self.assertEqual(read["catalogResponseHex"], "9D1344")
        self.assertFalse(read["exactCSuffixTransactionAgreementResolved"])
        self.assertFalse(record["differences"][0]["appliedToCatalog"])
        self.assertEqual(chip["idMatch"], [dict(value="9D1344", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 0)
        self.assertNotIn("profile", chip)
        self.assertEqual(len(record["remainingFields"]), 4)

    def test_identity_pages_and_image_sizes(self):
        for model in ("IS25LQ020C", "IS25LQ040C", "IS25LQ080C"):
            record = self.reviews[model]
            self.assertEqual(record["documents"][0]["pages"]["productIdentification"], [12])
            self.assertEqual(record["documents"][0]["pages"]["readIdentification"], [11, 12, 13])
            for path in record["protocolFacts"]["visualReviewImages"]:
                self.assertTrue((ROOT / path).is_file())
                self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_016c_remains_pending_without_exact_suffix_publication(self):
        record = self.reviews["IS25LQ016C"]
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record.get("verifiedValues"))
        attempts = [x for x in record["sourceAttempts"] if x.get("version") == "Rev. D"]
        self.assertEqual(len(attempts), 1)
        self.assertEqual(attempts[0]["publicationDate"], "2015-04-21")
        self.assertFalse(attempts[0]["appliedToCatalog"])


if __name__ == "__main__":
    unittest.main()
