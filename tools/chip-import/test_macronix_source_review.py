"""Check exact Macronix publications and catalog register descriptions."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class MacronixSourceChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {x["model"]: x for x in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}

    def test_v2039f_publication_and_status_registers(self):
        chip, record = self.chips["MX25V2039F"], self.reviews["MX25V2039F"]
        document = record["documents"][0]
        self.assertEqual((document["orderNumber"], document["version"],
                          document["publicationDate"], document["pageCount"]),
                         ("PM2514", "Rev.1.0", "2017-12-07", 66))
        self.assertTrue(document["url"].startswith("https://www.macronix.com/"))
        self.assertEqual(chip["idMatch"], [dict(value="C22012", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=256))
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", ""])
        self.assertEqual(status["registers"][1]["name"], "SCUR")
        self.assertEqual(status["registers"][1]["readCommand"], "2B")
        self.assertEqual(status["registers"][1]["bits"],
                         ["OTP_IND", "LDSO", "PSB", "ESB", "", "P_FAIL", "E_FAIL", ""])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                            == ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        self.assertNotIn("profile", chip)

    def test_v2039f_protection_default_and_complete_code_table(self):
        facts = self.reviews["MX25V2039F"]["protocolFacts"]
        protection = facts["protection"]
        self.assertEqual([x["code"] for x in protection["codeRanges"]], list(range(32)))
        self.assertEqual(protection["codeRanges"][0], dict(code=0, start=0, end=262143))
        self.assertEqual(protection["codeRanges"][3], dict(code=3, start=None, end=None))
        self.assertEqual(protection["codeRanges"][17], dict(code=17, start=0, end=245759))
        self.assertEqual(protection["codeRanges"][27], dict(code=27, start=49152, end=262143))
        self.assertEqual(protection["factoryArrayProtection"], "All")
        self.assertFalse(protection["chipEraseConditionAgreementResolved"])
        self.assertFalse(protection["upper52SectorRow"]["densityAgreementResolved"])
        self.assertEqual(protection["upper52SectorRow"]["printedDensityBytes"], 208896)
        self.assertEqual(protection["upper52SectorRow"]["densityFromStatedSectorsBytes"], 212992)

    def test_v2039f_exact_timing_security_and_unsupported_configuration(self):
        record = self.reviews["MX25V2039F"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["maxTimeUs"],
                         dict(statusWrite=40000, byteProgram=50, pageProgram=10000,
                              sectorErase=400000, blockErase32K=3800000,
                              blockErase64K=4000000, chipErase=14000000))
        self.assertEqual(facts["clockLimits"]["read03MaxHz"], 33000000)
        self.assertFalse(facts["statusWrite"]["secondByteDefinitionEstablished"])
        self.assertEqual((facts["quadIoRead"]["dummyCyclesByFeatureList"],
                          facts["quadIoRead"]["dummyCyclesByDedicatedSection"]), (4, 6))
        self.assertFalse(facts["quadIoRead"]["dummyCycleAgreementResolved"])
        security = facts["security"]
        self.assertEqual((security["bytes"], security["lockOpcode"],
                          security["lockAddressBytes"], security["lockDataBytes"],
                          security["lockWriteEnableRequired"]), (512, "2F", 0, 0, True))
        self.assertEqual(facts["suspendResume"]["programProgressWindowMinUs"], 100)
        self.assertEqual(facts["suspendResume"]["eraseProgressWindowMinUs"], 200)
        self.assertFalse(facts["uniqueId"]["addressAndDataLengthSpecified"])
        self.assertFalse(facts["factoryMode"]["maximumEraseTimesSpecified"])
        self.assertEqual((record["status"], len(record["remainingFields"])), ("fields-reviewed", 7))
        for path in facts["visualReviewImages"]:
            self.assertTrue((ROOT / path).is_file())
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_holtek_lc_series_search_preserves_exact_model_scope(self):
        record = self.reviews["HT24LC256"]
        attempts = [x for x in record["sourceAttempts"] if x.get("titleModel") == "HT24C256A"]
        self.assertEqual(len(attempts), 1)
        attempt = attempts[0]
        self.assertFalse(attempt["originalHoltekPublisherEstablished"])
        self.assertFalse(attempt["appliedToCatalog"])
        self.assertTrue((ROOT / attempt["savedFile"]).is_file())
        self.assertFalse(any(d["path"] == attempt["savedFile"] for d in record["documents"]))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertTrue(record["protocolFacts"]["selectionOnly"])
        self.assertFalse(record["protocolFacts"]["addressTransactionsEstablished"])


if __name__ == "__main__":
    unittest.main()
