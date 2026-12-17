import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class CypressClockColumnReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/cypress-clock-dec18z-review.json')
        cls.searches = load('datasheets/manufacturer-source-searches-dec18z.json')['entries']
        cls.research = load('datasheets/research-status.json')['parallelResearchObstacles']

    def test_clock_pairs_keep_unlabeled_conditions(self):
        expected = {'CY15E004Q': ([14, 16], [30, 25]), 'CY15E016Q': ([15, 16], [30, 25]),
                    'CY15E064Q': ([4, 16], [100, 25])}
        self.assertEqual(len(self.record['entries']), 3)
        for entry in self.record['entries']:
            model = entry['model']
            observation = entry['clockTableObservation']
            maxima, periods = expected[model]
            self.assertEqual(observation['clockMaximaAsPrintedMHz'], maxima)
            self.assertEqual(observation['clockHighMinimaAsPrintedNs'], periods)
            self.assertEqual(observation['clockLowMinimaAsPrintedNs'], periods)
            self.assertEqual(observation['columnHeadings'], ['Min', 'Max', 'Min', 'Max'])
            self.assertEqual((observation['pages'], observation['pdfToPrintedPages']), ([14], {'14': 13}))
            self.assertFalse(observation['columnConditionsVisible'])
            self.assertFalse(observation['gradeOrTemperatureMappingEstablished'])
            self.assertFalse(observation['resolved'])
            self.assertIn(observation, self.rows[model]['clockTableRechecks'])

    def test_unresolved_entries_have_no_new_host_frequency(self):
        for entry in self.record['entries']:
            model = entry['model']
            row = self.rows[model]
            self.assertEqual(row['status'], 'fields-reviewed')
            self.assertEqual(entry['remainingFields'], row['remainingFields'])
            self.assertTrue(row['remainingFields'])
            self.assertFalse(entry['catalogOperationalFieldsChanged'])
            self.assertFalse(entry['fieldDifferences'])
            self.assertEqual(self.chips[model]['clockHz'], 0)
            self.assertFalse(entry['clockTableObservation']['catalogHostFrequencyAssigned'])

    def test_nine_unsuccessful_manufacturer_requests_are_recorded(self):
        self.assertEqual(len(self.searches), 9)
        self.assertEqual([x['httpStatus'] for x in self.searches], [202] * 6 + [404] * 3)
        for attempt in self.searches:
            self.assertFalse(attempt['pdfRetrieved'])
            self.assertFalse(attempt['exactPdfObtained'])
            self.assertFalse(attempt['appliedToCatalog'])
            self.assertIn(attempt, self.rows[attempt['model']]['sourceAttempts'])

    def test_individual_crops_and_inherited_model_failure_are_saved(self):
        for entry in self.record['entries']:
            images = entry['clockTableObservation']['visualReviewImages']
            self.assertEqual(len(images), 1)
            self.assertLess((ROOT / images[0]).stat().st_size, 1024 * 1024)
            self.assertTrue((ROOT / entry['document']['path']).is_file())
        record = next(x for x in self.research if len(x['groups']) == 3 and
                      all('Cypress' in group and 'dec18z' in group for group in x['groups']))
        self.assertIn('model override omitted', record['modelPolicy'])
        self.assertIn('Unknown model gpt-6.1-sol', record['result'])
        self.assertFalse(record['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
