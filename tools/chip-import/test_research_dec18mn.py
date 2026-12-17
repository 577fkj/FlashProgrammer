import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class FurtherManufacturerResearchChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.reviews = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.search = load('datasheets/manufacturer-source-searches-dec18m.json')
        cls.record = load('datasheets/cypress-automotive-a-dec18n-review.json')
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')

    def test_missing_publications_are_not_applied(self):
        self.assertEqual(len(self.search['entries']), 52)
        for entry in self.search['entries']:
            self.assertFalse(entry['attempt']['exactPdfObtained'])
            self.assertFalse(entry['attempt']['appliedToCatalog'])
            for model in entry['models']:
                row = self.reviews[model]
                if row['status'] != 'pending':
                    self.assertTrue(row['documents'])
                    self.assertTrue(any(attempt.get('exactPdfObtained') and
                                        attempt.get('appliedToCatalog') and
                                        attempt['date'] >= entry['attempt']['date']
                                        for attempt in row.get('sourceAttempts', [])))
        obstacle, = [x for x in self.research['parallelResearchObstacles']
                     if all('dec18m' in group for group in x['groups'])]
        self.assertEqual(len(obstacle['groups']), 3)
        self.assertIn('Unknown model', obstacle['result'])
        self.assertFalse(obstacle['researchResultsReceived'])

    def test_grade_specific_manuscripts_are_saved(self):
        expected = {'CY15E004Q': ('002-10235', '2017-05-10', 22, 512),
                    'CY15E064Q': ('002-10237', '2017-04-18', 20, 8192)}
        for entry in self.record['entries']:
            model, doc = entry['model'], entry['document']
            number, date, pages, capacity = expected[model]
            self.assertEqual((doc['publicationNumber'], doc['publicationDate'],
                              doc['pageCount']), (number, date, pages))
            self.assertEqual((ROOT / doc['path']).read_bytes()[:5], b'%PDF-')
            self.assertEqual([x for x in self.documents if x['path'] == doc['path']],
                             [dict(path=doc['path'], pageCount=pages, role='cited')])
            facts = entry['automotiveAGrade']['value']
            self.assertEqual(facts['capacityBytes'], capacity)
            self.assertEqual(facts['orderCodes'], [model + '-SXA', model + '-SXAT'])
            self.assertEqual(facts['operatingTemperatureC'], dict(min=-40, max=85))
            self.assertEqual(facts['operatingSupplyMv'], dict(min=4500, max=5500))
            self.assertEqual(facts['clockMaxHz'], 20000000)
            self.assertFalse(facts['automotiveEClockColumnsClarified'])
            self.assertFalse(facts['catalogTemperatureGradeSelected'])
            self.assertEqual(self.reviews[model]['status'], 'fields-reviewed')
            self.assertTrue(self.reviews[model]['remainingFields'])

    def test_member_specific_write_protection_and_erratum(self):
        small = self.reviews['CY15E004Q']['protocolFacts']['automotiveAGrade']['value']
        large = self.reviews['CY15E064Q']['protocolFacts']['automotiveAGrade']['value']
        self.assertEqual(small['memoryAddressHighBitInOpcode'], 3)
        self.assertEqual(small['statusFixedMask'], 'F1')
        self.assertTrue(small['wpLowProtectsArrayAndStatus'])
        self.assertFalse(small['writeEnableErratum']['welClearedAfterWrite'])
        self.assertEqual(small['writeEnableErratum']['workaroundWriteDisableOpcode'], '04')
        self.assertIsNone(large['memoryAddressHighBitInOpcode'])
        self.assertEqual(large['statusFixedMask'], '71')
        self.assertTrue(large['wpLowDoesNotProtectArray'])
        self.assertEqual((small['acTestLoadPf'], large['acTestLoadPf']), (30, 100))
        self.assertEqual((small['acTestInputRiseFallMaxNs'], large['acTestInputRiseFallMaxNs']), (5, 10))
        self.assertFalse(self.record['hardwareTestPerformed'])


if __name__ == '__main__':
    unittest.main()
