import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class N25QOneGbReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}
        cls.record = load("datasheets/n25q-1g-dec18zze-review.json")
        cls.entry, = cls.record["entries"]

    def test_voltage_specific_publication_is_saved_and_registered(self):
        entry = self.entry
        self.assertEqual(entry["model"], "N25Q00A..1G")
        self.assertEqual(entry["version"], "Rev. M 05/14 EN")
        self.assertEqual(entry["pageCount"], 90)
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[entry["document"]]["pageCount"], 90)
        with fitz.open(ROOT / entry["document"]) as pdf:
            self.assertEqual(len(pdf), 90)
            text = pdf[0].get_text()
            self.assertIn("1.8V", text)
            self.assertIn("Rev. M 05/14 EN", text)
            self.assertIn("four 256Mb die", text)

    def test_identity_geometry_and_supply_have_model_specific_sources(self):
        chip = self.chips["N25Q00A..1G"]
        identity = self.entry["manufacturerIdentity"]
        self.assertEqual(chip["idMatch"], [{"value": "20BB21", "mask": "FFFFFF"}])
        self.assertEqual(chip["geometry"], {"capacityBytes": 134217728, "pageBytes": 256})
        self.assertEqual((identity["dieCount"], identity["dieCapacityBytes"], identity["voltageMinMv"], identity["voltageMaxMv"]),
                         (4, 33554432, 1700, 2000))
        self.assertFalse(identity["completeOrderingNumberSelected"])
        self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (1700, 0))
        self.assertEqual(self.rows["N25Q00A..1G"]["status"], "fields-reviewed")

    def test_only_one_byte_05h_status_reads_are_configured(self):
        status = self.chips["N25Q00A..1G"]["statusRegisters"]
        self.assertEqual(status["protocol"], "catalog-status-v1")
        self.assertEqual(status["writeCommands"], [])
        register, = status["registers"]
        self.assertEqual(register["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "BP3", "SRWD"])
        self.assertEqual((register["readCommand"], register["readLength"], register["readByteIndex"]), ("05", 1, 0))
        self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("FF", "00", "00"))
        self.assertNotIn("profile", self.chips["N25Q00A..1G"])
        self.assertFalse(self.entry["hardwareTestPerformed"])

    def test_all_four_dies_require_separate_ready_polling(self):
        flag = self.entry["flagStatusRegister"]
        self.assertEqual((flag["readCommand"], flag["clearCommand"], flag["readyMask"], flag["suspendMask"]), ("70", "50", "80", "44"))
        self.assertEqual(flag["dieReadyPollsForWrsrNvcrPowerUp"], 4)
        self.assertTrue(flag["chipSelectToggleBetweenDieReadyPolls"])
        self.assertFalse(flag["executorConfigured"])
        self.assertTrue(any(x["field"] == "flag-status clear-command wording" and not x["resolved"]
                            for x in self.entry["sourceDifferences"]))

    def test_ear_and_continuous_reads_are_limited_to_selected_die(self):
        ear = self.entry["configurationRegisters"]["extendedAddress"]
        self.assertEqual((ear["segmentMask"], ear["reservedMask"], ear["segmentBytes"]), ("07", "F8", 16777216))
        mode = self.entry["addressMode"]
        self.assertEqual(mode["continuousReadBoundaryBytes"], 33554432)
        self.assertFalse(mode["continuousReadCoversWholeDevice"])
        self.assertFalse(mode["continuousReadCrossesDies"])
        self.assertEqual(mode["writeEnableRule"], "required")
        limits = self.entry["standardTimingLimits"]
        self.assertEqual(limits["dieEraseMaxMs"], 480000)
        self.assertNotIn("chipEraseMaxMs", limits)
        self.assertNotIn("conditionalBulkEraseMaxMs", limits)

    def test_feature_seven_address_mode_is_not_applied_to_other_features(self):
        related = self.record["relatedAddressReviews"] + [self.entry]
        for entry in related:
            with self.subTest(model=entry["model"]):
                mode = entry["addressMode"]
                self.assertEqual(mode["orderingFeature7"], {"powerUpAddressBytes": 4, "enterExit4ByteSupported": False})
                self.assertEqual(mode["factoryDefaultAddressBytes"], 3)
                self.assertNotIn(7, mode["factoryDefaultAddressBytesAppliesToFeatureDigits"])
                with fitz.open(ROOT / entry["document"]) as pdf:
                    text = " ".join(pdf[entry["orderingPage"] - 1].get_text().split())
                    self.assertIn("not supported", text)
                    self.assertIn("4-byte", text)
                self.assertEqual(self.rows[entry["model"]]["verifiedValues"]["addressMode"]["value"], mode)

    def test_new_sources_do_not_mark_full_review_or_enable_writes(self):
        row = self.rows["N25Q00A..1G"]
        self.assertEqual(row["remainingFields"], self.entry["remainingFields"])
        self.assertTrue(row["remainingFields"])
        prior = load("datasheets/n25q-dec18zy-review.json")
        self.assertEqual({e["model"] for e in prior["unresolvedEntries"]}, {"N25Q016"})
        resolved = next(e for e in prior["resolvedEntries"] if e["model"] == "N25Q00A..1G")
        self.assertTrue(resolved["manufacturerStatusLayoutVerified"])
        self.assertFalse(resolved["statusWriteEnabled"])
        self.assertIn("importedStatusDefinition", resolved)

    def test_same_model_parallel_attempts_are_registered(self):
        obstacles = load("datasheets/research-status.json")["parallelResearchObstacles"]
        row = next(x for x in obstacles if all("dec18zze" in group for group in x["groups"]))
        self.assertEqual(len(row["groups"]), 3)
        self.assertFalse(row["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
