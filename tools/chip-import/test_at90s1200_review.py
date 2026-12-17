"""Check AT90S1200 exact-model ISP references and silicon revision F."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class At90s1200ReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.chip = next(x for x in json.loads((ROOT / "chips.json").read_text(encoding="utf-8"))["chips"]
                        if x["key"] == "avr-at90s1200")
        cls.record = next(x for x in json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]
                          if x["key"] == "avr-at90s1200")

    def test_exact_signature_geometry_and_complete_review(self):
        self.assertEqual(self.record["status"], "reviewed")
        self.assertEqual(self.record["remainingFields"], [])
        self.assertEqual(self.chip["idMatch"], [dict(value="1E9001", mask="FFFFFF")])
        self.assertEqual(self.chip["geometry"], dict(capacityBytes=1024, pageBytes=1))
        self.assertEqual(self.chip["features"]["avr"]["eepromBytes"], 64)
        self.assertEqual(self.chip["features"]["avr"]["eepromPageBytes"], 1)
        self.assertEqual(self.chip["features"]["avr"]["registers"], [])
        self.assertEqual(self.chip["features"]["avr"]["eepromWriteDelayMs"], 10)

    def test_official_avr910_echo_and_signature_examples(self):
        doc = self.record["documents"][1]
        self.assertEqual((doc["publicationDate"], doc["pageCount"]), ("2016-11", 15))
        self.assertTrue(doc["url"].startswith("https://ww1.microchip.com/"))
        self.assertEqual(doc["textReviewPages"], list(range(1, 16)))
        self.assertTrue((ROOT / doc["path"]).is_file())
        isp = self.record["protocolFacts"]["isp"]
        self.assertEqual((isp["echo"], isp["echoResponseByteIndex"], isp["enableCommandBytes"]),
                         ("53", 2, 4))
        self.assertEqual(isp["signatureAddresses"], [0, 1, 2])
        self.assertEqual(isp["lockedSignature"], "000102")

    def test_revision_f_programming_supply_and_reset_requirements(self):
        doc = self.record["documents"][2]
        self.assertEqual((doc["model"], doc["publicationDate"], doc["pageCount"]),
                         ("AT90S1200/A Rev. F", "2001-09", 2))
        self.assertTrue((ROOT / doc["path"]).is_file())
        limits = self.record["protocolFacts"]["isp"]["siliconRevisionF"]
        self.assertEqual(limits["programmingMinimumSupplyMv"], 2900)
        self.assertTrue(limits["targetClockRequiredDuringReset"])
        self.assertEqual(limits["resetDuringEepromWriteCanCorruptAddresses"], ["written address", "0"])
        self.assertEqual(self.chip["voltageMv"]["selected"], 5000)
        self.assertGreaterEqual(self.chip["voltageMv"]["selected"], limits["programmingMinimumSupplyMv"])
        self.assertTrue(self.record["verifiedValues"]["voltageMv.selectedValid"])

    def test_saved_review_images(self):
        images = list((ROOT / "datasheets/review-images/at90s1200").glob("*.png"))
        self.assertEqual(len(images), 5)
        self.assertTrue(all(0 < x.stat().st_size < 1048576 for x in images))
        self.assertTrue(all(x["reviewed"] for x in self.record["visualReviews"]))

    def test_hve_settling_time_and_unresolved_enable_clock(self):
        records = json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))["chips"]
        for model in ("ATmega32HVE", "ATmega64HVE"):
            with self.subTest(model=model):
                record = next(x for x in records if x["model"] == model)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["remainingFields"], [
                    "host clock during programming enable",
                    "Manufacturer clarification of programming SCK phase at or above 12 MHz: page 183 specifies 3 CPU cycles and page 202 specifies 3.3 CPU cycles.",
                ])
                self.assertEqual(record["protocolFacts"]["isp"]["postEnableMinimumUs"], 1300)
                self.assertEqual(record["protocolFacts"]["host"]["postEnableWaitMs"], 2)


if __name__ == "__main__":
    unittest.main()
