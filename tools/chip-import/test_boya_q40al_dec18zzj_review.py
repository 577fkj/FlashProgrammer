import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
RECORD = "datasheets/boya-q40al-dec18zzj-review.json"


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class ByteQ40AlReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.entry, = load(RECORD)["entries"]
        cls.chip = next(x for x in load("chips.json")["chips"] if x["model"] == "BY25Q40AL")
        cls.row = next(x for x in load("datasheets/review.json")["chips"] if x["model"] == "BY25Q40AL")

    def test_exact_original_publication_and_revision(self):
        doc = self.entry["document"]
        self.assertEqual((doc["pageCount"], doc["version"], doc["lastRevisionDate"]), (72, "Rev. 1.9", "2023-07-19"))
        self.assertEqual(doc["documentNumber"], "BYTe/QA-DT-073")
        with fitz.open(ROOT / doc["path"]) as pdf:
            self.assertEqual(len(pdf), 72)
            self.assertIn("BY25Q40AL", pdf[0].get_text())
            self.assertIn("BYTe Semiconductor", pdf[0].get_text())
            self.assertIn("2023-07-19", pdf[71].get_text())
        registry = {x["path"]: x for x in load("datasheets/document-review.json")}
        self.assertEqual(registry[doc["path"]]["pageCount"], 72)

    def test_exact_identification_table(self):
        self.assertEqual(self.chip["idMatch"], [{"value": "686013", "mask": "FFFFFF"}])
        self.assertEqual(self.entry["identity"]["jedecId"], "686013")
        self.assertEqual(self.entry["identity"]["readIdAddressBytes"], 0)
        self.assertEqual(self.entry["identity"]["readIdDummyBytes"], 0)
        with fitz.open(ROOT / self.entry["document"]["path"]) as pdf:
            text = pdf[16].get_text()
            self.assertIn("9Fh\n68\n60\n13", text)
            self.assertIn("Table 6. BY25Q40AL ID Definition table", text)

    def test_geometry_and_selected_supply(self):
        self.assertEqual(self.chip["geometry"], {"capacityBytes": 524288, "pageBytes": 256})
        self.assertEqual(self.entry["identity"]["addressRange"], ["000000", "07FFFF"])
        self.assertEqual(self.entry["identity"]["voltageRangeMv"], {"min": 1650, "max": 2000})
        self.assertEqual((self.chip["voltageMv"]["selected"], self.chip["clockHz"]), (1800, 468750))

    def test_two_read_only_status_registers(self):
        status = self.chip["statusRegisters"]
        self.assertEqual(status["protocol"], "catalog-status-v1")
        self.assertEqual([x["readCommand"] for x in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "S10", "LB1", "LB2", "LB3", "CMP", "S15"])
        for register in status["registers"]:
            self.assertEqual((register["readOnlyMask"], register["editableMask"], register["oneTimeMask"]), ("FF", "00", "00"))
        self.assertEqual(status["writeCommands"], [])
        self.assertNotIn("profile", self.chip)

    def test_source_conflicts_remain_unresolved(self):
        differences = {x["field"]: x for x in self.entry["sourceDifferences"]}
        suspend = differences["S10/S15 suspend names"]
        self.assertEqual(suspend["pages13And14"], {"S10": "SUS2", "S15": "SUS1"})
        self.assertEqual(suspend["page50"], {"S10": "SUS1", "S15": "SUS2"})
        self.assertTrue(all(not x["resolved"] for x in differences.values()))
        self.assertEqual(differences["normal read maximum clock"]["valuesHz"], [50000000, 33000000])
        self.assertEqual(differences["other read maximum clock"]["valuesHz"], [108000000, 85000000])
        self.assertEqual(self.row["status"], "fields-reviewed")
        self.assertEqual(self.row["remainingFields"], self.entry["remainingFields"])

    def test_write_description_and_timing_are_separate_from_execution(self):
        self.assertEqual(self.entry["statusWriteDescription"]["oneByteWriteClears"], ["CMP", "QE", "SRP1"])
        self.assertEqual(self.entry["statusWriteDescription"]["dataBytesAccepted"], [1, 2])
        self.assertEqual(self.entry["timingAsPrinted"]["pageProgramMaxMs"], 3)
        self.assertEqual(self.entry["timingAsPrinted"]["chipEraseMaxMs"], 12)
        self.assertFalse(self.entry["statusWritesConfigured"])
        self.assertFalse(self.entry["programEraseExecutorConfigured"])
        self.assertFalse(self.entry["hardwareTestPerformed"])

    def test_manufacturer_and_ordering_are_not_inferred(self):
        self.assertEqual(self.chip["manufacturer"], "BoyaMicro")
        self.assertEqual(self.entry["document"]["publisher"], "BYTe Semiconductor")
        self.assertNotIn("manufacturer", self.row["verifiedValues"])
        self.assertEqual(self.entry["validOrderingNumbers"]["values"], ["BY25Q40ALTIG", "BY25Q40ALMIG", "BY25Q40ALUIG"])

    def test_parallel_failure_and_sources_are_recorded(self):
        obstacle = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                        if all("dec18zzj" in group for group in x["groups"]))
        self.assertEqual(len(obstacle["groups"]), 3)
        self.assertFalse(obstacle["researchResultsReceived"])
        self.assertIn(RECORD, self.row["sourceSearchRecords"])
        self.assertIn(self.entry["document"]["url"], [x["location"] for x in self.chip["source"] if x["kind"] == "datasheet"])


if __name__ == "__main__":
    unittest.main()
