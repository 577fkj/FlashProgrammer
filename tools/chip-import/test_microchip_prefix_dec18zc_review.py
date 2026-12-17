import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class MicrochipOriginalPrefixReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(name):
            return json.loads((ROOT / name).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.source = load('datasheets/import-sources/skygz-database-1.0-dec18zc.json')
        cls.source_rows = {x['ChipName']: x for x in cls.source['records'] if x['ChipName'].startswith('MIC24')}
        cls.record = load('datasheets/microchip-prefix-dec18zc-review.json')
        cls.entries = {x['model']: x for x in cls.record['entries']}
        cls.attempts = load('datasheets/manufacturer-source-searches-dec18zc.json')['entries']
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')['parallelResearchObstacles']

    def test_original_database_keeps_stored_labels_and_all_records(self):
        self.assertEqual(self.source['formatHeader'], 'SKYGZ CUSTOM DATABASE')
        self.assertEqual(self.source['versionHeader'], '1.0')
        self.assertEqual(self.source['format'], 'skygz-database')
        self.assertEqual(self.source['recordCount'], 450)
        self.assertEqual(len(self.source['records']), 450)
        self.assertEqual(len({x['ID'] for x in self.source['records']}), 450)
        self.assertEqual(len(self.source_rows), 32)
        self.assertTrue(self.source['sourceDatabase'].endswith('/DataBase.Dat'))
        for model, source in self.source_rows.items():
            self.assertEqual(source['ChipName'], model)
            self.assertEqual(source['Manufacture'], 'MICROCHIP')

    def test_twenty_eight_labels_are_complete_and_three_keep_publication_conflicts(self):
        self.assertEqual(len(self.entries), 31)
        incomplete = {'MIC24AA014', 'MIC24AA32', 'MIC24LC32'}
        self.assertEqual({m for m, x in self.entries.items() if x['status'] == 'fields-reviewed'}, incomplete)
        self.assertEqual(sum(x['status'] == 'reviewed' for x in self.entries.values()), 28)
        for model, entry in self.entries.items():
            row = self.rows[model]
            self.assertEqual(entry['status'], row['status'])
            self.assertEqual(entry['remainingFields'], row['remainingFields'])
            self.assertEqual(bool(row['remainingFields']), model in incomplete)
            self.assertTrue(row['verification']['originalSourceObtained'])
            self.assertFalse(row['verification']['hardwareTestPerformed'])
            self.assertFalse(row['verification']['executorProfileConfigured'])

    def test_each_identity_uses_the_original_label_and_exact_manufacturer_model(self):
        for model, entry in self.entries.items():
            row = self.rows[model]
            identity = row['sourceIdentity']
            original = self.source_rows[model]
            self.assertEqual(identity['catalogLabel'], original['ChipName'])
            self.assertEqual(identity['databaseLabel'], model)
            self.assertEqual(identity['sourceRecordID'], original['ID'])
            self.assertEqual(identity['manufacturerModel'], model[3:])
            self.assertEqual(row['referenceModels'], [model[3:]])
            self.assertTrue(identity['sourceLabelStoredVerbatim'])
            self.assertTrue(identity['normalizerPreservesModel'])
            self.assertEqual(identity['sourceLines'], [168, 169, 170])
            self.assertEqual(row['verifiedValues']['sourceIdentity'], identity)
            self.assertIn('sourceIdentity', row['reviewedFields'])
            self.assertTrue(all(doc.get('version') for doc in row['documents']))
            self.assertEqual(entry['documents'], row['documents'])

    def test_source_density_differences_use_manufacturer_capacity(self):
        differences = {m: x['fieldDifferences'] for m, x in self.entries.items() if x['fieldDifferences']}
        expected = {'MIC24AA024', 'MIC24AA025', 'MIC24LC024', 'MIC24LC025', 'MIC24C02C'}
        self.assertEqual(set(differences), expected)
        for model in expected:
            difference, = differences[model]
            self.assertEqual(difference['field'], 'geometry.capacityBytes')
            self.assertEqual((difference['sourceValue'], difference['catalogValue']), (512, 256))
            self.assertEqual(self.chips[model]['geometry'], dict(capacityBytes=256, pageBytes=16))
            self.assertEqual(difference['pages'], [1])
            self.assertTrue((ROOT / difference['document']).is_file())

    def test_geometry_address_frames_and_disabled_host_selection_are_preserved(self):
        for model, entry in self.entries.items():
            chip, row = self.chips[model], self.rows[model]
            for field, value in entry['catalogFields'].items():
                self.assertEqual(chip[field], value)
            facts = row['protocolFacts']
            self.assertEqual(2 ** (facts['wordAddressBits'] + facts['bankAddressBits']), chip['geometry']['capacityBytes'])
            self.assertIn(facts['wordAddressBytes'], (1, 2))
            if model not in ('MIC24AA32', 'MIC24LC32'):
                self.assertEqual(facts['pageWriteBytes'], chip['geometry']['pageBytes'])
                self.assertGreater(facts['writeCycleMaxMs'], 0)
            self.assertEqual(chip['clockHz'], 0)
            self.assertEqual(chip['voltageMv']['selected'], 0)
            self.assertEqual(chip['idMatch'], [])
            self.assertNotIn('i2cRead', chip)
            self.assertNotIn('profile', chip)
            self.assertEqual(entry['verifiedValues'], row['verifiedValues'])
            self.assertEqual(entry['protocolFacts'], facts)

    def test_revision_h_retains_the_aa014_clock_table_difference(self):
        row = self.rows['MIC24AA014']
        conflict, = row['verification']['sourceConflicts']
        self.assertEqual(conflict['field'], '400kHzMinimumSupplyMv')
        self.assertEqual([(x['pages'], x['value']) for x in conflict['observations']], [([1], 2500), ([4], 1800)])
        self.assertFalse(conflict['resolved'])
        attempt, = self.attempts
        self.assertTrue(attempt['pdfRetrieved'])
        self.assertTrue(attempt['exactPdfObtained'])
        self.assertFalse(attempt['resolvesRemainingFields'])
        publication = attempt['inspectedPublication']
        self.assertEqual(publication['version'], 'DS20001809H August 2022')
        self.assertEqual(publication['pageCount'], 41)
        self.assertTrue(any(x['path'] == publication['path'] and x['role'] == 'cited' for x in self.documents))
        self.assertEqual(self.rows['MIC24LC014']['status'], 'reviewed')

    def test_uncovered_1024_label_and_inherited_model_service_status_remain_explicit(self):
        row = self.rows['MIC24AA1024']
        self.assertEqual(row['status'], 'pending')
        self.assertTrue(row['sourceIdentity']['sourceLabelStoredVerbatim'])
        self.assertFalse(row['sourceIdentity']['exactManufacturerModelCovered'])
        self.assertEqual(row['sourceIdentity']['databaseLabel'], 'MIC24AA1024')
        self.assertEqual(len(self.record['pendingSourceLabels']), 1)
        record = next(x for x in self.research if len(x['groups']) == 3 and
                      all('Microchip' in group and 'dec18zc' in group for group in x['groups']))
        self.assertIn('model override omitted', record['modelPolicy'])
        self.assertIn('Unknown model gpt-6.1-sol', record['result'])
        self.assertFalse(record['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
