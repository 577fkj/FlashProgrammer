import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class StMicronTimingReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/st-micron-dec18y-review.json')
        cls.entries = {x['model']: x for x in cls.record['entries']}
        cls.searches = load('datasheets/manufacturer-source-searches-dec18xy.json')['entries']
        cls.research = load('datasheets/research-status.json')['parallelResearchObstacles']
        cls.documents = load('datasheets/document-review.json')

    def test_three_exact_models_retain_partial_review(self):
        self.assertEqual(set(self.entries), {'M45PE16', 'M25P128', 'M29W040B'})
        for model, entry in self.entries.items():
            row = self.rows[model]
            self.assertEqual(row['status'], 'fields-reviewed')
            self.assertEqual(entry['status'], row['status'])
            self.assertEqual(entry['remainingFields'], row['remainingFields'])
            self.assertTrue(row['remainingFields'])
            self.assertFalse(row['verification']['correctedPublicationObtained'])
            self.assertFalse(row['verification']['hardwareTestPerformed'])
            self.assertFalse(row['verification']['executorProfileConfigured'])

    def test_m45_status_matches_read_only_original_register(self):
        chip = self.chips['M45PE16']
        status = chip['statusRegisters']
        self.assertEqual(status['protocol'], 'datasheet-only')
        self.assertEqual(status['writeCommands'], [])
        register, = status['registers']
        self.assertEqual(register['bits'], ['WIP', 'WEL', '', '', '', '', '', ''])
        self.assertEqual((register['readCommand'], register['readLength'], register['readByteIndex']), ('05', 1, 0))
        self.assertEqual((register['readOnlyMask'], register['editableMask'], register['oneTimeMask']), ('FF', '00', '00'))
        self.assertEqual(self.rows['M45PE16']['verifiedValues']['statusRegisters.layout'], status)
        self.assertNotIn('profile', chip)
        self.assertNotIn('timeoutsMs', chip)
        original = self.entries['M45PE16']['originalFieldValues']
        for field, value in original.items():
            self.assertEqual(chip[field], value)

    def test_m45_timing_units_are_separate_publication_observations(self):
        differences = {x['field']: x for x in self.entries['M45PE16']['sourceDifferences']}
        self.assertEqual(set(differences), {'75MHz.pageEraseTimeUnit', 'resetTimingUnits', 'unsupportedWriteStatusTimingRow'})
        erase = differences['75MHz.pageEraseTimeUnit']['observations']
        self.assertEqual([(x['typicalAsPrinted'], x['maximumAsPrinted'], x['unitAsPrinted']) for x in erase],
                         [(10, 20, 's'), (10, 20, 'ms'), (10, 20, 'ms')])
        reset = differences['resetTimingUnits']['observations']
        self.assertEqual([x['resetPulseWidth'] for x in reset],
                         [dict(symbol='tRLRH', valueAsPrinted=10, unitAsPrinted='ns'),
                          dict(symbol='tRLRH', valueAsPrinted=10, unitAsPrinted='us')])
        self.assertEqual([x['resetRecovery']['unitAsPrinted'] for x in reset], ['ns', 'us'])
        status = differences['unsupportedWriteStatusTimingRow']['observations']
        self.assertEqual([x['unitAsPrinted'] for x in status], ['us', 'ms'])
        for observation in status:
            self.assertFalse(observation['instructionTableContainsWriteStatus'])
            self.assertFalse(observation['statusRegisterWritable'])
        self.assertTrue(all(not x['resolved'] for x in differences.values()))

    def test_m25_65nm_table_is_not_replaced_by_130nm_limit(self):
        entry = self.entries['M25P128']
        difference, = entry['sourceDifferences']
        observations = difference['observations']
        self.assertEqual([(x['processNm'], x['pages'], x['unitAsPrinted']) for x in observations],
                         [(65, [37], 's'), (130, [39], 'ms'), (65, [36], 'ms')])
        self.assertEqual(observations[0]['typicalAsPrinted'], 1.3)
        self.assertEqual(observations[0]['maximumAsPrinted'], 15)
        self.assertEqual(self.rows['M25P128']['protocolFacts']['timingLimits']['65nmNumonyxRev6']['writeStatusAsPrinted'], '15 s')
        self.assertFalse(entry['catalogOperationalFieldsChanged'])
        self.assertFalse(difference['resolved'])

    def test_m29_hardware_and_auto_select_modes_remain_distinct(self):
        entry = self.entries['M29W040B']
        difference, = entry['sourceDifferences']
        observations = difference['observations']
        self.assertEqual([x['mode'] for x in observations], ['hardware signature', 'Auto Select'] * 2)
        self.assertEqual([x['deviceA0'] for x in observations], ['VIL', 'VIH'] * 2)
        self.assertEqual([x['pages'] for x in observations], [[4], [5], [4], [5]])
        hardware = self.rows['M29W040B']['protocolFacts']['identification']['hardwareSignature']
        self.assertFalse(hardware['configured'])
        self.assertEqual(hardware['deviceA0Level'], 'unresolved')
        self.assertFalse(entry['catalogOperationalFieldsChanged'])

    def test_retrieved_sources_require_read_model_and_version(self):
        self.assertEqual(len(self.searches), 14)
        retrieved = [x for x in self.searches if x.get('pdfRetrieved')]
        self.assertEqual({x['model'] for x in retrieved}, set(self.entries))
        self.assertEqual(len(retrieved), 3)
        for attempt in self.searches:
            self.assertFalse(attempt['appliedToCatalog'])
            if attempt.get('pdfRetrieved'):
                self.assertTrue(attempt['exactPdfObtained'])
                self.assertTrue(attempt['modelAndVersionReadFromPublication'])
                self.assertFalse(attempt['newerEditionObtained'])
                self.assertFalse(attempt['resolvesRemainingFields'])
                self.assertTrue((ROOT / attempt['inspectedPublication']['path']).is_file())
            else:
                self.assertFalse(attempt['exactPdfObtained'])

    def test_manual_and_individual_cropped_images_are_saved(self):
        path = 'datasheets/st-micron/M25P128-Numonyx-Rev6-DigiKey.pdf'
        document = next(x for x in self.rows['M25P128']['documents'] if x['path'] == path)
        self.assertEqual(document['pageCount'], 47)
        self.assertEqual(document['version'], 'Numonyx Rev 6, March 2010')
        self.assertIn([37], [x['pages'] for x in self.entries['M25P128']['sourceDifferences'][0]['observations']])
        self.assertTrue(any(x['path'] == path for x in self.documents))
        with (ROOT / path).open('rb') as stream:
            self.assertEqual(stream.read(5), b'%PDF-')
        images = [image for entry in self.entries.values() for difference in entry['sourceDifferences']
                  for image in difference.get('visualReviewImages', [])]
        self.assertEqual(len(images), 3)
        for image in images:
            size = (ROOT / image).stat().st_size
            self.assertGreater(size, 0)
            self.assertLess(size, 1024 * 1024)

    def test_both_inherited_model_request_groups_record_service_failures(self):
        for suffix in ('dec18x', 'dec18y'):
            record = next(x for x in self.research if len(x['groups']) == 3 and
                          all('ST' in group and suffix in group for group in x['groups']))
            self.assertIn('model override omitted', record['modelPolicy'])
            self.assertIn('Unknown model gpt-6.1-sol', record['result'])
            self.assertFalse(record['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
