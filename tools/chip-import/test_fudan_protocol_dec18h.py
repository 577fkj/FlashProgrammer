import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
MODELS = ("FM25F005", "FM25F01", "FM25F02", "FM25Q08")


class FudanProtocolChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding="utf-8"))

        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.reviews = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/fudan-protocol-dec18h-review.json")
        cls.search = load("datasheets/manufacturer-source-searches-dec18h.json")
        cls.research = load("datasheets/research-status.json")

    def test_model_identity_and_host_settings(self):
        expected = {
            "FM25F005": ("A13110", 65536, 2300, 50000000),
            "FM25F01": ("A13111", 131072, 2300, 50000000),
            "FM25F02": ("A13112", 262144, 2700, 66000000),
            "FM25Q08": ("A14014", 1048576, 2700, 50000000),
        }
        for model, (identifier, capacity, minimum, read_hz) in expected.items():
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["manufacturer"], "Fudan")
                self.assertEqual(chip["geometry"],
                                 dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"],
                                 [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(facts["readId"],
                                 dict(opcode="9F", addressBytes=0, dummyBytes=0,
                                      responseBytes=3, responseHex=identifier))
                self.assertEqual(facts["operatingSupplyMv"],
                                 dict(min=minimum, max=3600))
                self.assertEqual(facts["read"]["maxClockHz"], read_hz)
                self.assertEqual(chip["voltageMv"], dict(selected=3300))
                self.assertEqual(review["verifiedValues"]["voltageMv.selected"]["value"],
                                 3300)
                self.assertTrue(review["verifiedValues"]["voltageMv.selected"]
                                ["insideDocumentedRange"])
                self.assertEqual(chip["clockHz"], 468750)
                self.assertEqual(review["selectionSettings"],
                                 dict(clockHz=468750, supplyMv=3300,
                                      idMatch=chip["idMatch"]))
                self.assertNotIn("profile", chip)

    def test_read_only_status_execution_and_documented_frames(self):
        for model in MODELS:
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                for register in status["registers"]:
                    self.assertEqual(
                        (register["readOnlyMask"], register["editableMask"],
                         register["oneTimeMask"]), ("FF", "00", "00"))
                self.assertEqual(facts["read"]["addressBytes"], 3)
                self.assertEqual(facts["read"]["dummyBytes"], 0)
                self.assertEqual(facts["fastRead"]["dummyBytes"], 1)
                self.assertEqual(facts["pageProgram"]["maximumDataBytes"], 256)
                self.assertEqual(facts["pageProgram"]["wrapBoundaryBytes"], 256)
                self.assertTrue(facts["pageProgram"]["writeEnableRequired"])
                self.assertFalse(facts["host"]["statusWriteExecutorConfigured"])
                self.assertFalse(facts["host"]["programEraseExecutorConfigured"])
                self.assertFalse(facts["host"]["programEraseTimeoutPolicyConfigured"])

    def test_member_specific_operation_maxima(self):
        expected = {
            "FM25F005": (1200, 2000, 2000),
            "FM25F01": (1200, 2000, 4000),
            "FM25F02": (None, 2000, 5000),
            "FM25Q08": (1800, 2000, 32000),
        }
        for model, (block32, block64, chip_erase) in expected.items():
            with self.subTest(model=model):
                facts = self.reviews[model]["protocolFacts"]
                times = facts["operationMaxMs"]
                self.assertEqual((times["statusWrite"], times["pageProgram"],
                                  times["sectorErase"]), (15, 5, 300))
                self.assertEqual(times.get("blockErase32K"), block32)
                self.assertEqual(times["blockErase64K"], block64)
                self.assertEqual(times["chipErase"], chip_erase)
                self.assertEqual(facts["powerOn"],
                                 dict(csLowDelayMinUs=10, writeDelayMinMs=1,
                                      writeDelayMaxMs=10))
        for model, low_chip_max in (("FM25F005", 4000), ("FM25F01", 20000)):
            facts = self.reviews[model]["protocolFacts"]["lowVoltageTiming"]
            self.assertEqual(facts["readMaxClockHz"], 33000000)
            self.assertEqual(facts["operationMaxMs"]["pageProgram"], 25)
            self.assertEqual(facts["operationMaxMs"]["chipErase"], low_chip_max)

    def test_f_series_otp_mapping_and_write_scope(self):
        for model, address in (
            ("FM25F005", 61440), ("FM25F01", 126976), ("FM25F02", 258048)
        ):
            with self.subTest(model=model):
                facts = self.reviews[model]["protocolFacts"]
                security = facts["security"]
                self.assertEqual(security["mappedStartAddress"], address)
                self.assertEqual(security["mappedEndExclusive"], address + 256)
                self.assertEqual((security["enterOpcode"], security["exitOpcode"],
                                  security["permanentLockOpcode"]), ("3A", "04", "01"))
                self.assertTrue(security["lockWriteIgnoresInputData"])
                self.assertTrue(security["modelSpecificExecutorRequired"])
                self.assertFalse(facts["status"]["secondWriteByteMeaningEstablished"])
        for model in ("FM25F005", "FM25F01"):
            self.assertFalse(self.reviews[model]["protocolFacts"]["status"]
                             ["tbWritePermissionEstablished"])
        protection = self.reviews["FM25F02"]["protocolFacts"]["protection"]
        self.assertEqual(protection["reservedBpCodes"], [1, 2, 3])
        self.assertEqual(protection["rangesByBpCode"]["4"],
                         [dict(start=0, endExclusive=196608)])
        self.assertEqual(protection["rangesByBpCode"]["5"],
                         [dict(start=0, endExclusive=131072)])

    def test_q08_reset_protection_and_ordering_require_clarification(self):
        review = self.reviews["FM25Q08"]
        facts = review["protocolFacts"]
        self.assertEqual(facts["reset"]["proseApproximateResetUs"], 30)
        self.assertEqual(facts["reset"]["tableNextInstructionDelayMaxUs"], 20)
        self.assertFalse(facts["reset"]["timingEstablished"])
        self.assertFalse(facts["protection"]["fullProtectionTableEstablished"])
        rows = facts["protection"]["tableRowsWithInconsistentBlocks"]
        self.assertEqual([x["printedBlocks"] for x in rows], ["0 and 13", "2 and 15"])
        self.assertTrue(facts["uniqueId"]["availableUponSpecialOrder"])
        self.assertFalse(facts["uniqueId"]["exactOrderingScopeEstablished"])
        self.assertEqual(len(review["sourceDifferences"]), 3)
        for path in facts["visualReviewImages"]:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_q08_security_sfdp_and_qpi_parameters(self):
        facts = self.reviews["FM25Q08"]["protocolFacts"]
        self.assertEqual(facts["status"]["documentedWriteDataBytes"], [1, 2])
        self.assertEqual(facts["status"]["oneByteWriteClears"], ["CMP", "QE", "SRP1"])
        self.assertFalse(facts["status"]["volatileEnableSetsWel"])
        self.assertEqual(facts["status"]["volatileRefreshMaxNs"], 40)
        self.assertEqual(facts["security"]["baseAddresses"], [0, 4096, 8192, 12288])
        self.assertEqual(facts["security"]["sectorCount"], 4)
        self.assertEqual(facts["security"]["readWrapBoundaryBytes"], 256)
        self.assertEqual(facts["sfdp"]["parameterLengthDwords"], 9)
        self.assertEqual(facts["sfdp"]["densityFieldHex"], "007FFFFF")
        self.assertEqual(facts["qpi"]["dummyCycleCounts"], [2, 4, 6, 8])
        self.assertEqual(facts["qpi"]["respectiveReadMaxHz"],
                         [50000000, 80000000, 104000000, 104000000])
        self.assertEqual(facts["qpi"]["wrapLengthsBytes"], [8, 16, 32, 64])
        self.assertFalse(facts["qpi"]["executorConfigured"])
        self.assertTrue(facts["suspendResume"]["resumeRequiresBusyZero"])
        self.assertTrue(facts["suspendResume"]["resumeRequiresSuspendOne"])

    def test_publication_versions_and_incomplete_review_states(self):
        expected = {
            "FM25F005": ("2016-10", 40, 41),
            "FM25F01": ("2016-10", 40, 41),
            "FM25F02": ("2012-10", 36, 37),
            "FM25Q08": ("2014-12", 76, 77),
        }
        for model, (date, revision_page, count) in expected.items():
            with self.subTest(model=model):
                review = self.reviews[model]
                document = review["documents"][0]
                self.assertEqual(document["publicationDate"], date)
                self.assertEqual(document["publicationDatePrecision"], "month")
                self.assertEqual(document["versionPages"], [1, revision_page])
                self.assertEqual(document["pageCount"], count)
                self.assertTrue((ROOT / document["path"]).is_file())
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
        self.assertEqual(len(self.record["entries"]), 4)
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_source_retrieval_and_parallel_service_obstacles(self):
        self.assertEqual(len(self.search["entries"]), 19)
        for entry in self.search["entries"]:
            attempt = entry["attempt"]
            self.assertIn(attempt["httpStatus"], (403, 404))
            self.assertFalse(attempt["exactPdfObtained"])
            self.assertFalse(attempt["appliedToCatalog"])
        for model in ("GD25LT256C", "GD25WE40C", "GD25WQ80C",
                      "GD25LF32D", "GD25LB64D", "GD25LQ64D"):
            self.assertEqual(self.reviews[model]["status"], "pending")
        obstacle, = [x for x in self.research["parallelResearchObstacles"]
                     if all("dec18h" in group for group in x["groups"])]
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertIn("retries", obstacle["result"])
        self.assertIn("HTTP 400", obstacle["result"])
        self.assertFalse(obstacle["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
