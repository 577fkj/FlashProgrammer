import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class SstOrderingAndIdentificationReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.entries = {x['model']: x for x in load('datasheets/sst-identification-dec18za-review.json')['entries']}
        cls.attempts = load('datasheets/manufacturer-source-searches-dec18za.json')['entries']
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')['parallelResearchObstacles']

    def test_ordering_and_original_source_define_review_status(self):
        self.assertEqual(set(self.entries), {'SST25VF010A', 'SST25VF010(A)', 'SST25VF512(A)', 'SST25VF040B.REMS'})
        for model, entry in self.entries.items():
            row = self.rows[model]
            expected = 'fields-reviewed' if model in ('SST25VF010A', 'SST25VF010(A)') else 'reviewed'
            self.assertEqual(row['status'], expected)
            self.assertEqual(entry['status'], row['status'])
            self.assertEqual(entry['remainingFields'], row['remainingFields'])
            self.assertEqual(bool(row['remainingFields']), expected == 'fields-reviewed')
            self.assertFalse(row['verification']['hardwareTestPerformed'])
            self.assertFalse(row['verification']['executorProfileConfigured'])

    def test_legacy_and_u60_supply_and_clock_are_separate(self):
        variants = self.rows['SST25VF010A']['modelVariantFields']['ByPublication']
        legacy, modern = variants['2011-33MHz']['value'], variants['2020-U60']['value']
        self.assertEqual(legacy['supplyOperatingRangeMv'], dict(min=2700, max=3600))
        self.assertEqual(modern['supplyOperatingRangeMv'], dict(min=3100, max=3600))
        self.assertEqual((legacy['highSpeedReadMaxHz'], modern['highSpeedReadMaxHz']), (33000000, 60000000))
        self.assertEqual(modern['readIdMinimumSupplyMv'], 3200)
        self.assertEqual(modern['orderCodes'], ['SST25VF010A-33-4C-SAE-U60', 'SST25VF010A-33-4C-SAE-U60-T'])
        self.assertEqual(len(legacy['orderCodes']), 6)
        self.assertTrue(all('-U60' not in code for code in legacy['orderCodes']))
        self.assertFalse(modern['catalogOrderingVariantSelected'])
        self.assertEqual(self.chips['SST25VF010A']['voltageMv']['selected'], 0)

    def test_u60_identification_and_status_sequence_are_documented(self):
        facts = self.rows['SST25VF010A']['modelVariantFields']['ByPublication']['2020-U60']['value']
        self.assertEqual((facts['readIdCommands'], facts['readIdAddressHex'], facts['readIdResponseHex'], facts['readIdResponseBytes']),
                         (['90', 'AB'], '000000', 'BF49', 2))
        self.assertEqual((facts['statusWriteEnableOpcode'], facts['statusWriteOpcode']), ('50', '01'))
        self.assertTrue(facts['immediateStatusWriteAfter50Required'])
        self.assertEqual(facts['aaiOpcode'], 'AF')
        self.assertEqual(facts['aaiDataBytes'], 1)
        self.assertFalse(facts['aaiWrapSupported'])
        self.assertEqual(facts['operationMaxUs'], dict(byteProgram=20, sectorErase=25000, blockErase=25000, chipErase=100000))
        self.assertEqual(self.chips['SST25VF010A']['statusRegisters']['writeCommands'], [])

    def test_three_catalog_labels_do_not_match_padded_wire_identifiers(self):
        for model, padded, wire in [('SST25VF010(A)', 'BF0049', 'BF49'), ('SST25VF512(A)', 'BF0048', 'BF48'),
                                    ('SST25VF040B.REMS', 'BF008D', 'BF8D')]:
            chip, row = self.chips[model], self.rows[model]
            self.assertEqual(chip['idMatch'], [])
            self.assertEqual(row['selectionSettings']['idMatch'], [])
            self.assertEqual(row['verifiedValues']['idMatch'], [])
            observation = row['identificationReview']
            self.assertEqual((observation['catalogIdentifier'], observation['manufacturerResponseHex']), (padded, wire))
            self.assertEqual(observation['manufacturerResponseBytes'], 2)
            self.assertFalse(observation['automaticMatchingConfigured'])
            self.assertTrue(observation['sourceConventionEstablished'])
            self.assertTrue(observation['legacySourceRecordObtained'])
            self.assertTrue(observation['importerFormatRule']['originOfThisCatalogLabelEstablished'])
            self.assertEqual(chip['statusRegisters']['protocol'], 'datasheet-only')
            self.assertEqual(chip['statusRegisters']['writeCommands'], [])
            for register in chip['statusRegisters']['registers']:
                self.assertEqual((register['readOnlyMask'], register['editableMask'], register['oneTimeMask']),
                                 ('FF', '00', '00'))
            self.assertNotIn('profile', chip)

    def test_u60_package_marking_and_full_orders_are_not_combined(self):
        entry = self.entries['SST25VF010A']
        difference = next(x for x in entry['sourceDifferences'] if x['field'] == 'U60.packageMarkingAndOrderingNames')
        self.assertEqual(difference['pages'], [22, 28])
        self.assertEqual(difference['packageMarkingOrderCodes'], ['SST25VF010A-33-4C-SAE', 'SST25VF010A-33-4C-SAE-T'])
        self.assertTrue(all('-U60' in code for code in difference['fullOrderingCodes']))
        self.assertFalse(difference['resolved'])

    def test_two_original_publications_and_small_crops_are_saved(self):
        retrieved = [x for x in self.attempts if x['pdfRetrieved']]
        self.assertEqual(len(self.attempts), 4)
        self.assertEqual(len(retrieved), 2)
        self.assertEqual([x['inspectedPublication']['pageCount'] for x in retrieved], [30, 28])
        for attempt in retrieved:
            self.assertTrue(attempt['exactPdfObtained'])
            doc = attempt['inspectedPublication']
            self.assertTrue(doc['url'].startswith('https://ww1.microchip.com/'))
            self.assertTrue(any(x['path'] == doc['path'] and x['pageCount'] == doc['pageCount'] for x in self.documents))
            with (ROOT / doc['path']).open('rb') as stream:
                self.assertEqual(stream.read(5), b'%PDF-')
        facts = self.rows['SST25VF010A']['modelVariantFields']['ByPublication']['2020-U60']['value']
        self.assertEqual(len(facts['visualReviewImages']), 2)
        for image in facts['visualReviewImages']:
            self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_inherited_model_requests_record_service_failure(self):
        record = next(x for x in self.research if len(x['groups']) == 3 and
                      all('SST' in group and 'dec18za' in group for group in x['groups']))
        self.assertIn('model override omitted', record['modelPolicy'])
        self.assertIn('Unknown model gpt-6.1-sol', record['result'])
        self.assertFalse(record['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
