"""Check exact-model Fidelix-family publication facts and catalog settings."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class FidelixPublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        catalog = json.loads((ROOT / "chips.json").read_text(encoding="utf-8"))
        review = json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))
        cls.chips = {chip["key"]: chip for chip in catalog["chips"]}
        cls.reviews = {record["key"]: record for record in review["chips"]}

    def test_q64a_exact_publication_and_read_only_catalog_status(self):
        chip = self.chips["spi-nor-fm25q64a"]
        record = self.reviews[chip["key"]]
        document = record["documents"][0]
        self.assertEqual((document["publisher"], document["publicationDate"],
                          document["pageCount"]), ("Dosilicon", "2015-10-22", 88))
        self.assertEqual(chip["manufacturer"], "FIDELIX")
        self.assertFalse(record["scope"]["catalogManufacturerAttributionEstablished"])
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        self.assertEqual(chip["idMatch"], [dict(value="F83217", mask="FFFFFF")])
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "", "", "", "", "CMP", "SUS"])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                            == ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        self.assertNotIn("profile", chip)

    def test_q64a_qpi_and_status_write_transactions(self):
        facts = self.reviews["spi-nor-fm25q64a"]["protocolFacts"]
        self.assertEqual((facts["qpi"]["enterOpcode"], facts["qpi"]["exitOpcode"]), ("38", "FF"))
        self.assertTrue(facts["qpi"]["enterRequiresQe"])
        self.assertEqual(facts["qpi"]["opcodeLaneWidth"], 4)
        self.assertEqual(facts["statusWrite"]["acceptedDataBytes"], [1, 2])
        self.assertEqual(facts["statusWrite"]["oneByteClearsFields"], ["CMP", "QE", "SRP1"])
        self.assertEqual(facts["statusWrite2"]["opcode"], "31")
        self.assertFalse(facts["volatileStatusEnable"]["setsWel"])
        self.assertEqual(facts["qpiReadParameters"]["dummyConfigurations"],
                         [dict(p5p4=0, cycles=4, maxHz=80000000),
                          dict(p5p4=1, cycles=4, maxHz=80000000),
                          dict(p5p4=2, cycles=6, maxHz=108000000),
                          dict(p5p4=3, cycles=8, maxHz=133000000)])
        self.assertFalse(facts["qpiReadParameters"]["frequencyLabelAgreementResolved"])
        self.assertEqual(facts["quadPageProgram"]["opcode"], "33")
        self.assertEqual(facts["quadPageProgram"]["spiLaneWidths"], [1, 4, 4])
        self.assertEqual(facts["quadPageProgram"]["qpiLaneWidths"], [4, 4, 4])

    def test_q64a_program_timing_and_permanent_security_lock(self):
        facts = self.reviews["spi-nor-fm25q64a"]["protocolFacts"]
        self.assertEqual(facts["maxTimeUs"],
                         dict(statusWrite=15000, byteProgram=150, pageProgram=5000,
                              sectorErase=400000, blockErase32K=1500000,
                              blockErase64K=2000000, chipErase=150000000))
        self.assertEqual(facts["clockLimits"]["read03MaxHz"], 50000000)
        security = facts["security"]
        self.assertEqual((security["bytes"], security["enterOpcode"], security["exitOpcode"]),
                         (512, "B1", "C1"))
        self.assertEqual((security["lockOpcode"], security["lockAddressBytes"],
                          security["lockDataBytes"], security["lockWriteEnableRequired"]),
                         ("2F", 0, 0, False))
        self.assertEqual(security["esnAddressRangeHex"], ["000000", "00000F"])
        self.assertEqual(security["customerPermanentLockMask"], "02")
        self.assertFalse(security["mainArrayWriteAllowedInOtpMode"])
        self.assertTrue(security["statusAndSecurityWritesRejectedInOtpMode"])
        self.assertEqual(facts["suspendResume"]["susMask"], "80")

    def test_q64a_incomplete_protection_codes_are_not_inferred(self):
        record = self.reviews["spi-nor-fm25q64a"]
        protection = record["protocolFacts"]["protection"]
        self.assertEqual(len(protection["codeRanges"]), 60)
        self.assertFalse(protection["allCodesDocumented"])
        self.assertTrue(all(r["code"] not in (22, 30) for r in protection["codeRanges"]))
        self.assertIn(dict(cmp=0, code=1, start=0x7E0000, end=0x7FFFFF),
                      protection["codeRanges"])
        self.assertIn(dict(cmp=1, code=1, start=0, end=0x7DFFFF),
                      protection["codeRanges"])
        self.assertFalse(protection["cmp1BlockColumn"]["agreementResolved"])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(len(record["remainingFields"]), 11)

    def test_q64a_publication_limits_and_saved_images(self):
        facts = self.reviews["spi-nor-fm25q64a"]["protocolFacts"]
        self.assertFalse(facts["sfdp"]["tableLengthAgreementResolved"])
        self.assertFalse(facts["sfdp"]["reservedRangeAgreementResolved"])
        self.assertFalse(facts["timingConditions"]["clockPeriodNoteAgreementResolved"])
        self.assertFalse(facts["reliability"]["retentionMinimumSpecified"])
        self.assertEqual(facts["reliability"]["retentionPrintedMaxYears"], 20)
        self.assertFalse(facts["absoluteRatings"]["vccUpperBoundEstablished"])
        for path in facts["visualReviewImages"]:
            with self.subTest(path=path):
                self.assertTrue((ROOT / path).is_file())
                self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_a_generation_numbering_does_not_assign_family_transactions(self):
        for density, capacity in [("08", 1048576), ("16", 2097152), ("32", 4194304)]:
            with self.subTest(density=density):
                chip = self.chips[f"spi-nor-fm25q{density.lower()}a"]
                record = self.reviews[chip["key"]]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"], capacity)
                numbering = record["verifiedValues"]["orderingInformation"]["value"]
                self.assertEqual((numbering["generationCode"], numbering["generationOrdinal"]),
                                 ("A", 1))
                self.assertEqual(numbering["densityBits"], capacity * 8)
                self.assertFalse(record["scope"]["exactModelInBody"])
                self.assertFalse(record["scope"]["familyParametersAppliedToCatalog"])
                self.assertFalse(record["scope"]["catalogCommandParametersEstablished"])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(chip["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")
                self.assertNotIn("idMatch.value", record["verifiedValues"])
                self.assertNotIn("geometry.pageBytes", record["verifiedValues"])
                self.assertEqual(len(record["remainingFields"]), 4)
                for path in record["visualReviewImages"]:
                    self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_q32a_family_publications_preserve_revision_scope(self):
        record = self.reviews["spi-nor-fm25q32a"]
        self.assertEqual([d["publicationDate"] for d in record["documents"]],
                         ["2010-08-18", "2011-05-20"])
        self.assertEqual([d["pageCount"] for d in record["documents"]], [61, 64])
        self.assertTrue(all(d["model"] == "FM25Q32" for d in record["documents"]))
        later = [x for x in record["sourceAttempts"] if "Rev.07" in x["result"]]
        self.assertTrue(later)
        self.assertFalse(any(x["appliedToCatalog"] for x in later))


if __name__ == "__main__":
    unittest.main()
