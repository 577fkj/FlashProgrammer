"""Check documented Macronix status transactions and retained research questions."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]
MODELS = (
    "MX25L3233F", "MX25L3235E", "MX25L3239E", "MX25L3273E",
    "MX25L3275E", "MX25L6435E", "MX25L6439E", "MX25L6473E",
    "MX25L6473F", "MX25L6475E",
)


class MacronixWrsrChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chips = {c["model"]: c for c in json.loads(
            (ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]}
        cls.reviews = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]}
        cls.records = {c["model"]: c for c in json.loads(
            (ROOT / "datasheets/macronix-wrsr-review.json").read_text(encoding="utf-8"))["chips"]}

    def test_model_specific_manufacturer_pages_and_images(self):
        self.assertEqual(set(self.records), set(MODELS))
        for model in MODELS:
            with self.subTest(model=model):
                record = self.records[model]
                document = record["document"]
                self.assertEqual(document["publisher"], "Macronix International Co., Ltd.")
                self.assertTrue(document["version"])
                self.assertTrue(document["url"])
                with fitz.open(ROOT / document["path"]) as pdf:
                    self.assertEqual(len(pdf), document["pageCount"])
                    page = pdf[record["visualReview"]["pdfPage"] - 1].get_text()
                    self.assertIn(model, page)
                    self.assertIn("Configuration", page)
                    self.assertIn("Register In", page)
                    self.assertIn("23", page)
                image = ROOT / record["visualReview"]["path"]
                self.assertTrue(image.is_file())
                self.assertLess(image.stat().st_size, 1024 * 1024)

    def test_host_frames_preserve_configuration_and_security(self):
        for model in MODELS:
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(status["protocol"], "catalog-status-v1")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertEqual((status["registers"][0]["readOnlyMask"],
                                  status["registers"][0]["editableMask"],
                                  status["registers"][0]["oneTimeMask"]), ("C3", "3C", "00"))
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"])
                                    == ("FF", "00", "00") for r in status["registers"][1:]))
                host = review["protocolFacts"]["hostStatusWrite"]
                self.assertEqual((host["command"], host["enableCommand"], host["dataBytes"]),
                                 ("01", "06", 2))
                self.assertEqual(host["registerOrder"], ["SR1", "CR"])
                self.assertEqual(host["writeTimeoutMs"], 1000)
                self.assertEqual(review["protocolFacts"]["timing"]["statusWriteMaxMs"], 40)
                self.assertEqual(host["clockHz"], chip["clockHz"])
                self.assertFalse(host["shortWriteConfigured"])
                self.assertFalse(host["programEraseExecutorConfigured"])
                self.assertEqual(review["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(self.records[model]["verifiedFields"]["statusRegisters"], status)

    def test_suspended_state_is_checked_in_the_security_register(self):
        for model in MODELS:
            masks = self.reviews[model]["protocolFacts"]["hostStatusWrite"]["suspendedMaskByRegister"]
            self.assertEqual(masks, [0, 0, 12] if model in ("MX25L3239E", "MX25L6439E")
                             else [0] * len(self.chips[model]["statusRegisters"]["registers"]))

    def test_incomplete_short_transaction_research_remains_incomplete(self):
        for model in MODELS:
            with self.subTest(model=model):
                review = self.reviews[model]
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
                self.assertFalse(review["protocolFacts"]["statusWrite"]["singleByteAcceptanceResolved"])
                self.assertTrue(review["verification"]["statusEditorConfigured"])
                self.assertFalse(review["verification"]["programEraseExecutorConfigured"])
                self.assertFalse(self.records[model]["hardwareTestPerformed"])
        for model in ("MX25L1675E", "MX25L3273F"):
            self.assertEqual(self.chips[model]["statusRegisters"]["protocol"], "datasheet-only")
            self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")


if __name__ == "__main__":
    unittest.main()
