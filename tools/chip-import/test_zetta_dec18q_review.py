import json
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class ZettaPublicationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        def load(path):
            return json.loads((ROOT / path).read_text(encoding='utf-8'))

        cls.chips = {x['model']: x for x in load('chips.json')['chips']}
        cls.reviews = {x['model']: x for x in load('datasheets/review.json')['chips']}
        cls.record = load('datasheets/zetta-dec18q-review.json')
        cls.documents = load('datasheets/document-review.json')
        cls.searches = [load('datasheets/manufacturer-source-searches-dec18p.json'),
                        load('datasheets/manufacturer-source-searches-dec18q.json')]
        cls.research = load('datasheets/research-status.json')

    def test_exact_models_and_host_settings(self):
        expected = {'ZD25D80': ('BA2014', 1048576, 3300, 50000000),
                    'ZD25D16': ('BA2015', 2097152, 3300, 65000000),
                    'ZD25LQ128A': ('BA4218', 16777216, 1800, 50000000),
                    'ZD25WD40B': ('BA6013', 524288, 1800, 33000000)}
        for model, (identifier, capacity, supply, read_hz) in expected.items():
            with self.subTest(model=model):
                chip, row = self.chips[model], self.reviews[model]
                self.assertEqual(chip['geometry'], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip['idMatch'], [dict(value=identifier, mask='FFFFFF')])
                self.assertEqual(chip['voltageMv'], dict(selected=supply))
                self.assertEqual(chip['clockHz'], 468750)
                self.assertEqual(row['selectionSettings'],
                                 dict(clockHz=468750, supplyMv=supply, idMatch=chip['idMatch']))
                self.assertEqual(row['verifiedValues']['voltageMv.selected']['value'], supply)
                self.assertTrue(row['verifiedValues']['voltageMv.selected']['insideDocumentedRange'])
                self.assertEqual(row['verifiedValues']['clockHz']['value']['read03MaxHz'], read_hz)
                self.assertEqual(row['protocolFacts']['hostConfiguration']['supplyMv'], supply)
                self.assertEqual(row['protocolFacts']['read']['value']['addressBytes'], 3)
                self.assertEqual(row['protocolFacts']['read']['value']['dummyBytes'], 0)
                self.assertNotIn('profile', chip)
                self.assertNotIn('timeoutsMs', chip)
                self.assertEqual(row['status'], 'fields-reviewed')
                self.assertTrue(row['remainingFields'])
                self.assertTrue(row['sourceDifferences'])

    def test_d_series_protection_and_operation_times_are_member_specific(self):
        small = self.reviews['ZD25D80']['protocolFacts']
        large = self.reviews['ZD25D16']['protocolFacts']
        for facts, pp_ms, be_ms, ce_ms, dual_hz in (
                (small, 4, 1000, 15000, 80000000),
                (large, 5, 2000, 30000, 85000000)):
            timing = facts['timing']['value']
            self.assertEqual(timing['pageProgramMaxMs'], pp_ms)
            self.assertEqual(timing['blockErase64KMaxMs'], be_ms)
            self.assertEqual(timing['chipEraseMaxMs'], ce_ms)
            self.assertEqual(timing['dualOutputReadMaxHz'], dual_hz)
            self.assertIsNone(timing['blockErase32KMaxMs'])
            self.assertFalse(timing['multiByteTimingFormulaParametersSpecified'])
            self.assertEqual(facts['status']['value']['deviceWritableMask'], 'BC')
            self.assertTrue(facts['protection']['value']['allSixteenBpCodesListed'])
        self.assertEqual(small['protection']['value']['noProtectionCodes'], [0, 8])
        self.assertEqual(large['protection']['value']['noProtectionCodes'], [0])
        self.assertEqual(small['protection']['value']['protectedBytesByBpCode'][9], 1040384)
        self.assertEqual(large['protection']['value']['protectedBytesByBpCode'][9], 2097152)
        self.assertEqual(small['timing']['value']['csDeselectMinNsPrinted'], '40/130')

    def test_lq_protection_gap_has_no_write_configuration(self):
        chip = self.chips['ZD25LQ128A']
        status = chip['statusRegisters']
        self.assertEqual(status['protocol'], 'datasheet-only')
        self.assertEqual(status['writeCommands'], [])
        for register in status['registers']:
            self.assertEqual((register['readOnlyMask'], register['editableMask'],
                              register['oneTimeMask']), ('FF', '00', '00'))
        facts = self.reviews['ZD25LQ128A']['protocolFacts']
        protection = facts['protection']['value']
        self.assertEqual(protection['unlistedSelections'],
                         ['010110', '011110', '110110', '111110'])
        self.assertIsNone(protection['secOneCmpZeroProtectedBytesByBpCode'][6])
        self.assertFalse(protection['fullProtectionTableEstablished'])
        self.assertFalse(facts['status']['value']['oneByteWriteSr2EffectEstablished'])
        self.assertEqual(facts['status']['value']['writeDataByteCounts'], [1, 2])
        self.assertFalse(facts['status']['value']['volatileWriteEnableSetsWel'])
        self.assertEqual(facts['qpiReadParameters']['value']['dummyClocksByCode'], [4, 4, 6, 8])
        self.assertEqual(facts['qpiReadParameters']['value']['wrapBytesByCode'], [8, 16, 32, 64])
        self.assertFalse(facts['disableQpi']['value']['wholeDeviceReset'])
        self.assertFalse(facts['suspend']['value']['latencyMappingEstablished'])
        self.assertIsNone(facts['timing']['value']['securedOtpLockMaxMs'])
        self.assertEqual(facts['timing']['value']['blockErase32KMaxMs'], 1500)

    def test_wd_manufacturer_publication_and_unresolved_fields(self):
        row = self.reviews['ZD25WD40B']
        doc = row['documents'][-1]
        self.assertEqual((doc['version'], doc['publicationDate'], doc['pageCount']),
                         ('1.2', '2022-01-10', 62))
        self.assertEqual((ROOT / doc['path']).read_bytes()[:5], b'%PDF-')
        self.assertEqual([x for x in self.documents if x['path'] == doc['path']],
                         [dict(path=doc['path'], pageCount=62, role='cited')])
        facts = row['protocolFacts']
        self.assertEqual(facts['numericalIdentification']['pages'], [45])
        self.assertEqual(facts['numericalIdentification']['value']['jedecHex'], 'BA6013')
        self.assertEqual(row['verifiedValues']['idMatch.value'], 'BA6013')
        self.assertFalse(facts['sfDpDensity']['value']['consistentWithMainArray'])
        self.assertFalse(facts['sfDpDensity']['value']['appliedToCatalog'])
        self.assertFalse(facts['status']['value']['suspendBitNamesEstablished'])
        self.assertEqual(facts['status']['value']['oneByteWritePreserves'], ['CMP', 'SRP1'])
        self.assertEqual((facts['security']['value']['programTextDataBytesMax'],
                          facts['security']['value']['programDiagramDataBytes']), (512, 256))
        self.assertEqual((facts['uniqueId']['value']['bodyDummyBytes'],
                          facts['uniqueId']['value']['figureLabelDummyBytes']), (4, 3))
        self.assertEqual(facts['timing']['value']['chipEraseMaxMs'], 12)

    def test_saved_records_images_and_service_obstacles(self):
        self.assertEqual(len(self.record['entries']), 4)
        self.assertFalse(self.record['hardwareTestPerformed'])
        image_count = 0
        for entry in self.record['entries']:
            row = self.reviews[entry['model']]
            self.assertEqual(entry['protocolFacts'], row['protocolFacts'])
            self.assertEqual(entry['documents'], row['documents'])
            self.assertEqual(entry['sourceDifferences'], row['sourceDifferences'])
            for image in row['protocolFacts']['visualReviewImages']:
                image_count += 1
                self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)
            self.assertFalse(row['verification']['hardwareTestPerformed'])
        self.assertEqual(image_count, 9)
        self.assertEqual([len(x['entries']) for x in self.searches], [25, 10])
        successful = [e['attempt'] for x in self.searches for e in x['entries']
                      if e['attempt']['exactPdfObtained']]
        self.assertEqual(len(successful), 2)
        self.assertTrue(all(x['appliedToCatalog'] for x in successful))
        for search in self.searches:
            for entry in search['entries']:
                if not entry['attempt']['exactPdfObtained']:
                    self.assertFalse(entry['attempt']['appliedToCatalog'])
        obstacle, = [x for x in self.research['parallelResearchObstacles']
                     if all('dec18p' in group for group in x['groups'])]
        self.assertIn('Unknown model', obstacle['result'])
        self.assertFalse(obstacle['researchResultsReceived'])


if __name__ == '__main__':
    unittest.main()
