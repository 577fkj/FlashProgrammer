"""Check HVE oscillator limits, ISP clock selections and manual scope."""
import json
from pathlib import Path
import unittest

import fitz


ROOT = Path(__file__).resolve().parents[2]


def load(path):
    return json.loads((ROOT / path).read_text(encoding="utf-8"))


class AvrHveClockReviewChecks(unittest.TestCase):
    def test_catalog_clock_choices_require_the_programming_enable_period(self):
        chips = load("chips.json")["chips"]
        for model in ("ATmega32HVE", "ATmega64HVE"):
            with self.subTest(model=model):
                chip = next(x for x in chips if x["model"] == model)
                self.assertEqual(chip["features"]["avr"]["clockHz"], [468750, 937500])
                self.assertEqual(chip["clockHz"], 0)
                self.assertEqual(chip["voltageMv"]["selected"], 0)
        maximum_pll_hz_at_3300mv = 14909440
        self.assertLess(maximum_pll_hz_at_3300mv / (2 * 1875000), 6)
        self.assertLess(maximum_pll_hz_at_3300mv / (2 * 1875000), 6.6)

    def test_factory_divide_eight_clock_is_below_the_hardware_spi_requirement(self):
        record = load("datasheets/avr-hve-clock-dec18zj-review.json")
        self.assertFalse(record["hardwareTestPerformed"])
        for chip in record["chips"]:
            facts = chip["oscillatorFacts"]
            self.assertEqual(facts["supplyMv"], 3300)
            self.assertEqual(facts["slowRcNominalHz"], 128000)
            self.assertEqual(facts["slowRcFrequencyTolerancePercent"], [-4, 4])
            self.assertEqual(facts["pllMultiplier"], 112)
            clock = chip["factoryClockCalculation"]
            self.assertEqual(clock["prescaler"], 8)
            self.assertEqual(clock["stableCpuRangeHz"], [1720320, 1863680])
            self.assertFalse(clock["lowestHardwareSpiMeetsNormalTransferPeriods"])
            self.assertFalse(clock["lowestHardwareSpiMeetsEnablePeriods"])
            self.assertLess(1863680 / (2 * 468750), 2.2)
            self.assertLess(1863680 / (2 * 468750), 4.4)

    def test_manufacturer_clock_statements_remain_individually_scoped(self):
        record = load("datasheets/avr-hve-clock-dec18zj-review.json")
        with fitz.open(ROOT / record["document"]["path"]) as pdf:
            self.assertEqual(len(pdf), 217)
            self.assertIn("8096C", pdf[197].get_text())
            self.assertIn("Slow RC", pdf[197].get_text())
            self.assertIn("3 CPU clock cycles", pdf[182].get_text())
            self.assertIn("must be doubled", pdf[183].get_text())
            self.assertIn("3.3 tCLCL", pdf[201].get_text())
        reviews = load("datasheets/review.json")["chips"]
        for chip in record["chips"]:
            facts = chip["programmingClockFacts"]
            self.assertEqual(facts["bodyCyclesAtOrAbove12MHz"], 3)
            self.assertEqual(facts["acTableCyclesAtOrAbove12MHz"], 3.3)
            self.assertFalse(facts["highFrequencyStatementAgreementResolved"])
            review = next(x for x in reviews if x["model"] == chip["model"])
            self.assertEqual(review["status"], "fields-reviewed")
            self.assertEqual(len(review["remainingFields"]), 2)
            self.assertIn("host clock during programming enable", review["remainingFields"])
            self.assertEqual(review["protocolFacts"]["host"]["clockHz"], [468750, 937500])
            self.assertFalse(review["protocolFacts"]["host"]["factoryClockSupportedByHardwareSpi"])

    def test_reviewed_clock_table_images_are_bounded(self):
        record = load("datasheets/avr-hve-clock-dec18zj-review.json")
        self.assertEqual(len(record["visualReviews"]), 2)
        for image in record["visualReviews"]:
            self.assertTrue(image["reviewed"])
            size = (ROOT / image["path"]).stat().st_size
            self.assertGreater(size, 0)
            self.assertLess(size, 1048576)


if __name__ == "__main__":
    unittest.main()
