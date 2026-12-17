import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
MODELS = ("ACE93C56@8", "ACE93C56@16", "ACE93C66@8", "ACE93C66@16")


class AceMicrowireManuscriptChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding="utf-8"))

        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/ace-microwire-dec18l-review.json")
        cls.documents = load("datasheets/document-review.json")
        cls.search = load("datasheets/manufacturer-source-searches-dec18l.json")
        cls.research = load("datasheets/research-status.json")

    def test_exact_model_geometry_and_organization(self):
        for model in MODELS:
            with self.subTest(model=model):
                bits = int(model.split("@")[1])
                capacity = 256 if "C56" in model else 512
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["geometry"],
                                 dict(capacityBytes=capacity, pageBytes=bits // 8))
                self.assertEqual(facts["wordCount"], capacity // (bits // 8))
                self.assertEqual(facts["minimumWordWriteBytes"], bits // 8)
                self.assertIsNone(facts["physicalPageBytes"])
                self.assertEqual(facts["addressBits"], 9 if bits == 8 else 8)
                self.assertEqual(facts["significantAddressBits"],
                                 facts["addressBits"] - (1 if "C56" in model else 0))
                self.assertEqual(facts["addressPrefixBits"], "0" if "C56" in model else "")
                self.assertEqual(facts["selectedOrganizationPin"], "GND" if bits == 8 else "VCC")
                self.assertEqual(chip["voltageMv"], dict(selected=5000))
                self.assertEqual(review["selectionSettings"], dict(clockHz=0, supplyMv=5000, idMatch=[]))
                self.assertNotIn("profile", chip)

    def test_read_write_ready_busy_and_voltage_dependent_timing(self):
        for model in MODELS:
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual((facts["readOpcodeBits"], facts["writeOpcodeBits"],
                              facts["eraseOpcodeBits"]), ("10", "01", "11"))
            self.assertEqual((facts["csActiveLevel"], facts["startBit"], facts["readDummyBits"]),
                             (1, 1, 1))
            self.assertTrue(facts["sequentialReadSupported"])
            self.assertFalse(facts["sequentialReadDummyBetweenWords"])
            self.assertTrue(facts["powerUpWritesDisabled"])
            self.assertTrue(facts["enablePersistsUntilDisableOrPowerRemoval"])
            self.assertEqual(facts["maxWriteCycleMs"], 5)
            self.assertEqual(facts["operatingSupplyMv"], dict(min=1800, max=5500))
            self.assertEqual(facts["bulkWriteSupplyMv"], dict(min=4500, max=5500))
            self.assertEqual([x["maxClockHz"] for x in facts["clockLimitsBySupply"]],
                             [250000, 1000000, 2000000])
            self.assertEqual(facts["readyBusy"]["minimumCsLowNsAt5000Mv"], 250)
            self.assertTrue(facts["readyBusy"]["unavailableIfCsRisesAfterWriteCycle"])

    def test_x16_review_is_complete_and_x8_ewen_remains_unresolved(self):
        for base in ("ACE93C56", "ACE93C66"):
            complete, partial = self.reviews[base + "@16"], self.reviews[base + "@8"]
            self.assertEqual(complete["status"], "reviewed")
            self.assertEqual(complete["remainingFields"], [])
            self.assertTrue(complete["protocolFacts"]["writeEnableClocksEstablished"])
            self.assertEqual(complete["protocolFacts"]["writeEnableClocks"], 11)
            self.assertEqual(complete["protocolFacts"]["writeDisableClocks"], 11)
            self.assertEqual(partial["status"], "fields-reviewed")
            self.assertTrue(partial["remainingFields"])
            self.assertFalse(partial["protocolFacts"]["writeEnableClocksEstablished"])
            self.assertNotIn("writeEnableClocks", partial["protocolFacts"])
            difference, = partial["sourceDifferences"]
            self.assertEqual(difference["tableEwenAddressField"], "11XXXXXX")
            self.assertEqual(difference["tableEwdsAddressField"], "00XXXXXXX")
            self.assertFalse(complete["verifiedScope"]["candidateASuffixEquivalenceAsserted"])

    def test_manuscript_and_small_image_registration(self):
        self.assertEqual(len(self.record["entries"]), 4)
        self.assertFalse(self.record["hardwareTestPerformed"])
        for model in MODELS:
            document = self.reviews[model]["documents"][0]
            self.assertEqual((document["version"], document["pageCount"]), ("VER 1.5", 14))
            self.assertEqual(document["model"], model.split("@")[0])
            self.assertIsNone(document["publicationDate"])
            self.assertEqual((ROOT / document["path"]).read_bytes()[:5], b"%PDF-")
            self.assertEqual([x for x in self.documents if x["path"] == document["path"]],
                             [dict(path=document["path"], pageCount=14, role="cited")])
            for path in self.reviews[model]["protocolFacts"]["visualReviewImages"]:
                self.assertTrue((ROOT / path).is_file())
                self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_unavailable_exact_publications_remain_pending(self):
        for model in ("ACE25C100", "ACE25C160G", "ACE25A128G", "ACE25A128G_1.8V",
                      "MR25H128", "24AA1024", "24FC1024", "24LC1024"):
            self.assertEqual(self.reviews[model]["status"], "pending")
        successful = [x["attempt"] for x in self.search["entries"]
                      if x["attempt"]["exactPdfObtained"]]
        self.assertEqual(len(successful), 1)
        self.assertEqual(successful[0]["publicationVersion"], "VER 1.5")
        self.assertTrue(successful[0]["appliedToCatalog"])
        obstacle, = [x for x in self.research["parallelResearchObstacles"]
                     if all("dec18l" in group for group in x["groups"])]
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertIn("HTTP 400", obstacle["result"])
        self.assertIn("retries", obstacle["result"])
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
