import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class PctLfManufacturerReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/pct-lf-dec18u-review.json')
        cls.search = load('datasheets/manufacturer-source-searches-dec18u.json')
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')
        cls.row = cls.rows['PCT25LF020A']
        cls.facts = cls.row['protocolFacts']

    def test_declared_renaming_applies_to_the_listed_order_number(self):
        applicability = self.facts['modelApplicability']
        self.assertEqual(applicability['pages'], [1, 2])
        self.assertEqual(applicability['document'], 'datasheets/pct/SP100802-Manufacturer.pdf')
        value = applicability['value']
        self.assertEqual(value['originalOrderNumber'], 'SST25LF020A-33-4C-SAE')
        self.assertEqual(value['renamedOrderNumber'], 'PCT25LF020A-33-4C-SAE')
        self.assertFalse(value['standalonePCTManualObtained'])
        self.assertFalse(value['additionalPCTOrderNumbersEstablished'])
        self.assertEqual(self.row['status'], 'fields-reviewed')
        self.assertEqual(len(self.row['remainingFields']), 2)
        self.assertFalse(self.row['verification']['exactDatasheetObtained'])
        self.assertTrue(self.row['verification']['originalModelDatasheetObtained'])

    def test_byte_program_geometry_and_device_operating_limits(self):
        chip = self.chips['PCT25LF020A']
        self.assertEqual(chip['geometry'], dict(capacityBytes=262144, pageBytes=1))
        self.assertEqual(chip['voltageMv'], dict(selected=3300))
        self.assertEqual(chip['clockHz'], 468750)
        timing = self.facts['timing']['value']
        self.assertEqual((timing['operatingMinMv'], timing['operatingMaxMv']), (3000, 3600))
        self.assertEqual((timing['read03MaxHz'], timing['fastReadMaxHz']), (20000000, 33000000))
        self.assertEqual((timing['byteProgramMaxUs'], timing['sectorEraseMaxMs'],
                          timing['blockEraseMaxMs'], timing['chipEraseMaxMs']), (20, 25, 25, 100))
        self.assertEqual((timing['powerUpReadMinUs'], timing['powerUpWriteMinUs']), (10, 10))
        self.assertIsNone(timing['statusWriteMaxUs'])
        self.assertFalse(self.facts['status']['value']['statusWriteCompletionEstablished'])

    def test_identification_uses_only_documented_legacy_transactions(self):
        value = self.facts['identification']['value']
        self.assertEqual(value['legacyOpcodes'], ['90', 'AB'])
        self.assertEqual((value['legacyAddressBytes'], value['legacyDummyBytes']), (3, 0))
        self.assertEqual(value['legacyResponseHex'], 'BF43')
        self.assertTrue(value['alternatingResponse'])
        self.assertFalse(value['jedec9fDocumented'])
        self.assertIsNone(value['jedecResponseHex'])
        self.assertEqual(self.chips['PCT25LF020A']['idMatch'], [])
        self.assertEqual(self.row['selectionSettings'], dict(clockHz=468750, supplyMv=3300, idMatch=[]))

    def test_array_boundaries_and_single_byte_aai(self):
        read = self.facts['read']['value']
        self.assertEqual((read['highestAddressHex'], read['rolloverAddressHex']), ('03FFFF', '000000'))
        self.assertTrue(read['sequentialRolloverEstablished'])
        self.assertEqual((read['dummyBytes'], read['fastReadDummyBytes']), (0, 1))
        program = self.facts['program']['value']
        self.assertEqual((program['byteProgramOpcode'], program['byteProgramDataBytes']), ('02', 1))
        self.assertEqual((program['aaiOpcode'], program['aaiDataBytesPerInstruction']), ('AF', 1))
        self.assertEqual((program['aaiFirstAddressBytes'], program['aaiContinuationAddressBytes']), (3, 0))
        self.assertFalse(program['aaiWraps'])
        self.assertTrue(program['aaiExitAtHighestUnprotectedAddress'])
        self.assertTrue(program['aaiExitResetsWel'])
        self.assertTrue(program['pollAfterAaiExit'])
        erase = self.facts['erase']['value']
        self.assertEqual(erase['sizesByOpcodeHex'], {'20': 4096, '52': 32768})
        self.assertEqual(erase['chipEraseOpcodes'], ['60'])
        self.assertEqual(erase['sectorAddressBits'], [17, 12])
        self.assertEqual(erase['blockAddressBits'], [17, 15])

    def test_status_protection_and_host_readonly_access(self):
        status = self.facts['status']['value']
        self.assertEqual(status['bitsLowFirst'], ['BUSY', 'WEL', 'BP0', 'BP1', '', '', 'AAI', 'BPL'])
        self.assertEqual((status['deviceWritableMask'], status['reservedMask'],
                          status['powerUpValueHex']), ('8C', '30', '0C'))
        self.assertEqual(status['writeEnableOpcodes'], ['50'])
        self.assertTrue(status['statusWriteImmediatelyFollowsEwsr'])
        protection = self.facts['protection']['value']
        self.assertEqual(protection['protectedUpperBytesByBpCode'], [0, 65536, 131072, 262144])
        self.assertEqual((protection['defaultBpCode'], protection['defaultBpl']), (3, 0))
        host = self.chips['PCT25LF020A']['statusRegisters']
        self.assertEqual((host['source'], host['model'], host['protocol']),
                         ('Datasheet', 'PCT25LF020A', 'datasheet-only'))
        self.assertEqual(host['writeCommands'], [])
        register, = host['registers']
        self.assertEqual((register['readOnlyMask'], register['editableMask'],
                          register['oneTimeMask']), ('FF', '00', '00'))
        self.assertNotIn('profile', self.chips['PCT25LF020A'])
        self.assertNotIn('timeoutsMs', self.chips['PCT25LF020A'])

    def test_publications_and_cropped_tables_are_saved(self):
        notice, manual = self.row['documents']
        self.assertEqual((notice['version'], notice['pageCount']), ('SP100802', 5))
        self.assertEqual((manual['model'], manual['version'], manual['pageCount']),
                         ('SST25LF020A', 'S71242-07-000 01/10', 25))
        self.assertTrue(manual['url'].startswith('https://ww1.microchip.com/'))
        for publication in self.row['documents']:
            self.assertEqual((ROOT / publication['path']).read_bytes()[:5], b'%PDF-')
            self.assertEqual([x for x in self.documents if x['path'] == publication['path']],
                             [dict(path=publication['path'], pageCount=publication['pageCount'], role='cited')])
        images = self.facts['visualReviewImages']
        self.assertEqual(len(images), 3)
        for path in images:
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)

    def test_structured_review_matches_the_catalog_review(self):
        entry, = self.record['entries']
        self.assertEqual(entry['model'], 'PCT25LF020A')
        for field in ['documents', 'protocolFacts', 'verifiedValues', 'sourceDifferences', 'remainingFields']:
            self.assertEqual(entry[field], self.row[field])
        self.assertEqual(entry['fieldDifferences'], self.row['verification']['fieldDifferences'])
        self.assertEqual({x['field'] for x in entry['fieldDifferences']},
                         {'geometry.pageBytes', 'voltageMv.selected', 'idMatch', 'statusRegisters'})
        self.assertFalse(self.record['hardwareTestPerformed'])
        self.assertFalse(self.row['verification']['hardwareTestPerformed'])

    def test_source_attempts_and_parallel_service_results(self):
        self.assertEqual(len(self.search['entries']), 8)
        successful, = [x for x in self.search['entries'] if x['attempt']['exactPdfObtained']]
        self.assertTrue(successful['attempt']['appliedToCatalog'])
        self.assertEqual(successful['attempt']['publicationModel'], 'SST25LF020A')
        self.assertEqual(successful['attempt']['applicabilityNotice'], 'SP100802')
        for model in ['PCT25VF020A', 'PCT25VF040A']:
            self.assertEqual(self.rows[model]['status'], 'pending')
        obstacle, = [x for x in self.research['parallelResearchObstacles']
                     if all('dec18u' in group for group in x['groups'])]
        self.assertEqual(len(obstacle['groups']), 3)
        self.assertIn('Unknown model', obstacle['result'])
        self.assertFalse(obstacle['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
