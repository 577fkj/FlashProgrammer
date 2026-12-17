"""Check exact VQ B publications and catalog status permissions."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class GigaDeviceVqBReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = load("datasheets/gigadevice-vq-b-dec18zl-review.json")
        cls.chips = {x["model"]: x for x in load("chips.json")["chips"]}
        cls.rows = {x["model"]: x for x in load("datasheets/review.json")["chips"]}

    def test_exact_models_versions_and_identification_frames(self):
        for model, capacity, signature, count in [
            ("GD25VQ21B", 262144, "C84212", 53),
            ("GD25VQ41B", 524288, "C84213", 49),
        ]:
            with self.subTest(model=model):
                chip, row = self.chips[model], self.rows[model]
                document, = row["documents"]
                self.assertEqual(document["version"], "Rev.1.4")
                self.assertEqual(document["publicationDate"], "2014-07-31")
                self.assertEqual(document["hostingOrganization"], "Treetop")
                with fitz.open(ROOT / document["path"]) as pdf:
                    self.assertEqual(len(pdf), count)
                    self.assertIn(model, pdf[0].get_text())
                    self.assertIn("2014/7/31", pdf[-1].get_text())
                    self.assertIn("1.4", pdf[-1].get_text())
                    id_table = pdf[14].get_text().split("Table of ID Definitions:")[1].split()
                    index = id_table.index("9FH")
                    self.assertEqual("".join(id_table[index + 1:index + 4]), signature)
                self.assertEqual(chip["geometry"], {"capacityBytes": capacity, "pageBytes": 256})
                self.assertEqual(chip["idMatch"], [{"value": signature, "mask": "FFFFFF"}])
                frame = row["verifiedValues"]["readId.transaction"]["value"]
                self.assertEqual((frame["wireTransmitHex"], frame["addressBytes"], frame["dummyBytes"]),
                                 ("9F", 0, 0))
                self.assertEqual((frame["responseLength"], frame["responseHex"]), (3, signature))

    def test_register_layout_and_host_permissions_are_separate(self):
        for entry in self.record["chips"]:
            chip = self.chips[entry["model"]]
            status = chip["statusRegisters"]
            self.assertEqual((status["source"], status["model"], status["match"]),
                             ("Datasheet", chip["model"], "model"))
            self.assertEqual(status["registers"][0]["bits"],
                             ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
            self.assertEqual(status["registers"][1]["bits"],
                             ["SRP1", "QE", "HPF", "LB1", "LB2", "LB3", "CMP", "SUS"])
            self.assertEqual([(x["readOnlyMask"], x["editableMask"], x["oneTimeMask"])
                              for x in status["registers"]], [("83", "7C", "00"), ("FF", "00", "00")])
            facts = entry["verifiedValues"]["statusRegisters"]["value"]["registers"]
            self.assertEqual([(x["hardwareReadOnlyMask"], x["oneTimeProgrammableMask"])
                              for x in facts], [("03", "00"), ("84", "38")])
            self.assertEqual(len(entry["fieldDifferences"]), 5)

    def test_combined_write_and_single_byte_preservation_use_exact_manual(self):
        for entry in self.record["chips"]:
            status = self.chips[entry["model"]]["statusRegisters"]
            self.assertEqual(status["writeCommands"], [{"command": "01", "registers": [0, 1]}])
            facts = entry["verifiedValues"]["statusWrite.transaction"]["value"]
            self.assertEqual(facts["supportedDataBytes"], [1, 2])
            self.assertEqual(facts["configuredDataBytes"], 2)
            self.assertTrue(facts["singleBytePreservesUpperStatusByte"])
            self.assertEqual(facts["writeIgnoredBits"], [0, 1, 10, 15])
            self.assertEqual((facts["upperStatusWriteOpcode"], facts["upperStatusWriteDataBytes"]), ("31", 1))
            with fitz.open(ROOT / entry["document"]["path"]) as pdf:
                self.assertIn("without changing the higher byte", pdf[13].get_text())
                self.assertIn("no effect on S15, S10, S1 and S0", pdf[16].get_text())
                self.assertIn("no effect on S15 and S10", pdf[17].get_text())

    def test_selected_supply_and_clock_fit_documented_operating_range(self):
        for entry in self.record["chips"]:
            chip = self.chips[entry["model"]]
            voltage = entry["verifiedValues"]["voltageOperatingRangeMv"]["value"]
            timing = entry["verifiedValues"]["programEraseTiming"]["value"]
            self.assertEqual(voltage, {"min": 2300, "max": 3600})
            self.assertEqual(chip["voltageMv"]["selected"], 2300)
            self.assertEqual(chip["clockHz"], 468750)
            self.assertLessEqual(chip["clockHz"], timing["readRdsrRdidMaximumHz"])
            self.assertEqual(timing["statusWriteMaximumMs"], 30)
            self.assertNotIn("nor", chip)
            self.assertNotIn("profile", chip)

    def test_uncovered_erase_boundaries_retain_partial_status(self):
        for entry in self.record["chips"]:
            row = self.rows[entry["model"]]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(row["remainingFields"], entry["remainingFields"])
            self.assertEqual(len(row["remainingFields"]), 1)
            timing = entry["verifiedValues"]["programEraseTiming"]["value"]
            self.assertEqual(timing["sectorEraseBoundaryCyclesUnspecified"], [50000, 100000])
            self.assertFalse(timing["eraseTimeoutAppliedToCatalog"])
            self.assertEqual(timing["sectorEraseMaximumMsByCycleRange"], [
                {"cyclesLessThan": 50000, "maximumMs": 200},
                {"cyclesGreaterThan": 50000, "cyclesLessThan": 100000, "maximumMs": 400},
            ])
            with fitz.open(ROOT / entry["document"]["path"]) as pdf:
                page = entry["document"]["pages"]["programEraseTiming"][-1]
                self.assertIn(">50K & <100K", pdf[page - 1].get_text())
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])

    def test_source_retrieval_and_parallel_service_results_are_explicit(self):
        attempts = self.record["retrievalAttempts"]
        self.assertEqual(sum(x["pdfRetrieved"] for x in attempts), 2)
        self.assertEqual(sum("CERTIFICATE_VERIFY_FAILED" in x.get("result", "") for x in attempts), 2)
        documents = load("datasheets/document-review.json")
        for entry in self.record["chips"]:
            self.assertTrue(any(x["path"] == entry["document"]["path"] and x["role"] == "cited"
                                for x in documents))
        for turn in ("dec18zk", "dec18zl"):
            research = next(x for x in load("datasheets/research-status.json")["parallelResearchObstacles"]
                            if len(x["groups"]) == 3 and all("GigaDevice" in g and turn in g for g in x["groups"]))
            self.assertFalse(research["researchResultsReceived"])
            self.assertIn("model override omitted", research["modelPolicy"])
            self.assertIn("Unknown model gpt-6.1-sol", research["result"])
        self.assertEqual(len(self.record["visualReviews"]), 2)
        for image in self.record["visualReviews"]:
            self.assertTrue(image["viewed"])
            self.assertLess((ROOT / image["path"]).stat().st_size, 1048576)


if __name__ == "__main__":
    unittest.main()
