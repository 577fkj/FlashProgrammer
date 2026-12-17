import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class SstOriginalSourceReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(name):
            return json.loads((ROOT / name).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.entries = {x['model']: x for x in load('datasheets/sst-origin-dec18zb-review.json')['entries']}
        cls.origin = load('datasheets/sst-flashrom-origin-dec18zb.json')
        cls.attempts = load('datasheets/manufacturer-source-searches-dec18zb.json')['entries']
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')['parallelResearchObstacles']

    def test_original_tables_preserve_numeric_identifiers_and_offsets(self):
        self.assertEqual([x['architecture'] for x in self.origin['sources']], ['x64', 'x32'])
        identifiers = {'SST25VF010(A)': 0x49, 'SST25VF512(A)': 0x48,
                       'SST25VF040B.REMS': 0x8D, 'SST25LF080(A)': 0x80}
        for source in self.origin['sources']:
            self.assertTrue(source['sourceFile'].endswith('flashrom.exe'))
            self.assertIn(source['wordBytes'], (4, 8))
            self.assertEqual({x['model'] for x in source['records']}, set(identifiers))
            for record in source['records']:
                self.assertGreater(record['recordFileOffset'], 0)
                parameters = record['parameters']
                self.assertEqual(parameters['manufacturerId'], 0xBF)
                self.assertEqual(parameters['modelId'], identifiers[record['model']])
                self.assertEqual(parameters['pageBytes'], 256)

    def test_completed_labels_have_documented_transactions_without_auto_matching(self):
        for model, response in [('SST25VF512(A)', 'BF48'), ('SST25VF040B.REMS', 'BF8D')]:
            row, chip = self.rows[model], self.chips[model]
            self.assertEqual((row['status'], row['remainingFields']), ('reviewed', []))
            identification = row['identificationReview']
            self.assertTrue(identification['sourceConventionEstablished'])
            self.assertTrue(identification['legacySourceRecordObtained'])
            self.assertEqual(identification['manufacturerResponseHex'], response)
            self.assertEqual(len(identification['legacySourceValues']), 2)
            self.assertEqual(chip['idMatch'], [])
            self.assertEqual(chip['statusRegisters']['protocol'], 'datasheet-only')
            self.assertEqual(chip['statusRegisters']['writeCommands'], [])
            self.assertNotIn('profile', chip)

    def test_combined_010_scope_retains_u60_supply_requirements(self):
        row = self.rows['SST25VF010(A)']
        self.assertEqual(row['status'], 'fields-reviewed')
        self.assertEqual(len(row['remainingFields']), 2)
        self.assertTrue(row['identificationReview']['sourceConventionEstablished'])
        self.assertEqual(self.chips[row['model']]['voltageMv']['selected'], 0)
        self.assertEqual(row['selectionSettings']['supplyMv'], 0)
        self.assertNotIn('voltageOperatingRangeMv', row['verifiedValues'])
        variants = row['modelVariantFields']['ByPublication']
        self.assertEqual(variants['2011-33MHz']['value']['supplyOperatingRangeMv'], dict(min=2700, max=3600))
        self.assertEqual(variants['2020-U60']['value']['supplyOperatingRangeMv'], dict(min=3100, max=3600))
        self.assertEqual(variants['2020-U60']['value']['readIdMinimumSupplyMv'], 3200)
        self.assertFalse(row['verification']['orderingVariantSelected'])

    def test_pending_model_scopes_have_no_automatic_or_status_write_configuration(self):
        for model in ('SST25LF080(A)', 'SST25VF020A', 'SST25VF040A'):
            row, chip = self.rows[model], self.chips[model]
            self.assertEqual(row['status'], 'pending')
            self.assertFalse(row['reviewedFields'])
            self.assertTrue(row['remainingFields'])
            self.assertEqual(chip['idMatch'], [])
            self.assertEqual(chip['clockHz'], 0)
            self.assertEqual(chip['voltageMv']['selected'], 0)
            self.assertNotIn('statusRegisters', chip)
            self.assertNotIn('profile', chip)
        lf = self.rows['SST25LF080(A)']['candidateModelFacts']['SST25LF080A']['facts']
        self.assertEqual(lf['pageBytes']['value'], 1)
        self.assertEqual(self.chips['SST25LF080(A)']['geometry']['pageBytes'], 0)
        self.assertEqual(lf['identificationTransaction']['value']['responseHex'], 'BF80')
        self.assertTrue(lf['statusWriteSequence']['value']['immediateNextInstructionRequired'])

    def test_wf040_revision_e_and_g_retain_the_printed_address_conflict(self):
        row = self.rows['SST25WF040B']
        self.assertEqual(row['status'], 'fields-reviewed')
        differences = row['verification']['sourceConflicts']
        self.assertEqual([x['version'] for x in differences], ['DS20005193E December 2018', 'DS20005193G August 2023'])
        self.assertEqual([x['pages'] for x in differences], [[8], [7]])
        for observation in differences:
            self.assertEqual(observation['fullProtectionEndHex'], '0FFFFF')
            self.assertEqual(observation['arrayEndHex'], '07FFFF')
            self.assertEqual(observation['readRolloverEndHex'], '07FFFF')
            self.assertFalse(observation['resolved'])
        self.assertFalse(row['verification']['correctedProtectionPublicationObtained'])

    def test_downloads_are_classified_by_read_publication_scope(self):
        retrieved = [x for x in self.attempts if x.get('pdfRetrieved')]
        self.assertEqual(len(retrieved), 4)
        self.assertEqual([x['pageCount'] for x in retrieved], [41, 40, 25, 23])
        for attempt in retrieved:
            publication = attempt['inspectedPublication']
            self.assertTrue((ROOT / publication['path']).is_file())
            self.assertTrue(any(x['path'] == publication['path'] for x in self.documents))
            self.assertFalse(attempt['resolvesRemainingFields'])
            self.assertFalse(attempt['appliedToCatalog'])
        unmatched = next(x for x in retrieved if x['model'] == 'SST25VF020A and SST25VF040A')
        self.assertFalse(unmatched['exactPdfObtained'])
        self.assertEqual(unmatched['inspectedPublication']['modelsReadFromPublication'], ['SST25VF020'])
        xml = {x['model']: x['parameters'] for x in self.origin['xmlSource']['records']}
        self.assertEqual(xml['SST25VF020A']['id'], 'BF43')
        self.assertEqual(xml['SST25VF040A']['id'], 'BF44')

    def test_review_entries_and_parallel_service_status_are_consistent(self):
        self.assertEqual(len(self.entries), 7)
        for model, entry in self.entries.items():
            self.assertEqual(entry['status'], self.rows[model]['status'])
            self.assertEqual(entry['remainingFields'], self.rows[model]['remainingFields'])
        record = next(x for x in self.research if len(x['groups']) == 3 and
                      all('SST' in group and 'dec18zb' in group for group in x['groups']))
        self.assertIn('model override omitted', record['modelPolicy'])
        self.assertIn('Unknown model gpt-6.1-sol', record['result'])
        self.assertFalse(record['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
