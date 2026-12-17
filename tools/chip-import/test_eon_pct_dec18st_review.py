import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class EonPctPublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.rows = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/eon-pct-dec18st-review.json')
        cls.search = load('datasheets/manufacturer-source-searches-dec18st.json')
        cls.documents = load('datasheets/document-review.json')
        cls.research = load('datasheets/research-status.json')

    def test_exact_model_geometry_and_host_settings(self):
        expected = {'EN25D80': (1048576, 256, '1C3014'),
                    'PCT25VF010A': (131072, 1, None),
                    'PCT25VF016B': (2097152, 1, 'BF2541'),
                    'PCT25VF040B': (524288, 1, 'BF258D'),
                    'PCT25VF080B': (1048576, 1, 'BF258E')}
        for model, (capacity, page, identifier) in expected.items():
            with self.subTest(model=model):
                chip, row = self.chips[model], self.rows[model]
                self.assertEqual(chip['geometry'], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(chip['idMatch'], [dict(value=identifier, mask='FFFFFF')] if identifier else [])
                self.assertEqual(chip['voltageMv'], dict(selected=3300))
                self.assertEqual(chip['clockHz'], 468750)
                self.assertEqual(row['selectionSettings'], dict(clockHz=468750, supplyMv=3300,
                                                               idMatch=chip['idMatch']))
                self.assertEqual(row['verifiedValues']['voltageMv.selected']['value'], 3300)
                self.assertTrue(row['verifiedValues']['voltageMv.selected']['insideDocumentedRange'])
                self.assertEqual(row['status'], 'fields-reviewed')
                self.assertTrue(row['remainingFields'])
                self.assertNotIn('profile', chip)
                self.assertNotIn('timeoutsMs', chip)

    def test_eon_block_opcodes_and_otp_mapping(self):
        facts = self.rows['EN25D80']['protocolFacts']
        self.assertEqual(facts['erase']['value']['sizesByOpcodeHex'],
                         {'20': 4096, '52': 65536, 'D8': 65536})
        self.assertEqual(facts['identification']['value']['responseHex'], '1C3014')
        self.assertEqual(facts['identification']['pages'], [9, 10, 21, 22, 23])
        self.assertEqual(facts['status']['value']['deviceWritableMaskNormalMode'], '9C')
        self.assertTrue(facts['status']['value']['otpWriteIgnoresDataAndPermanentlyLocks'])
        self.assertEqual(facts['otp']['value']['capacityBytes'], 256)
        self.assertEqual(facts['otp']['value']['mappedMainSector'], 255)
        self.assertFalse(facts['otp']['value']['byteAddressMappingEstablished'])
        self.assertEqual(facts['protection']['value']['protectedUpperBytesByBpCode'],
                         [0, 65536, 131072, 262144, 524288, 1048576, 1048576, 1048576])
        timing = facts['timing']['value']
        self.assertEqual((timing['pageProgramMaxMs'], timing['statusWriteMaxMs'],
                          timing['sectorEraseMaxMs'], timing['blockEraseMaxMs'], timing['chipEraseMaxMs']),
                         (5, 15, 300, 2000, 20000))
        self.assertEqual(timing['read03MaxHz'], 66000000)

    def test_pct_a_legacy_identification_and_byte_aai(self):
        facts = self.rows['PCT25VF010A']['protocolFacts']
        identity = facts['identification']['value']
        self.assertFalse(identity['jedec9fDocumented'])
        self.assertIsNone(identity['jedecResponseHex'])
        self.assertEqual(identity['legacyOpcodes'], ['90', 'AB'])
        self.assertEqual(identity['legacyResponseHex'], 'BF49')
        self.assertEqual((identity['legacyAddressBytes'], identity['legacyDummyBytes']), (3, 0))
        program = facts['program']['value']
        self.assertEqual((program['byteProgramDataBytes'], program['aaiOpcode'],
                          program['aaiDataBytesPerInstruction']), (1, 'AF', 1))
        self.assertEqual(facts['erase']['value']['sizesByOpcodeHex'],
                         {'20': 4096, '52': 32768, 'D8': 32768})
        self.assertEqual(facts['status']['value']['writeEnableOpcodes'], ['50'])
        self.assertEqual(facts['status']['value']['tableWritableMask'], '8C')
        self.assertFalse(facts['read']['value']['sequentialRolloverAddressEstablished'])

    def test_pct_b_member_specific_protection_and_uncertain_bp3(self):
        expected = {'PCT25VF016B': [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 2097152],
                    'PCT25VF040B': [0, 65536, 131072, 262144, 524288, 524288, 524288, 524288],
                    'PCT25VF080B': [0, 65536, 131072, 262144, 524288, 1048576, 1048576, 1048576]}
        for model, regions in expected.items():
            with self.subTest(model=model):
                facts = self.rows[model]['protocolFacts']
                self.assertEqual(facts['protection']['value']['protectedUpperBytesByBpCode'], regions)
                self.assertTrue(facts['protection']['value']['bp3PrintedReserved'])
                self.assertFalse(facts['protection']['value']['initialBp3Established'])
                self.assertFalse(facts['protection']['value']['chipEraseBp3RuleEstablished'])
                self.assertFalse(facts['status']['value']['bp3AccessEstablished'])
                self.assertEqual(facts['status']['value']['writeEnableOpcodes'], ['50', '06'])
                self.assertEqual((facts['program']['value']['aaiOpcode'],
                                  facts['program']['value']['aaiDataBytesPerInstruction']), ('AD', 2))
                self.assertFalse(facts['erase']['value']['block64AddressBitSelectionEstablished'])
                self.assertIsNone(facts['timing']['value']['statusWriteMaxUs'])
                self.assertEqual(facts['timing']['value']['byteProgramMaxUs'], 10)

    def test_read_grade_and_powerup_conditions(self):
        small = self.rows['PCT25VF040B']['protocolFacts']['timing']['value']
        large = self.rows['PCT25VF080B']['protocolFacts']['timing']['value']
        self.assertEqual(small['powerUpReadMinUsPrinted'], [10, 100])
        self.assertFalse(small['powerUpTimingEstablished'])
        grade = large['readLimitsByGrade'][0]
        self.assertEqual((grade['read03MaxHz'], grade['fastReadMaxHz'],
                          grade['conditionalFastReadMaxHz'], grade['conditionalMinMv'],
                          grade['conditionalMaxLoadPf']), (25000000, 50000000, 66000000, 3000, 15))
        for model in ['PCT25VF040B', 'PCT25VF080B']:
            self.assertEqual(self.rows[model]['protocolFacts']['timing']['value']['readLimitsByGrade'][1]
                             ['read03MaxHz'], 33000000)

    def test_nop_requirement_is_member_specific(self):
        for model in ['PCT25VF016B', 'PCT25VF040B', 'PCT25VF080B']:
            self.assertEqual(self.rows[model]['protocolFacts']['identification']['value']
                             ['nopBeforeStandbyRequiredAfterJedecOnly'], model == 'PCT25VF016B')

    def test_status_definitions_have_no_host_writes(self):
        for entry in self.record['entries']:
            status = self.chips[entry['model']]['statusRegisters']
            self.assertEqual((status['source'], status['model'], status['match'], status['protocol']),
                             ('Datasheet', entry['model'], 'model', 'datasheet-only'))
            self.assertEqual(status['writeCommands'], [])
            for register in status['registers']:
                self.assertEqual((register['readOnlyMask'], register['editableMask'],
                                  register['oneTimeMask']), ('FF', '00', '00'))

    def test_saved_publications_and_matching_review_records(self):
        expected = {'EN25D80': ('Revision C', 35), 'PCT25VF010A': ('02', 25),
                    'PCT25VF016B': ('03', 28), 'PCT25VF040B': ('05', 33), 'PCT25VF080B': ('04', 32)}
        self.assertEqual(len(self.record['entries']), 5)
        images = []
        for entry in self.record['entries']:
            row = self.rows[entry['model']]
            for field in ['documents', 'protocolFacts', 'verifiedValues', 'sourceDifferences', 'remainingFields']:
                self.assertEqual(entry[field], row[field])
            self.assertEqual(entry['fieldDifferences'], row['verification']['fieldDifferences'])
            doc = entry['documents'][-1]
            self.assertEqual((doc['version'], doc['pageCount']), expected[entry['model']])
            for publication in entry['documents']:
                self.assertEqual((ROOT / publication['path']).read_bytes()[:5], b'%PDF-')
                self.assertEqual([x for x in self.documents if x['path'] == publication['path']],
                                 [dict(path=publication['path'], pageCount=publication['pageCount'], role='cited')])
            images.extend(row['protocolFacts']['visualReviewImages'])
            self.assertFalse(row['verification']['hardwareTestPerformed'])
        self.assertEqual(len(images), 14)
        for path in images:
            self.assertLess((ROOT / path).stat().st_size, 1024 * 1024)
        self.assertFalse(self.record['hardwareTestPerformed'])

    def test_source_requests_and_inherited_model_service_results(self):
        self.assertEqual(len(self.search['entries']), 29)
        successful = [x for x in self.search['entries'] if x['attempt']['exactPdfObtained']]
        self.assertEqual(len(successful), 6)
        for entry in self.search['entries']:
            self.assertEqual(entry['attempt']['appliedToCatalog'], entry['attempt']['exactPdfObtained'])
        for suffix in ['dec18r', 'dec18s', 'dec18t']:
            obstacle, = [x for x in self.research['parallelResearchObstacles']
                         if all(suffix in group for group in x['groups'])]
            self.assertEqual(len(obstacle['groups']), 3)
            self.assertIn('Unknown model', obstacle['result'])
            self.assertFalse(obstacle['researchResultsReceived'])
        for model in ['24AA1024', '24FC1024', '24LC1024', 'S-93C46', 'S-93C56', 'S-93C66',
                      'RT93C46', 'RT93C46@8', 'RT93C46@16']:
            self.assertEqual(self.rows[model]['status'], 'pending')


if __name__ == '__main__':
    unittest.main()
