"""Check exact-publisher search scope and inherited-model parallel service results."""
import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class SourceSearchesDec18EChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.record = json.loads((ROOT / "datasheets/manufacturer-source-searches-dec18e.json")
                                .read_text(encoding="utf-8"))

    def test_candidate_publishers_do_not_complete_catalog_models(self):
        candidate = next(a for a in self.record["attempts"] if a.get("model") == "HT24LC128")
        self.assertEqual(candidate["titleModel"], "AT24C128")
        self.assertEqual(candidate["requestedPublisher"], "Holtek Semiconductor Inc.")
        self.assertFalse(candidate["newExactModelManufacturerManualObtained"])
        self.assertFalse(candidate["appliedToCatalog"])
        base = next(a for a in self.record["attempts"] if a.get("publicationModel") == "M35080")
        self.assertEqual(base["models"], ["M35080V6", "M35080VP"])
        self.assertEqual(base["listedPackageCodes"], ["BN", "MN"])
        self.assertFalse(base["appliedToCatalog"])
        reviews = {c["model"]: c for c in json.loads((ROOT / "datasheets/review.json")
                   .read_text(encoding="utf-8"))["chips"]}
        for model in base["models"]:
            self.assertEqual(reviews[model]["status"], "pending")

    def test_failed_downloads_and_link_discovery_are_not_applied(self):
        for attempt in self.record["attempts"]:
            self.assertFalse(attempt["newExactModelManufacturerManualObtained"])
            self.assertFalse(attempt["appliedToCatalog"])
        self.assertTrue(any(a.get("httpStatus") == 403 for a in self.record["attempts"]))
        self.assertTrue(any(a.get("manufacturerPdfLinks") for a in self.record["attempts"]))

    def test_parallel_service_error_reports_no_agent_research_results(self):
        status = json.loads((ROOT / "datasheets/research-status.json").read_text(encoding="utf-8"))
        attempt = next(a for a in status["parallelResearchObstacles"]
                       if a["groups"] == ["ROHM BR25/BR95 base EEPROM dec18e",
                                          "Winbond W77Q16JW/32JW/64JW/128JW dec18e",
                                          "Microchip SST26VF032B revision L dec18e"])
        self.assertEqual(attempt["date"], "2026-12-18")
        self.assertEqual(len(attempt["groups"]), 3)
        self.assertIn("model override omitted", attempt["modelPolicy"])
        self.assertIn("HTTP 400 invalid_request_error", attempt["result"])
        self.assertFalse(attempt["researchResultsReceived"])


if __name__ == "__main__":
    unittest.main()
