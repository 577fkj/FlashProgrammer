"""Check standard W77Q16JW/32JW fields without enabling secure-device writes."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


class W77JwRevisionEChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/w77-jw-revision-e-review.json")
                                .read_text(encoding="utf-8"))
        cls.chips = {c["model"]: c for c in json.loads((ROOT / "chips.json")
                     .read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads((ROOT / "datasheets/review.json")
                       .read_text(encoding="utf-8"))["chips"]}

    def test_exact_revision_shared_id_and_density_discriminator(self):
        document = self.record["documents"][0]
        self.assertEqual(document["version"], "W77QDS0100 Rev. E")
        self.assertEqual(document["publicationDate"], "2023-04-02")
        with fitz.open(ROOT / document["path"]) as pdf:
            self.assertEqual(len(pdf), 127)
            self.assertIn("Rev. E", pdf[0].get_text())
            self.assertIn("April 2, 2023", pdf[0].get_text())
            self.assertIn("SFDP byte at address C6h", pdf[23].get_text())
            self.assertIn("8A16h", pdf[23].get_text())
            self.assertIn("W77Q16JWSSIR", pdf[123].get_text())
            self.assertIn("W77Q32JWSSIR", pdf[123].get_text())
        for model in self.record["models"]:
            self.assertEqual(self.chips[model]["idMatch"],
                             [dict(value="EF8A16", mask="FFFFFF")])
        self.assertTrue(self.record["facts"]["readId"]["sharedByPhysicalModels"])
        self.assertTrue(self.record["facts"]["readId"]["densityDiscriminatorValueNotSpecified"])

    def test_status_labels_and_documented_write_frames(self):
        facts = self.record["facts"]
        self.assertEqual(facts["statusBitsLowFirst"][0][-1], "SRP")
        self.assertEqual(facts["statusBitsLowFirst"][1][0], "SRL")
        self.assertEqual(facts["statusBitsLowFirst"][2][0], "A24")
        self.assertEqual(facts["statusBitsLowFirst"][2][-1], "HOLD/RST")
        self.assertEqual(facts["documentedStatusWriteCommands"],
                         [dict(command="01", registers=[0], dataBytes=[1, 2]),
                          dict(command="31", registers=[1], dataBytes=[1]),
                          dict(command="11", registers=[2], dataBytes=[1])])
        self.assertTrue(facts["oneByte01PreservesStatusRegister2"])
        for model in self.record["models"]:
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["protocol"], "datasheet-only")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual([r["readCommand"] for r in status["registers"]],
                             ["05", "35", "15"])
            for register in status["registers"]:
                self.assertEqual((register["readOnlyMask"], register["editableMask"],
                                  register["oneTimeMask"]), ("FF", "00", "00"))

    def test_section_zero_erase_and_option_scoped_registers(self):
        facts = self.record["facts"]
        self.assertEqual(facts["chipErase"]["mappedTarget"], "Section-0")
        self.assertFalse(facts["chipErase"]["configuredAsWholeArrayErase"])
        self.assertEqual(facts["eraseBytesByCommand"],
                         {"20": 4096, "52": 32768, "D8": 65536})
        self.assertEqual(facts["statusRegister2QePermissionByOption"],
                         {"R": "programmable", "S": "programmable",
                          "Q": "fixed-one", "O": "fixed-one", "N": "fixed-one"})
        self.assertEqual(facts["driverStrengthPercentByCode"],
                         {"00": 75, "01": 50, "10": "reserved", "11": 25})
        self.assertTrue(facts["statusRegister3A24ReadOnlyThrough11h"])

    def test_timing_statements_and_security_register_scope(self):
        facts = self.record["facts"]
        self.assertEqual(facts["sectorErase"]["boundaryMaximumUnspecified"],
                         [50000, 100000])
        self.assertEqual(facts["clockTimingStatements"],
                         dict(tableHighAndLowMinPercentPeriod=45,
                              noteHighPlusLowMaxPercentPeriod=45))
        self.assertEqual(facts["operationMaxMs"],
                         dict(statusWrite=30, pageProgram=5,
                              blockErase32K=1600, blockErase64K=2000))
        self.assertEqual(facts["securityRegisters"]["eraseDescriptionCount"], 3)
        self.assertEqual(facts["securityRegisters"]["readDescriptionCount"], 4)
        self.assertEqual(facts["securityRegisters"]["addressTableCount"], 3)
        with fitz.open(ROOT / self.record["documents"][0]["path"]) as pdf:
            self.assertIn("not guaranteed", pdf[105].get_text())
            self.assertIn("three 256-byte", pdf[86].get_text())
            self.assertIn("four security registers", pdf[88].get_text())
            self.assertIn("<50 K cycles", pdf[110].get_text())
            self.assertIn("less than or equal to 45%Pc", pdf[111].get_text())

    def test_partial_review_and_executor_exclusions(self):
        for model in self.record["models"]:
            review, chip = self.reviews[model], self.chips[model]
            self.assertEqual(review["status"], "fields-reviewed")
            self.assertTrue(review["remainingFields"])
            self.assertEqual(chip["geometry"]["pageBytes"], 256)
            self.assertEqual(review["selectionSettings"],
                             dict(clockHz=chip["clockHz"],
                                  supplyMv=chip["voltageMv"]["selected"],
                                  idMatch=chip["idMatch"]))
            self.assertNotIn("profile", chip)
        self.assertFalse(self.record["hardwareTestPerformed"])
        self.assertFalse(self.record["programEraseExecutorConfigured"])
        self.assertFalse(self.record["statusWriteExecutorConfigured"])


if __name__ == "__main__":
    unittest.main()
