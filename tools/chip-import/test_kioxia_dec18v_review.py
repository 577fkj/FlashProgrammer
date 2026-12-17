import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class KioxiaPhysicalModelReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/kioxia-dec18v-review.json')
        cls.search = load('datasheets/manufacturer-source-searches-dec18v.json')
        cls.further_search = load('datasheets/manufacturer-source-searches-dec18w.json')
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')

    def test_unexpanded_catalog_models_remain_pending(self):
        self.assertEqual(len(self.record['entries']), 8)
        for entry in self.record['entries']:
            model = entry['model']
            row, chip = self.rows[model], self.chips[model]
            self.assertEqual(row['status'], 'pending')
            self.assertEqual(row['reviewedFields'], [])
            self.assertEqual(row.get('verifiedValues', {}), {})
            self.assertTrue(row['remainingFields'])
            self.assertEqual(entry['remainingFields'], row['remainingFields'])
            self.assertFalse(entry['catalogOperationalFieldsChanged'])
            self.assertEqual(entry['fieldDifferences'], [])
            self.assertEqual(chip['clockHz'], 0)
            self.assertEqual(chip['statusRegisters']['source'], 'NeoProgrammer 2.2.0.10')
            self.assertFalse(row['verification']['exactDatasheetObtained'])

    def test_exact_g_physical_model_geometry_and_identity(self):
        expected = {'TC58CVG0S3HRAIG': (134217728, 1024, 16, '98C2', 2700, 3600, 7),
                    'TC58CVG1S3HRAIG': (268435456, 2048, 17, '98CB', 2700, 3600, 7),
                    'TC58CYG0S3HRAIG': (134217728, 1024, 16, '98B2', 1700, 1950, 10),
                    'TC58CYG1S3HRAIG': (268435456, 2048, 17, '98BB', 1700, 1950, 10)}
        for entry in self.record['entries']:
            if not entry['physicalModelReviews']:
                continue
            reference, = entry['physicalModelReviews']
            facts = reference['facts']
            capacity, blocks, row_bits, identity, vmin, vmax, erase = expected[reference['physicalModel']]
            self.assertFalse(reference['appliedToCatalog'])
            self.assertEqual(self.rows[entry['model']]['modelVariantFields']['ByModel'][reference['physicalModel']], reference)
            geometry = facts['geometry']['value']
            self.assertEqual((geometry['mainCapacityBytes'], geometry['blockCount']), (capacity, blocks))
            self.assertEqual((geometry['mainPageBytes'], geometry['pagesPerBlock'], geometry['mainBlockBytes']),
                             (2048, 64, 131072))
            self.assertEqual((geometry['spareBytesEccEnabled'], geometry['spareBytesEccDisabled']), (64, 128))
            self.assertEqual(facts['address']['value']['rowBits'], row_bits)
            self.assertEqual(facts['voltage']['value'], dict(minMv=vmin, maxMv=vmax))
            self.assertEqual(facts['identification']['value']['responseHex'], identity)
            self.assertEqual(facts['identification']['value']['dummyBytes'], 1)
            self.assertEqual(facts['identification']['value']['responseBytes'], 2)
            self.assertEqual(facts['timing']['value']['blockEraseMaxMs'], erase)

    def test_averaged_read_timing_and_physical_model_status(self):
        for entry in self.record['entries']:
            for reference in entry['physicalModelReviews']:
                facts = reference['facts']
                timing = facts['timing']['value']
                self.assertTrue(timing['readTimingAveragedAcross64ConsecutivePages'])
                self.assertFalse(timing['individualPageReadMaxEstablished'])
                self.assertEqual((timing['programWithEccMaxUs'], timing['readWithEccHseDisabledTableMaxUs']), (500, 155))
                status = facts['status']['value']
                self.assertEqual(status['setFeatureWritableMaskByFeatureHex'], {'A0': 'B8', 'B0': 'D2', 'C0': '00'})
                self.assertTrue(status['welChangedOnlyBy06Or04'])
                self.assertEqual(status['bitsLowFirstByFeatureHex']['C0'],
                                 ['OIP', 'WEL', 'ERS_F', 'PRG_F', 'ECCS0', 'ECCS1', '', ''])
                self.assertEqual((facts['ecc']['value']['correctionBits'], facts['ecc']['value']['dataPairBytes']), (8, 528))
                self.assertEqual(facts['ecc']['value']['bitFlipMaskHex'], '0F')
                self.assertTrue(facts['program']['value']['ascendingPageOrderWithinBlockRequired'])
                self.assertTrue(facts['badBlocks']['value']['markerPresentInEveryPage'])

    def test_generation_notice_does_not_transfer_first_generation_fields(self):
        notice = self.record['generationNotice']
        self.assertEqual((notice['version'], notice['publicationDate'], notice['package']),
                         ('MBU-20-0125', '2020-01-30', 'WSON8'))
        self.assertEqual(len(notice['pairs']), 4)
        self.assertFalse(notice['identicalFunctionDeclared'])
        for pair in notice['pairs']:
            self.assertEqual(pair['new'], pair['current'][:-1] + 'J')
        for entry in self.record['entries']:
            if entry['model'].endswith('J'):
                self.assertEqual(entry['physicalModelReviews'], [])
                self.assertNotIn('modelVariantFields', self.rows[entry['model']])
        self.assertLess((ROOT / notice['visualReviewImage']).stat().st_size, 1024 * 1024)

    def test_original_publications_and_family_references_are_saved(self):
        references = self.record['familyReferences']
        self.assertEqual(len(references), 2)
        docs = [doc for entry in self.record['entries'] for doc in entry['documents']] + references
        for doc in docs:
            self.assertEqual((ROOT / doc['path']).read_bytes()[:5], b'%PDF-')
            index, = [x for x in self.documents if x['path'] == doc['path']]
            self.assertEqual(index['pageCount'], doc['pageCount'])
        for doc in references:
            self.assertEqual((doc['version'], doc['pageCount']), ('1.1', 42))
            index, = [x for x in self.documents if x['path'] == doc['path']]
            self.assertEqual(index['role'], 'supplementary')
            self.assertEqual(index['page'], 6)

    def test_retrieval_attempts_preserve_catalog_scope(self):
        self.assertEqual(len(self.search['entries']), 31)
        obtained = [x for x in self.search['entries'] if x['attempt']['referencePdfObtained']]
        self.assertEqual(len(obtained), 4)
        for entry in self.search['entries']:
            self.assertFalse(entry['attempt']['exactPdfObtained'])
            self.assertFalse(entry['attempt']['appliedToCatalog'])
            self.assertFalse(entry['attempt']['catalogOperationalFieldsChanged'])
        obstacle, = [x for x in self.research['parallelResearchObstacles']
                     if all('dec18v' in group for group in x['groups'])]
        self.assertEqual(len(obstacle['groups']), 3)
        self.assertIn('Unknown model', obstacle['result'])
        self.assertFalse(obstacle['researchResultsReceived'])
        self.assertFalse(self.record['hardwareTestPerformed'])

    def test_further_physical_model_requests_are_recorded_without_application(self):
        self.assertEqual(len(self.further_search['entries']), 3)
        for entry in self.further_search['entries']:
            model, = entry['models']
            attempt = entry['attempt']
            self.assertFalse(attempt['exactPdfObtained'])
            self.assertFalse(attempt['appliedToCatalog'])
            self.assertIn(attempt, self.rows[model]['sourceAttempts'])
            self.assertEqual(self.rows[model]['status'], 'pending')
            self.assertNotIn('modelVariantFields', self.rows[model])


if __name__ == '__main__':
    unittest.main()
