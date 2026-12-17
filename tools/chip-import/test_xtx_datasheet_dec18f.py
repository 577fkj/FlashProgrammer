import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class XtxExactDatasheetChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        catalog = json.loads((ROOT / "chips.json").read_text(encoding="utf-8"))
        inventory = json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))
        cls.chips = {chip["model"]: chip for chip in catalog["chips"]}
        cls.reviews = {record["model"]: record for record in inventory["chips"]}
        cls.record = json.loads((ROOT / "datasheets/xtx-standard-id-dec18f-review.json")
                                .read_text(encoding="utf-8"))

    def test_exact_base_identification_tables_and_frames(self):
        expected = {
            "XT25F04B": ("0B4013", 10), "XT25F16B": ("0B4015", 16),
            "XT25F128B": ("0B4018", 20), "XT25F04D": ("0B4013", 11),
            "XT25W04D": ("0B6013", 11), "XT25Q08D": ("0B6014", 19),
            "XT25Q64D": ("0B6017", 19), "XT25Q128D": ("0B6018", 19),
            "XT25F02E": ("0B4012", 11), "XT25W02E": ("0B6012", 12),
        }
        for model, (identifier, page) in expected.items():
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"],
                                 [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(review["verifiedValues"]["idMatch.value"], identifier)
                read = review["protocolFacts"]["readId"]
                self.assertEqual((read["opcode"], read["addressBytes"], read["dummyBytes"],
                                  read["responseBytes"], read["responseHex"]),
                                 ("9F", 0, 0, 3, identifier))
                self.assertIn(page, review["documents"][0]["pages"]["identity"])
                self.assertFalse(any("JEDEC ID" in field or "JEDEC identification" in field
                                     for field in review["remainingFields"]))

    def test_q64_combined_status_write_preserves_second_register(self):
        q64 = self.chips["XT25Q64D"]["statusRegisters"]
        q128 = self.chips["XT25Q128D"]["statusRegisters"]
        self.assertEqual(q64["writeCommands"], [
            dict(command="01", registers=[0, 1]),
            dict(command="31", registers=[1]),
            dict(command="11", registers=[2])])
        self.assertEqual(q128["writeCommands"], [
            dict(command="01", registers=[0]),
            dict(command="31", registers=[1]),
            dict(command="11", registers=[2])])
        self.assertEqual(self.reviews["XT25Q64D"]["protocolFacts"]
                         ["documentedStatusWriteCommands"][0]["dataBytes"], [1, 2])
        self.assertEqual(self.reviews["XT25Q128D"]["protocolFacts"]
                         ["documentedStatusWriteCommands"][0]["dataBytes"], [1])

    def test_document_only_status_permissions(self):
        for model in ("XT25F04D", "XT25W04D", "XT25F128B"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                for register in status["registers"]:
                    self.assertEqual((register["readOnlyMask"], register["editableMask"],
                                      register["oneTimeMask"]), ("FF", "00", "00"))
        for model in ("XT25F04B", "XT25F16B", "XT25F128B", "XT25F04D",
                      "XT25W04D", "XT25Q08D", "XT25Q64D", "XT25Q128D",
                      "XT25F02E", "XT25W02E"):
            self.assertEqual(self.chips[model]["statusRegisters"]
                             ["registers"][0]["bits"][0], "WIP")

    def test_f02e_exact_geometry_protection_and_uid(self):
        chip, review = self.chips["XT25F02E"], self.reviews["XT25F02E"]
        self.assertEqual(review["status"], "reviewed")
        self.assertEqual(review["remainingFields"], [])
        self.assertEqual(chip["manufacturer"], "XTX")
        self.assertEqual(chip["geometry"],
                         dict(capacityBytes=262144, pageBytes=256))
        self.assertEqual(chip["voltageMv"], dict(selected=2700))
        self.assertEqual(review["verifiedValues"]["voltageMv.operatingRange"],
                         dict(min=2700, max=3600))
        facts = review["protocolFacts"]
        self.assertEqual(facts["uniqueId"],
                         dict(opcode="4B", dummyBytes=3, responseBytes=16))
        self.assertEqual(facts["protectionRangesByBpCode"], [
            [], [dict(start=0, endExclusive=65536)],
            [dict(start=0, endExclusive=131072)],
            [dict(start=0, endExclusive=262144)]])
        self.assertEqual(facts["operationMaxMs"]["statusWrite"], 1000)
        self.assertEqual(facts["sectorEraseMaxMsByTemperature"], [
            dict(minC=25, maxC=85, maxMs=1000),
            dict(minC=-40, maxC=25, maxMs=2000)])
        self.assertNotIn("profile", chip)

    def test_abbreviated_suffix_labels_require_exact_publications(self):
        for base in ("XT25F02E", "XT25W02E"):
            for suffix in ("S", "D"):
                model = base + suffix
                with self.subTest(model=model):
                    review = self.reviews[model]
                    self.assertEqual(review["status"], "pending")
                    self.assertEqual(review["reviewedFields"], [])
                    self.assertEqual(review["verifiedValues"], {})
                    candidate = review["candidateModelFacts"][base]
                    self.assertFalse(candidate["exactCatalogLabelEstablished"])
                    self.assertEqual(candidate["verifiedValues"]["idMatch"],
                                     self.reviews[base]["verifiedValues"]["idMatch"])
                    self.assertNotIn("protocolFacts", review)
                    self.assertNotIn("selectionSettings", review)

    def test_source_publication_differences_remain_partial(self):
        for model in ("XT25F04B", "XT25F16B", "XT25F128B", "XT25F04D",
                      "XT25W04D", "XT25Q08D", "XT25Q64D", "XT25Q128D",
                      "XT25W02E"):
            with self.subTest(model=model):
                review = self.reviews[model]
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
        for model in ("XT25F04D", "XT25W04D"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["uniqueId"]["proseDummyClocks"], 4)
            self.assertEqual(facts["uniqueId"]["diagramDummyBytes"], 4)
            self.assertFalse(facts["uniqueId"]["framingEstablished"])
            self.assertFalse(facts["migrationNote"]["electronicSignatureSupported"])
        for model in ("XT25Q08D", "XT25Q64D", "XT25Q128D"):
            lock = self.reviews[model]["protocolFacts"]["permanentLock"]
            self.assertTrue(lock["sfdpAdvertised"])
            self.assertTrue(lock["srpOneTimeModeRequiresSpecialOrder"])
            self.assertFalse(lock["exactOrderingScopeSpecified"])
        self.assertFalse(self.reviews["XT25W02E"]["protocolFacts"]
                         ["uniqueId"]["namedDeviceScopeEstablished"])

    def test_original_manufacturer_notes_and_revision_scope(self):
        for model, note in (("XT25F04D", "AN10083"), ("XT25W04D", "AN10082")):
            with self.subTest(model=model):
                review = self.reviews[model]
                document, = [d for d in review["documents"]
                              if d.get("sourceType") == "manufacturer application note"]
                self.assertEqual(document["pageCount"], 8)
                self.assertEqual(document["version"], note + " V1.2")
                self.assertTrue((ROOT / document["path"]).is_file())
                self.assertIn("xmis-plus-api.xtxtech.com", document["url"])
                self.assertEqual(review["protocolFacts"]["migrationNote"]["readId"]
                                 ["responseHex"], self.chips[model]["idMatch"][0]["value"])
        document = self.reviews["XT25W04D"]["documents"][1]
        self.assertFalse(document["revisionDateSequenceEstablished"])
        self.assertEqual(document["revisionDatesAsPrinted"]["V1.2"], "2025-05-25")
        self.assertFalse(self.record["hardwareTestPerformed"])

    def test_host_selections_and_device_operation_maxima(self):
        expected = {
            "XT25F04B": (40000000, 5, 300, 10000),
            "XT25F16B": (80000000, 0.7, 4000, 20000),
            "XT25F128B": (60000000, 0.75, 800, 120000),
            "XT25F04D": (40000000, 3, 2500, 10000),
            "XT25W04D": (30000000, 7.2, 5000, 10000),
            "XT25Q08D": (80000000, 1, 700, 5000),
            "XT25Q64D": (80000000, 1, 300, 50000),
            "XT25Q128D": (80000000, 1, 700, 100000),
            "XT25F02E": (50000000, 3, 2000, 5000),
            "XT25W02E": (40000000, 5, 1600, 10000),
        }
        for model, (read_hz, program, sector, chip_erase) in expected.items():
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(facts["read"]["maxClockHz"], read_hz)
                self.assertEqual(facts["operationMaxMs"]["pageProgram"], program)
                self.assertEqual(facts["operationMaxMs"]["sectorErase"], sector)
                self.assertEqual(facts["operationMaxMs"]["chipErase"], chip_erase)
                self.assertLessEqual(chip["clockHz"], read_hz)
                self.assertLessEqual(facts["operatingSupplyMv"]["min"],
                                     chip["voltageMv"]["selected"])
                self.assertLessEqual(chip["voltageMv"]["selected"],
                                     facts["operatingSupplyMv"]["max"])
                self.assertEqual(set(chip["voltageMv"]), {"selected"})
                self.assertEqual(review["selectionSettings"],
                                 dict(clockHz=chip["clockHz"],
                                      supplyMv=chip["voltageMv"]["selected"],
                                      idMatch=chip["idMatch"]))
                self.assertFalse(facts["host"]["programEraseExecutorConfigured"])
                self.assertNotIn("profile", chip)


if __name__ == "__main__":
    unittest.main()
