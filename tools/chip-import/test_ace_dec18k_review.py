import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
EXPECTED = {
    "ACE25C512": ("A13110", 65536, 34, "VER 1.2", 50000000, 2000),
    "ACE25C200": ("A13112", 262144, 32, "VER 1.2", 66000000, 5000),
    "ACE25C400G": ("E04013", 524288, 38, "VER 1.4", 55000000, 10000),
    "ACE25C800G": ("E04014", 1048576, 36, "VER 1.4", 55000000, 20000),
    "ACE25C320G": ("E04016", 4194304, 37, "VER 1.4", 55000000, 40000),
}


class AceManuscriptChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding="utf-8"))

        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/ace-dec18k-review.json")
        cls.documents = load("datasheets/document-review.json")
        cls.research = load("datasheets/research-status.json")
        cls.search = load("datasheets/manufacturer-source-searches-dec18k.json")

    def test_identity_geometry_and_host_selection(self):
        for model, (identifier, capacity, _, _, read_hz, erase_ms) in EXPECTED.items():
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"], dict(selected=3300))
                self.assertEqual(chip["clockHz"], 468750)
                self.assertEqual(review["selectionSettings"],
                                 dict(clockHz=468750, supplyMv=3300, idMatch=chip["idMatch"]))
                self.assertTrue(review["verifiedValues"]["voltageMv.selected"]
                                ["insideDocumentedRange"])
                self.assertEqual(facts["readId"]["responseHex"], identifier)
                self.assertEqual(facts["read"]["maxClockHz"], read_hz)
                self.assertEqual(facts["operationMaxMs"]["chipErase"], erase_ms)
                self.assertEqual(facts["operatingSupplyMv"], dict(min=2700, max=3600))
                self.assertEqual(facts["read"]["addressBytes"], 3)
                self.assertEqual(facts["read"]["dummyBytes"], 0)
                self.assertEqual(facts["fastRead"]["dummyBytes"], 1)
                self.assertEqual(facts["pageProgram"]["wrapBoundaryBytes"], 256)
                self.assertNotIn("profile", chip)

    def test_read_only_status_and_member_specific_bits(self):
        for model in EXPECTED:
            status = self.chips[model]["statusRegisters"]
            self.assertEqual((status["source"], status["match"], status["model"]),
                             ("Datasheet", "model", model))
            self.assertEqual(status["protocol"], "datasheet-only")
            self.assertEqual(status["writeCommands"], [])
            for register in status["registers"]:
                self.assertEqual((register["readOnlyMask"], register["editableMask"],
                                  register["oneTimeMask"]), ("FF", "00", "00"))
        self.assertEqual(self.chips["ACE25C512"]["statusRegisters"]["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "", "SRP"])
        self.assertEqual(self.chips["ACE25C200"]["statusRegisters"]["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRP"])
        for model in ("ACE25C400G", "ACE25C800G", "ACE25C320G"):
            registers = self.chips[model]["statusRegisters"]["registers"]
            self.assertEqual([x["readCommand"] for x in registers], ["05", "35"])
            self.assertEqual(registers[1]["bits"],
                             ["SRP1", "QE", "", "LB1", "LB2", "LB3", "CMP", "SUS"])

    def test_small_capacity_security_and_document_differences(self):
        c512 = self.reviews["ACE25C512"]["protocolFacts"]
        c200 = self.reviews["ACE25C200"]["protocolFacts"]
        self.assertEqual(c512["security"]["mappedStartAddress"], 61440)
        self.assertFalse(c512["status"]["tbWritePermissionEstablished"])
        self.assertEqual(c512["uniqueId"], dict(opcode="4B", dummyBytes=4, responseBytes=8))
        self.assertNotIn("uniqueId", c200)
        self.assertFalse(c200["security"]["mappingEstablished"])
        self.assertEqual(c200["security"]["printedStartAddressHex"], "07F000")
        self.assertFalse(c200["protection"]["fullProtectionTableEstablished"])
        self.assertEqual(c200["protection"]["bp110PrintedAddressRange"], "000000h-02FFFFh")
        self.assertNotIn("blockErase32K", c200["operationMaxMs"])
        for facts in (c512, c200):
            self.assertFalse(facts["status"]["secondWriteByteMeaningEstablished"])
            self.assertEqual((facts["security"]["enterOpcode"],
                              facts["security"]["exitOpcode"],
                              facts["security"]["permanentLockOpcode"]), ("3A", "04", "01"))
            self.assertTrue(facts["security"]["lockWriteIgnoresInputData"])

    def test_g_series_security_write_frames_and_protection_are_unresolved(self):
        for model in ("ACE25C400G", "ACE25C800G", "ACE25C320G"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["status"]["oneByteWriteClears"], ["CMP", "QE", "SRP1"])
            self.assertFalse(facts["status"]["volatileEnableSetsWel"])
            self.assertFalse(facts["status"]["permanentLockOrderingScopeEstablished"])
            security = facts["security"]
            self.assertEqual((security["featureRegisterCount"], security["eraseProseRegisterCount"]),
                             (3, 4))
            self.assertEqual(security["listedBaseAddresses"], [256, 512, 768])
            self.assertEqual(security["lockDiagramBitsSr2"], [3, 4, 5])
            self.assertEqual(security["lockProseAbsoluteBit"], 10)
            for field in ("lockMappingEstablished", "registerCountEstablished",
                          "readWrapBoundaryEstablished", "eraseFrameEstablished"):
                self.assertFalse(security[field])
            self.assertFalse(facts["protection"]["fullProtectionTableEstablished"])
            self.assertFalse(facts["continuousReadExit"]["wholeDeviceReset"])
        for model in ("ACE25C400G", "ACE25C800G"):
            self.assertEqual(self.reviews[model]["protocolFacts"]["status"]
                             ["lowTemperatureWriteMaxMs"], 45)
        status = self.reviews["ACE25C320G"]["protocolFacts"]["status"]
        self.assertFalse(status["lowTemperatureWriteTimingEstablished"])
        self.assertNotIn("lowTemperatureWriteMaxMs", status)

    def test_document_registration_and_incomplete_review_states(self):
        self.assertEqual(len(self.record["entries"]), 5)
        self.assertFalse(self.record["hardwareTestPerformed"])
        for model, (_, _, pages, version, _, _) in EXPECTED.items():
            review = self.reviews[model]
            document, = review["documents"]
            self.assertEqual(review["status"], "fields-reviewed")
            self.assertTrue(review["remainingFields"])
            self.assertTrue(review["sourceDifferences"])
            self.assertEqual((document["pageCount"], document["version"]), (pages, version))
            self.assertIsNone(document["publicationDate"])
            self.assertEqual(document["publisher"], "ACE Technology Co., LTD.")
            self.assertEqual((ROOT / document["path"]).read_bytes()[:5], b"%PDF-")
            self.assertEqual([x for x in self.documents if x["path"] == document["path"]],
                             [dict(path=document["path"], pageCount=pages, role="cited")])
            for path in review["protocolFacts"]["visualReviewImages"]:
                self.assertTrue((ROOT / path).is_file())
                self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)
        for model in ("ACE25C100", "ACE25C160G", "ACE25A128G", "ACE25A128G_1.8V"):
            self.assertEqual(self.reviews[model]["status"], "pending")
            self.assertEqual(self.reviews[model]["documents"], [])

    def test_retrieval_and_parallel_service_obstacles(self):
        successful = [x["attempt"] for x in self.search["entries"]
                      if x["attempt"]["exactPdfObtained"]]
        self.assertEqual(len(successful), 5)
        self.assertTrue(all(x["appliedToCatalog"] for x in successful))
        obstacle, = [x for x in self.research["parallelResearchObstacles"]
                     if all("dec18k" in group for group in x["groups"])]
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertIn("HTTP 400", obstacle["result"])
        self.assertIn("retries", obstacle["result"])
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
